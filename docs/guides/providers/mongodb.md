# MongoDB — deep dive

The most complete document-store provider: the official driver underneath, the full contract
surface on top, and the model (class maps, renames, converters) feeding **both** documents and
queries so they can never disagree.

## Capabilities at a glance

| Area | Support |
|---|---|
| Writes | staged → one ordered `BulkWrite` per collection; multi-document transactions on replica sets |
| Queries | filters/sorts/projections through the driver's LINQ over the class maps |
| Aggregates | `$group` pushdown for scalar aggregates and typed `GroupByAsync` (+ HAVING as `$match`) |
| UNION | one aggregation with **`$unionWith`** per extra branch; `Distinct` via `$group` |
| Includes | server-side `$lookup` joins (reference and collection navigations); a shaped include runs its `$match`/`$sort`/`$skip`/`$limit`, and any include the related entity's global filter, inside a `$lookup` pipeline (MongoDB 5.0+); every join reads the collection the unit of work keeps the related type in, an override of `CollectionName<TEntity>()` included |
| Read shapes | relation counts as `$lookup` + `$count`, nulls placed against MongoDB's order with an is-null flag, a [computed sort key](../querying/paging.md#a-computed-key) as a field added before the `$sort` and removed after it, `$skip`/`$limit` pages without a count, distinct values via `$group` — see [Querying](../querying/includes.md) |
| Filters across relations | the related keys resolved first — one aggregation per test over the related collection (`$match`, `$group` on the key), inside the open transaction's session — then `$in`/`$nin`; past 10,000 keys or 1 MiB of them, a `$lookup` in the read's own aggregation, and a set-based write runs over the matching ids in batches — see [below](#filters-across-relations-in-or-lookup) and [Relations and text in filters](../querying/predicates.md) |
| Text ignoring case | an escaped, anchored, case-insensitive regular expression (`/^…\z/i`); `ToLower() == v` keeps C#'s meaning (a value with an upper-case letter matches nothing) |
| Set-based writes | native operators: `$set`, `$inc`, `$mul`, `$push`, `$addToSet`, `$pull` |
| Concurrency | `[ConcurrencyToken]` → version-filtered conditional replaces/deletes |
| Named locks | **leases** in `_locks`: one conditional `findOneAndUpdate` upsert on the server's clock (`$$NOW`), acknowledged by a majority of the replica set, renewed while held, swept by a TTL index; a dead holder's lease expires — see [Named locks](../writing/locks.md) |
| TTL | `[TimeToLive]` → per-document TTL index (from `CreatedAt` or an explicit date member) |
| Dates | `[DateStorage]` (or `DateStorage(...)`) → a BSON date in UTC, rounded to the declared precision (at most 3: a BSON date keeps milliseconds), read back as UTC; filters serialize their constants through the same member serializer, and a date serializer of your own is asked what it writes of a date of yours beside one computed from the member too. `[Facet(Required = true)]` is ignored (a document has no column nullability), and `Explain()` says so |
| Ordered reads | `[ClusteringKey]` → compound index with directions |
| Migrations | collections, all index kinds (unique, filtered, text, TTL, composite), field ops, `Run` |

## The model feeds the driver

`[Entity]`, `[EntityKey]`, `[StoredAs]`, `[Unmapped]` and the fluent
`Collection/Key/Field/Ignore/Converts` all land in the driver's **class maps** — which the driver's
LINQ provider reads for every translation. Consequences worth internalizing:

- A `[StoredAs("n")]` member filters as `{ "n": … }` — renames are end-to-end.
- A `Converts(x => x.Grade, …)` member compares filter constants **through the converter** — an
  enum stored as `"premium"` matches `x.Grade == Grade.Premium`.
- `[EntityKey]` maps the member to `_id`; point lookups (`GetAsync`) resolve through the class map.

## Enums as labels, JSON members, store-generated members

The shared vocabulary (`[EnumType]`, JSON members, `[StoreGenerated]`) means here what it means on
every other provider, through MongoDB's own mechanisms:

- **Enums as labels** — `[EnumType]` on the enum, or `model.Enum<TEnum>()`, stores each member as
  its `[StoredAs]` label (or its name) as a BSON string. It is the member's serializer, so the
  LINQ pipeline, the filter of a set-based write and its `$set` all compare and write labels —
  `x.State == State.InProgress` (which the compiler turns into `(int)x.State == 1`) included. An
  ordered comparison compares the members' values, as C# does, sent as an `$in` over the labels whose
  member satisfies it, and an order by such a member sorts on the value each label stands for (an
  `$addFields` of a `$switch`, then `$sort`), shaped includes and union orders included. `MinAsync`/
  `MaxAsync` read the distinct members present and pick by value; a sum, an average and an aggregate of
  such a member in a group are refused; a group's `HAVING` on such a key compares by value. An enum
  declared neither way keeps its number. The driver's serializers are global and fixed on
  first use: declare `Enum<TEnum>()` before the first read or write (a late declaration refuses).
- **JSON members** — `JsonDocument`, `JsonElement` and `JsonNode` are embedded as the BSON value
  their JSON is: an object as a document, an array as an array, a scalar as the scalar. They come
  back equal, and `null` stays `null`. Names starting with `$` or holding a `.` (a JSON Schema's
  `$schema`, `$id`, `$ref`) are stored as they are by every write — an insert, a replace, a modify of
  the members named, an upsert, a set-based update — on MongoDB 5.0 or later; an earlier server
  refuses such names on any write, an insert included.
- **Sequence** — an atomic counter: one document per `<collection>.<element>` in `_sequences`, the
  collection being the one the unit of work keeps the entity in (its `CollectionName<TEntity>()`,
  overridden or not, so two units that keep an entity in two collections number each on its own),
  advanced by `findOneAndUpdate` with `$inc` (created on first use above the highest number the
  collection already holds, so a counter that takes over a collection numbered before never repeats
  one of its numbers), one `$inc` per counter for a
  whole commit, acknowledged by a majority of the replica set (a `w:1` acknowledgement can be rolled
  back by a failover, and the number handed out again). No number is ever handed out twice. The
  counter advances **outside** the open transaction, as a PostgreSQL sequence's `nextval` does:
  transactions inserting into one collection at once never wait on, or conflict over, its counter,
  and a transaction that rolls back leaves the numbers it took unused — a gap, as on PostgreSQL. A
  commit that fails before it writes (the clock or a counter could not be read) keeps its inserts
  staged, and the retried commit gives them their values again; a counter advanced before the
  failure leaves a gap, never a repeat.
- **Clock** — the server's clock (`hello`'s `localTime`), read once per commit and given to every
  insert of it, the way PostgreSQL's `now()` is the transaction's time.
- **Updates keep them** — a staged replace becomes one pipeline update (`$replaceWith` over
  `$mergeObjects` of the entity and the stored elements), so it never writes a store-generated
  element (MongoDB 4.2 or later). A set-based update writes only what it names.

```csharp
model.Enum<Channel>()
     .Entity<Receipt>(entity => entity
         .Generated(x => x.Number)                          // Sequence: inferred from an integral member
         .Generated(x => x.IssuedAt, StoreValue.Clock));    // Clock
```

`Explain()` names the labels, the embedded JSON and the store-generated members.

## Set-based updates, natively

```csharp
await repo.UpdateManyAsync(
    p => p.Category == "Peripherals",
    p => new Product
    {
        Price = p.Price * 0.9m,                    // $mul
        Quantity = p.Quantity + 1,                 // $inc
        Tags = p.Tags.Add("sale"),                 // $push  (.AddUnique → $addToSet)
        Flags = p.Flags.Remove("new"),             // $pull
    });
```

The update factory renders as one native `UpdateMany` — no documents load, no round-trips per
entity.

`UpdateManyAsync` returns the documents the filter **matched** (it used to return the ones modified,
so a compare-and-set that wrote the same value read as a lost race), and goes through the set like
every other provider's: a soft-delete entity's `DeleteManyAsync` stamps `DeletedAt`, and an update
stamps `UpdatedAt`.

## Upserts and write outcomes

`UpsertAsync` is `findOneAndUpdate` of the target and, when nothing matches, an upsert of
`$setOnInsert` (the update runs again when that finds the target after all). With a unique index on
the target, ten concurrent upserts leave one document; without one, MongoDB itself can insert twice.
An entity whose id is unset is a new document: it takes the id the driver generates on insert (an
`ObjectId`, a string represented as one, a `Guid`) before the upsert filters by it, or inserts it on
another target — never an empty `ObjectId` or a null `_id` that the next new entity would be merged
into.
`InsertManyAsync(…, skipDuplicates: true)` is an unordered `insertMany` discarding only E11000 — except
inside a transaction, which MongoDB aborts on any write error: there the `_id`s and every unique
index's values are looked up inside the session first, and only the free documents are inserted (a
concurrent writer taking a key in between surfaces as MongoDB's transient write conflict).
`UpdateAndGetAsync` runs `findOneAndUpdate` per matching document. E11000 — from a write, a bulk write
or a command — is `DuplicateKeyException` naming the index. See
[Upserts and write outcomes](../writing/upserts.md).

## Filters across relations: `$in` or `$lookup`

A filter that crosses a relation (`x.Mentions.Any(m => m.UserId == u)`, `x.Repository.WorkspaceId == w`,
`x.Container == null`) first reads the distinct keys of the related documents that meet it — one
aggregation, inside the open transaction's session, through the asynchronous API with the read's
cancellation token (the synchronous reads use the synchronous API). Which form the test then takes
depends on how many keys that read finds:

- **Up to 10,000 keys and 1 MiB of them**: an `$in` over them (`$nin` negated) in the read's
  `$match`, so the owner's key is matched through its own index.
- **Past either bound**: the key read stops there (the keys are never all held), and the test runs
  in the read's own aggregation instead — a `$lookup` of one related document meeting the condition
  (and its type's global filter), correlated by the owner's key and the related key, whose presence
  is the test's answer (MongoDB 5.0 or later). An `$in` past 16 MB would not even reach the server;
  the `$lookup` has no such bound, and costs a lookup per owner document that reaches it — an index
  on the related key (`x.ItemId` for a collection) keeps each to one seek.
- **A set-based write past the bound** (`UpdateManyAsync`, `DeleteManyAsync`, `UpdateAndGetAsync`):
  a write's filter cannot hold a `$lookup`, so one aggregation that holds it reads the ids of the
  documents the filter matches, with each relation's answer for each, and the write runs over them in
  batches of 10,000 ids or 1 MiB, each filtered on its ids and on the rest of the filter again. The
  relations are taken as they held when they were read, as the keys of the `$in` form are.

## Embedded vs referenced

MongoDB's idiom is embedding, and the engine respects it: embedded objects and collections
serialize with the document, filter with dotted paths, and need no `Include`. `$lookup` includes
exist for genuinely referenced designs. Choose per aggregate, not per framework limitation.

A filter and a relation count tell the two apart by the element's type. A member is a relation when its
elements hold the owner's key **and** live in a collection of their own: they are entities (`IEntity`), or
the model or `[Entity("lines")]` names their collection. Anything else is part of the document, even with an
`OrderId` that repeats the order's key, and `x.Lines.Any(l => l.Quantity > 5)` reads the embedded array.

## Sessions and transactions

`BeginTransactionAsync` opens a session (replica set required); staged writes flush inside it and
reads through the repositories see the session's writes. They come from the primary, wherever the client
[sends its other reads](#reading-from-secondaries). Without a transaction, each `Commit` is
an ordered bulk write per collection — per-document atomicity, the store's own guarantee.

## Reading from secondaries

A client can send its reads to secondaries (`readPreference=secondary` in the connection string) or ask
for another read concern (`readConcernLevel=majority`). The repositories' reads follow it. The reads that
decide a write do not: a secondary that lags would decide it on what is no longer true. These always come
from the primary, at read concern `local`:

- the migration history, so a migration already recorded is not applied again;
- what a set-based write reads before it writes: the related keys and ids of a
  [filter across a relation](#filters-across-relations-in-or-lookup), and the documents `UpdateAndGetAsync`
  updates;
- the highest number a collection holds, where a new counter starts;
- the unique indexes `InsertManyAsync(…, skipDuplicates: true)` looks its keys up by inside a transaction;
- the collections and indexes the [drift check](../migrations/tooling.md) compares with the model.

After a failover the new primary has every write that a majority of the replica set acknowledged. A client
that writes with `w=1` gives that up for what the application writes. Its migrations
[wait for a majority all the same](#migrations-on-a-replica-set).

An explicit transaction reads from the primary too, every read of it, since MongoDB takes a transaction's
reads nowhere else. It begins at the client's read concern and commits at the client's write concern,
except for the two read concerns MongoDB refuses in a transaction:

- `available`: the transaction begins at `local`, which promises more;
- `linearizable`: every level MongoDB takes there promises less, so its error stands.

After the transaction, the same unit of work reads where the client sends it again. If the secondary does
not have what the transaction wrote yet, the read waits until it does (at `available` it does not wait, and
returns what the secondary has). Another unit of work's reads do not wait.

## Migrations on a replica set

Each step of a migration, and then its record in the history, waits until a majority of the replica set has
it, whatever the connection string asks for (`w=1` included). A write that the primary alone has is gone
when another node is elected, and a record that outlived its steps would keep them from ever running again.
So a failover in the middle of a run leaves both the step and the record, or a migration that is still
pending and that the next run applies [from its first step](../migrations/index.md#a-migration-that-was-not-recorded).

**A `Run` step gets the same from the handle it receives.** What it writes through
`context.AsMongo().Database` waits for a majority, unless the step names another write concern. These do not
take it from the handle:

- a transaction, which commits with the client's write concern unless its options name one;
- a command sent with `RunCommandAsync`, which has the `writeConcern` written in it, or the server's default;
- a client, a database or a repository of your own.

```csharp
.Run(async (context, ct) =>
{
    var database = context.AsMongo().Database;
    using var session = await database.Client.StartSessionAsync(cancellationToken: ct);
    session.StartTransaction(new TransactionOptions(writeConcern: WriteConcern.WMajority));
    // …
    await session.CommitTransactionAsync(ct);
});
```

What a `Run` step reads through the handle still follows the client's read preference. With
`readPreference=secondary`, read what the step decides by with `.WithReadPreference(ReadPreference.Primary)`.

**When no majority answers, the run waits.** The client's `wtimeout` (`wtimeoutMS` in the connection string)
and the token given to `RunAsync` end the wait, and so does a primary that steps down because it lost the
others. The run then fails, and the next one goes on from what is there. The runner's lock is released with a
majority too, so the failure can take up to [`LeaseDuration`](../writing/locks.md#tuning) longer to reach
you, 30 seconds by default.

An index over a collection that holds documents is the exception: the server builds it on every voting node
that holds data before it answers, and `wtimeout` does not end that wait. The token does.

A standalone server acknowledges by itself, and its migrations run as they do anywhere.

## Registration recap

```csharp
services.AddMongoRepositories(connectionString, "shop", model => { /* fluent model */ });
services.AddMongoMigrations(assemblies);
```
