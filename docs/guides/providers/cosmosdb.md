# Azure Cosmos DB — deep dive

Cosmos rewards partition-aware design and punishes everything else in Request Units. This provider
is built around that reality: the model declares partitioning up front, queries pin partitions
automatically when filters allow, and every mapping decision flows through **one serializer
contract** so documents and queries cannot drift apart.

## The serializer contract

The provider ships `CosmosEntitySerializer` — System.Text.Json (web defaults, camelCase) extended
with the modeling vocabulary, and registered as the SDK's `CosmosLinqSerializer` so **LINQ member
translation asks the same contract**:

- `[StoredAs("display_name")]` — the document stores `display_name`, and filters/sorts/projections
  on the member translate to `display_name`. End to end, by construction.
- `[Unmapped]` — the member never serializes, and a query touching it **throws** naming the member
  (a filter that can only match nothing is a bug, not an empty result).
- `Converts<TMember, TStored>(…)` — declared on the model builder, for **every member of a type**.
- `[JsonConverter]` — on a property, for **that member alone**. The repositories compare the member with a
  value, and write one into it, in the member's own form: see [Members with a converter](#members-with-a-converter).

## Enums as labels, JSON members, store-generated members

- **Dates** — `[DateStorage]` gives the member a converter of its own: the value is written in UTC,
  rounded to the declared precision, in the serializer's ISO 8601 form, and read back as UTC. A model
  that also converts every `DateTime` or `DateTimeOffset` with `Converts(...)` is refused when built,
  since the two would decide the stored form between them. `[Facet(Required = true)]` is ignored (a
  document has no column nullability), and `Explain()` says so.

- **Enums as labels** — `[EnumType]` on the enum, or `model.Enum<TEnum>()`, stores each member as
  its `[StoredAs]` label (or its name) as a JSON string. The labels are a type-level converter of
  the provider's serializer, which the SDK's LINQ translation asks for every constant, so filters
  compare labels — `(int)x.State == 1`, the compiler's own shape, included — and so do patches.
  An ordered comparison (`x.Priority >= Priority.Medium`) compares the members' values, as C# does: it is
  sent as membership in the labels whose member satisfies it. An `ORDER BY` would order the labels' text
  and Cosmos DB orders by property paths alone, so a read **ordered by such a member** reads one query per
  member, in the order of their values (and one for the rows whose member is null, where they go),
  concatenated with the window carried across them — on the first sort of an entity or mapped read; a
  later sort, paging by continuation and streaming refuse it with that reason. `CosmosQueryableExtensions.ApplyQueryOptions`
  on a container's own queryable reads which enums are labels from the client's serializer (declared
  either way): its filters compare by value, and an order by such a member is refused, since one
  `ORDER BY` cannot say it. `MinAsync`/`MaxAsync` over such a member read the distinct members present
  and pick by value; `SumAsync` and `AverageAsync` refuse it. An enum declared neither way keeps its number.
- **JSON members** — `JsonDocument`, `JsonElement` and `JsonNode` are embedded in the document as
  the JSON they hold (object, array or scalar), come back equal, and `null` stays `null`.
- **Sequence** — an atomic server-side counter: one item per `<container>.<property>` in the
  `_sequences` container (partitioned by `/id`, created on first use, and created again if it is
  removed later), advanced by a `Patch` `Increment`, which answers the new value. One increment per
  counter covers a whole commit. It runs outside a `TransactionalBatch` (bound to one partition): a
  failed batch leaves a gap, never a repeat, and so does an insert the store refuses (one number,
  however many times a `Modify` that inserts reads again). On an account with provisioned
  throughput, the container takes its own throughput unless the database shares it. An account with
  **multi-region writes** is refused — see [Multi-region writes](#multi-region-writes).
- **Clock** — the server's clock, `SELECT VALUE GetCurrentDateTime()` scoped to one partition,
  read once per write operation (a commit, a transaction, an `InsertManyAsync`, an upsert) when it
  first needs it, and given to every insert of that operation. A failed read is not kept: the next
  operation reads again.
- **Updates keep them** — a replace writes the whole document, so `Modify` first reads the stored
  document, copies its store-generated values onto the entity and replaces it with `If-Match` on
  the `_etag` it read (reading again if another writer got in between; an entity carrying its own
  token keeps its own conflict). A `Modify` that finds no document inserts, and the store assigns
  the values. A set-based update patches only what it names.

```csharp
model.Enum<Channel>()
     .Entity<Receipt>(entity => entity
         .PartitionKey(x => x.Category)
         .Generated(x => x.Number)                          // Sequence
         .Generated(x => x.IssuedAt, StoreValue.Clock));    // Clock
```

The id and the partition key cannot be store-generated: a point write needs both before the store
answers. `Explain()` names the labels and the store-generated members.

## Partitioning

```csharp
model.Entity<Order>(entity => entity
    .Container("orders")
    .PartitionKey(x => x.Tenant)          // flat…
    .PartitionKey(x => x.Region));        // …or chained: hierarchical multi-hash (≤ 3 levels)
```

- **Partition inference**: filters are analyzed for AND-reachable equality on the partition-key
  member (captured variables included). A pinned query runs single-partition — the cheapest RU
  path — and `Explain()` reports `PartitionScoped`.
- **Hierarchical keys** (`[PartitionKey(Order = n)]` or chained fluent calls): the container is
  created multi-hash, point writes build the multi-value key transparently, inference declines
  (fans out) rather than guessing partial prefixes.
- Point writes always carry the key read from the entity — you never pass a `PartitionKey` by hand.

## Writes, ETags, patches

- Commits flush as batched point writes with **bulk execution** enabled.
- `[ConcurrencyToken]` on a `string` member (carrying `_etag`) turns `Modify`/`Merge` into
  conditional replaces (`If-Match`). A replace refused on its `_etag` (412), or finding the document
  removed (404), fails the commit with `ConcurrencyConflictException`, as on every engine; the other
  writes of the commit stand — see [Concurrency](../writing/concurrency.md).
- `UpdateManyAsync` renders **patch operations** (`Set`, `Increment`, array append/remove) — the
  provider queries the affected ids and patches per item **under the filter**
  (`PatchItemRequestOptions.FilterPredicate`), so an item that stopped matching is left alone and the
  count is the patches applied: a compare-and-set. `DeleteManyAsync` deletes each item under the
  `_etag` of a read that still finds it matching. (Before, the patch and the delete applied
  unconditionally to whatever the query had found.) A filter the store cannot evaluate as a patch's
  condition (text compared ignoring case, a test that [computes](#filters-that-compute), or one over an
  embedded array, which the SDK writes as a `JOIN`) patches under the `_etag` of a read instead, and a
  unique key taken that way is a `DuplicateKeyException` too. Both work on **at most 32 items at
  once**: each item is a read and a write of its own, and every match at once would be throttled
  (429) past the SDK's retries. Any number of paths: beyond the ten Cosmos DB
  takes in one patch, the item is patched several times in one transactional batch, the first patch
  under the filter, so it takes the whole update or none of it — the same holds for a member-scoped
  `ModifyAsync` (under the `_etag`), whose patches join an explicit transaction's batch.
- `UpsertAsync` reads the target and replaces (or patches) it under the `_etag` it read, or creates
  it; the id and a container's **unique key** hold a target unique within a partition, and only then
  is a concurrent upsert race-free. A 409 on a create is `DuplicateKeyException` (Cosmos DB names no
  key). See [Upserts and write outcomes](../writing/upserts.md).
- `BeginTransactionAsync` gives a `TransactionalBatch` — single partition and **at most 100
  operations** (a member-scoped `ModifyAsync` of more than ten members is one operation per ten), both
  enforced before anything is read, numbered or written, and the refused transaction's writes are
  discarded. Splitting it would give up the atomicity it exists for. A batch the store refuses throws
  `DuplicateKeyException` for a taken key, `ConcurrencyConflictException` for a stale token, and
  otherwise a `CosmosException` with the failing operation's status and the store's reason.

## Multi-region writes

A counter's `Patch` `Increment` and a lease's create and ETag-guarded replace are atomic **in the
region that applies them**. An account with multi-region writes applies a write to the copy in the
writer's region and converges the copies afterwards (by default, the last writer wins), so two
processes writing in two regions can both succeed: two inserts take the same number, two holders take
the same lock. Neither can be made safe from the client, and the region a client writes to moves on a
failover.

So the provider refuses them. The first use of `_sequences` or `_locks` in a process reads the
account (`ReadAccountAsync`, once per account and process), and an account listing more than one
writable region fails with `NotSupportedException` naming its regions. An account with a single write
region lists only that one, however many regions it reads from, and is unaffected. Store-generated
sequences and named locks need an account with a single write region; the rest of the provider (the
clock included) works on either.

## Reading shapes across documents

Cosmos DB has no join across containers, and the read shapes say what that costs instead of hiding
it ([Querying](../querying/includes.md) has the full tables):

- **Includes** load from the related container with **one second query** per path segment — the
  parents' keys read with `IN`, a shape's filter and the related entity's global one in its `WHERE`.
  Its order, skip and limit apply per parent as the rows are stitched, so every row the filters keep
  travels. The related documents hold the foreign key (`{Parent}Id`, or `[ForeignKey("Parent")]`), and
  both entities are registered in the model.
- **Relation counts** in a projection run as one grouped query per count
  (`SELECT fk, COUNT(1) … GROUP BY fk`); the parents are read whole and the map runs in memory.
- **Nulls** (and undefined) sort as the smallest value. A placement against that order on the first
  sort reads as two queries — the null rows and the rest — concatenated, the window carried across
  them; on a later sort, and on continuation paging or streaming, it is refused.
- **A computed sort key** (`x.PlacedAt.Year`, `x.Price * x.Quantity`) is refused by name before any request: Cosmos DB
  orders by property paths alone. Store the value as a member of the document. A number cast to a `double` or a `decimal`
  is still its path, and so is the member the application chooses in `x => byName ? x.Name : x.Code`. The order of an
  include may compute its key, as the related rows are ordered while they are stitched.
- **Pages without a total** are `OFFSET … LIMIT`; **distinct values** are `SELECT DISTINCT VALUE`.
- **Filters across relations** (`x.Items.Any(…)`, `x.Repository.WorkspaceId == w`,
  `x.Container == null`) resolve the related keys first — one `SELECT DISTINCT VALUE` over the related
  container per test, cross-partition unless its partition key pins it — and the read, count or
  set-based write takes `IN`/`NOT IN` over them; a set-based write's patch condition holds the keys.
  Give each related entity its own container (or a filter telling its documents apart): the key read
  takes every document the container returns. See [Relations and text in filters](../querying/predicates.md).
- **A member that may be null** reads as itself through `x.Weight.Value`, `x.Weight.HasValue` and `x.Weight ?? 0`, in filters,
  maps and aggregates, whether the document holds it as null or does not have it. A sort takes `x.Weight.Value` alone, since
  Cosmos DB orders by property paths. A plain `x.Name == null` finds the nulls alone: see
  [A document without the member](../querying/predicates.md#a-document-without-the-member-on-cosmos-db).
- **Text ignoring case** is `STRINGEQUALS`/`CONTAINS`/`STARTSWITH`/`ENDSWITH` with the case-insensitive
  flag; `string.Equals(a, b, comparison)` is rewritten to the instance form the SDK reads, and an
  array's `Contains` (which C# 14 binds to a span the SDK cannot evaluate) to `Enumerable.Contains`.

## Filters that compute

A filter may compute with the document (`x.Total * x.Quantity > 100`, `x.PlacedAt.Year == 2026`, `x.Name.Trim() == "ab"`), and
answers as C# does, whether a member without a value is null or absent. [Filters that compute](../querying/predicates.md#filters-that-compute)
lists the operations. The provider writes these tests in Cosmos DB's SQL itself: the SDK translates a part of them to something
else, such as a date's year to a property no document has. `Explain` shows the query that runs.

- **A date against a value** (`x.PlacedAt.Year == 2026`, `x.PlacedAt.Date == day`, `x.PlacedAt.AddDays(10) > since`) is a range of
  the property itself, which its index serves.
- **Any other computed test** is evaluated for each document the rest of the filter leaves, and is charged for them. Keep the
  partition key, or another selective clause, beside it.
- **A set-based update** by such a test patches each item under the `_etag` of a read that finds it matching: two round trips an
  item, where a filter that only compares members with values takes one.
- **Dates** are compared as C# compares them, computed with or not: two `DateTime` by their clocks, two `DateTimeOffset` by the
  moment they are, whatever digits and offset each document was written with. A sort by a date is still Cosmos DB's, which orders
  the texts: dates within one second, or written with different offsets, may come out of order.
- **Numbers** are doubles in Cosmos DB. What is computed from decimals is rounded to the 15 digits a double keeps, so
  `x.Fee + 0.2m == 0.3m` finds a fee of 0.1, and what is computed from floats is rounded to a float, as C# rounds it.
  A `float` member is compared as the range of numbers that read as that `float`, whatever digits its document holds (`0.1` or
  `0.10000000149011612`), which its index serves. JSON has no infinity: a `float` computed past the largest one is held as `1E150`,
  which is past any other, and what is computed from that one again is not C#'s. The emulator computes a named value again each time
  it is used, so a chain of four or more `float` computations may time out there.
- **`Count` of a list** in the document, and the `Length` of an array, count it as `Count()` does. A document without the list
  meets neither the test nor its negation, so no write takes it, unless the filter says what it counts for:
  `(x.Tags == null ? 0 : x.Tags.Count) == 0`.
- **A member of a derived type** is read through its cast, `((Cruise)x).BoardsAt > date`. A document without the member meets
  neither the test nor its negation where the member can't be null, and reads as one where it is null where it can.
- **`Length`** counts characters as Cosmos DB does: one for an emoji, where C# counts two.
- **A value a converter writes its own way**, a `TimeSpan` or a `Guid` is compared for equality. Computing with it is refused, and
  so is ordering it where the text the document holds does not sort as the value does: see
  [Members with a converter](#members-with-a-converter).

A query you write over the container or the set yourself is the SDK's to translate. A filter put on one with `ApplyQueryOptions` is
refused where the SDK would answer it wrongly, a test of [a member with a converter](#members-with-a-converter) included.

## Members with a converter

A property may have a converter of its own, which the other members of its type don't:

```csharp
[JsonConverter(typeof(JsonStringEnumConverter))]
public DayOfWeek Day { get; set; }          // "Monday"

[JsonConverter(typeof(CentsConverter))]
public decimal Price { get; set; }          // 1050 for 10.50

[JsonNumberHandling(JsonNumberHandling.WriteAsString)]
public decimal? Total { get; set; }         // "10.50"
```

The SDK writes a value by its type alone, so `x.Day == DayOfWeek.Monday` would look for `1` in documents that hold `"Monday"`.
The provider writes these tests itself, with the member's converter: in filters, set-based and partial updates, upserts, includes
and migrations. It asks the client's own serializer, so a client made with Newtonsoft follows Newtonsoft's `[JsonConverter]`.

- **Equality, `Contains` and null tests** compare with what the converter writes. A decimal written as a text is found with any
  number of zeros at its end.
- **Order** is the values' own where the converter's form sorts as they do: a number, a date from the year down. An enum written
  as text orders by its members' values. Any other form, such as a number as text (`"9"` is after `"10"`), is refused.
- **A value the converter shortens** is compared with what the document holds. Where a date is kept in whole seconds,
  `x.At >= since` with half a second in `since` leaves out the document of that second, as it does in C# over what was read.
- **A null the converter writes as a value**, such as `0` for no date, is still a null if the converter reads it back as one:
  `x.EndsAt < now` leaves it out, `??` replaces it, and `x.EndsAt == null` finds it.
- **Members compared with each other** have to be written alike. `x.Fee == x.Price` is refused when only one is in cents.
- **Refused, with the reason**: computing with such a member (`x.Price * 2`), incrementing it or appending to it in a set-based
  update, and comparing a `DateTimeOffset` whose converter writes its offset, since one moment then has several texts.

**A sort, a projection and an aggregate take what the document holds**: `"Friday"` sorts before `"Monday"`, and a price kept in
cents is projected and summed in cents. An entity that is read whole has each member as its converter reads it.

## What is honestly rejected

- **Typed `GroupByAsync`**: the SDK's LINQ emits `SELECT VALUE {…}`, which Cosmos SQL cannot
  combine with `GROUP BY`. The provider validates the shape (so the contract stays uniform) and
  throws pointing to the alternatives. A hand-built SQL pushdown is on the roadmap.
- **Cross-container UNION**: no native mechanism exists; combine branches client-side, consciously.
- Per-document data migrations on hierarchical-key entities point to `Run(...)` (there is no single
  partition field to read back).

## TTL

`[TimeToLive(seconds)]` / `.TimeToLive(span)` sets the container's `DefaultTimeToLive`: documents
expire that long after their **last write** unless they override it. See
[Time to live](../writing/ttl.md) for the cross-store semantics table.

## Named locks

A named lock is a **lease**: an item in the `_locks` container (partitioned by `/id`, created on first
use), written by a create that answers 409 while another owner's item is there, taken over only once
its `_ts` plus its lease is past the server's `GetCurrentDateTime()`, with a replace guarded by the
item's ETag, and renewed and deleted the same way. It is written outside the transactional batch, and
a dead holder's lease expires — see [Named locks](../writing/locks.md). An account with multi-region
writes is refused, as for the sequences ([Multi-region writes](#multi-region-writes)).

## Registration recap

```csharp
services.AddCosmosDatabase(connectionString, databaseName, model => { /* entities */ });
services.AddCosmosRepositories();
services.AddCosmosMigrations(assemblies);
// manual hosting: CosmosClientFactory.Create(connectionString, model) — same serializer contract
```
