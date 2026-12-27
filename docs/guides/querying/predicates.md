# Relations and text in filters

A filter can compute with the row, test what an entity is related to, and match text without regard to
case — with the same C# expression on every store, each through its own mechanism.

```csharp
// The items that mention a user, the mention not deleted:
var mentioned = await items.GetFilteredAsync(
    x => x.Mentions.Any(m => m.UserId == userId && m.DeletedAt == null));

// Every artifact of a workspace's repositories, gone in one call (it returns how many):
var deleted = await artifacts.DeleteManyAsync(x => x.Repository.WorkspaceId == workspaceId);

// A name, whatever its case:
var acme = await companies.GetFilteredAsync(
    x => x.Name.Equals("ACME CORP", StringComparison.OrdinalIgnoreCase));
```

## Optional filters

A clause that reads nothing of the entity is known before the query runs, so it **decides or goes away**
and never reaches the store. The usual way to write a filter whose parts are optional works on every one:

```csharp
// name and status are what the caller sent, either may be null:
var found = await items.GetFilteredAsync(
    x => (name == null || x.Name == name) && (status == null || x.Status == status));
```

| `name` | `status` | What the store receives |
|---|---|---|
| `"a"` | `null` | the test of `Name` alone |
| `null` | `null` | no filter: every row the read's scope allows |

The clause that is left out is not evaluated either, as in C#: `ids == null || ids.Contains(x.Id)` is safe
when `ids` is null.

A filter that is **always false** (`x => ids != null && ids.Contains(x.Id)` with a null `ids`) matches no
row: a read comes back empty and a set-based write changes nothing. Cassandra answers it without a scan,
so it needs no opt-in.

A filter that is **always true** is no filter at all, **in a write too**:

```csharp
// With a null title this deletes every item the repository can see.
await items.DeleteManyAsync(x => title == null || x.Title == title);
```

Check the value before a set-based write whose filter is optional. Cassandra alone refuses such a write,
since its filter has to name a partition.

## Filters that compute

A filter may compute with the row, on either side of a comparison and anywhere under `&&`, `||` and `!`. The database
computes it, and answers the rows C# would:

```csharp
x => x.ShippedAt > x.PlacedAt                       // two members
x => x.Total * x.Quantity > 100                     // arithmetic
x => (x.Discount ?? 0) > 5                          // a default
x => x.ShippedAt.HasValue && x.Name.Length > 3      // what a value holds
x => x.PlacedAt.Year == 2026                        // a part of a date
x => (int)x.Total == 10                             // a cast that drops the fraction: 10.90 passes
x => x.Legs.Any(leg => leg.Distance > x.Quantity)   // a related row beside the row's own members
```

| | What a filter may compute |
|---|---|
| Members and numbers | one member against another; `+ - * / %` between members and values (`/` between whole numbers drops the fraction, as in C#); a cast; `Math.Abs`, `Round` (to digits, and `AwayFromZero`), `Floor`, `Ceiling`, `Truncate`, `Min`, `Max`, `Sign`, `Sqrt`, `Pow` |
| Nulls and choices | `??`, `GetValueOrDefault()`, `HasValue`, `Value`, `condition ? a : b` |
| Texts | `Length`, `+` with a text or a whole number, `Substring`, `Replace`, `Trim`, `TrimStart` and `TrimEnd` (of white space, or of the characters given), `ToLower`, `ToUpper`, `string.IsNullOrEmpty`, `string.IsNullOrWhiteSpace`; `Contains`, `StartsWith` and `EndsWith` of another member or of a computed text |
| Dates | `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `DayOfYear`, `DayOfWeek`, `Date`; `AddYears`, `AddMonths`, `AddDays`, `AddHours`, `AddMinutes`, `AddSeconds` by a value or by a member; `Db.Year`, `Db.Month`, `Db.Day` |

| Store | Where it runs |
|---|---|
| PostgreSQL, SQL Server, MySQL, MariaDB | in the statement's `WHERE`: reads, counts, aggregates, set-based writes, global filters, filtered includes |
| MongoDB | in the `$match`, as an `$expr`: the same operations (`AddMonths` and `AddYears` need MongoDB 5.0 or later). A related document is tested against values only |
| Cosmos DB | in the query's `WHERE`: the same operations. A related document is tested against values only. What a document holds and what each filter costs is in [Filters that compute](../providers/cosmosdb.md#filters-that-compute) |
| Cassandra | CQL computes nothing in a `WHERE`: behind `.AllowClientEvaluation()`, with the same answers. A write by such a filter is refused before it writes. A date against a value is the exception (below) |

**A null** computes to a null, and a comparison answers for it what C# answers for a nullable operand: `x.Discount * 2 > 5`
is false for a null `Discount`, and its negation true. Where C# would throw over a null (`x.Name.Length`,
`x.ShippedAt.Value.Year`), the value is null too. Text added to a null is the text.

**A division by zero** is not what C# makes of it, for a `double` neither: it fails the query on PostgreSQL, SQL Server and
MongoDB, and is a null on MySQL, MariaDB and Cosmos DB. Where a divisor may be zero, choose the value before comparing it, which
every store does in that order: `(x.Volume != 0 ? x.Weight / x.Volume : 0) > 5`. A test beside it guards nothing
(`x.Volume != 0 && x.Weight / x.Volume > 5`): SQL Server and PostgreSQL may run the two in either order.

**The same answer on every store.** A database's own function often means something else, so each is written for C#'s
meaning: a half rounds to the even neighbour, `Trim()` takes off every white space C# knows and not spaces alone, a
trailing space counts in `Length`, a day added is 24 hours across a change to summer time. The parts of a date are read
in **UTC**, whatever the session's time zone.

**A `float`** is computed, compared and read with the digits C# has of it: `x.Reading == 0.1f` finds what was saved as `0.1f`, and
`x.Reading * 3f == 0.3f` answers as C# does. Beside a `double` (`x.Reading > 0.1`), the value is turned into the `float` that
answers the same, so that the column's own index still serves it. A cast of a `double`
member, `(float)x.Weight == 2.9f`, is compared as the range of doubles that read as that `float`, which an index serves as well. The
cast itself runs for each row of a `decimal`, of two members compared, and of a list of more than 64 values. A `double` a
converter writes is not cast in the store: that filter needs `AllowClientEvaluation()`, and so does one over a Cassandra
partition key, whose ranges are of its token.

**A date of yours** beside a computed one counts as it does beside the member itself. A `DateTime.Now` is the moment it is on
PostgreSQL, MongoDB and Cassandra, and beside a member declared with `[DateStorage]` on every store; MySQL, MariaDB, SQL
Server and Cosmos DB compare any other member with its clock. `DateTime.UtcNow` is the same on all of them. A day
(`x.PlacedAt.Date`, or one moved from it) is read off a calendar: `DateTime.Today` beside it is that day, on every store. So are
the year, the hour and the other parts of a date of yours: `(x.ShippedAt ?? DateTime.Now).Hour` is the hour on your clock where
there is no `ShippedAt`.

**Two texts** compare under the comparison their columns declare. When two columns declare different ones, the stricter
is used.

**What an index serves.** A computed value has no index of its own, so the store computes it for every row the rest of
the filter leaves: keep a selective clause beside it. A date against a value is written as a range of the member itself,
which its index serves, and which Cassandra runs too:

| You write | The store receives |
|---|---|
| `x.PlacedAt.Year == 2026` | `placed_at >= '2026-01-01' AND placed_at < '2027-01-01'` |
| `x.PlacedAt.Date == day` | `placed_at >= day AND placed_at < day + 1` |
| `x.PlacedAt.AddDays(10) > since` | `placed_at > since - 10 days`, computed beforehand |

**What no store computes** is refused by name, and runs behind `.AllowClientEvaluation()`: a method of your own that the
dialect has no `Functions.Map(…)` for, `Normalize()`, `ToLower` and `ToUpper` of a given culture, a decimal or a date turned into a text, whose form depends on the
culture. PostgreSQL and SQL Server have no remainder of a `double`, and refuse it too. Cosmos DB has no client evaluation to opt into: a
function its SDK translates (`IndexOf`, `RegexMatch`) still runs, and what the SDK would answer wrongly is refused.

## Filters across relations

A filter accepts, over the navigations the model declares (the ones [includes](includes.md) follow):

| You write | It means |
|---|---|
| `x.Items.Any()` / `!x.Items.Any()` | the entity has related rows / has none |
| `x.Items.Any(i => …)` / `!x.Items.Any(i => …)` | some related row meets the condition / none does |
| `x.Items.All(i => …)` | every related row meets it (true when there are none) |
| `x.Repository.WorkspaceId == w` | the referenced row meets the test — any test that reads only that row: a comparison, a string match, a call |
| `x.Repository.Space.WorkspaceId == w` | the same, one reference further |
| `x.Container == null` / `!= null` | there is no referenced row (the foreign key unset, **or naming no row**) / there is one |

They combine with the entity's own members under `&&`, `||` and `!`, and they apply to **reads,
counts, `UpdateManyAsync`, `DeleteManyAsync` and `UpdateAndGetAsync`** alike. A related entity's
global filter (its tenant scope, its soft-delete) applies to the related rows, as it applies to a read
of that entity.

A navigation is the one an include would load: a reference whose foreign key the entity holds
(`{Nav}Id` by convention), or a collection whose rows hold a foreign key back to it (`{Entity}Id`);
on the relational engine `Reference(…)`/`Collection(…)` declare others, on the document stores and
Cassandra `[ForeignKey("Owner")]`. A class-typed member with no foreign key is an embedded document,
filtered as one (`x.Address.City == …`). Both entities are registered in the model; on MongoDB, which needs no
registration, an element that is not an entity is embedded whatever keys it carries
([how it tells](../providers/mongodb.md#embedded-vs-referenced)).

### How each store runs it

| Store | A read or a count | A set-based write |
|---|---|---|
| PostgreSQL, SQL Server, MySQL, MariaDB | a **correlated `EXISTS`** (`NOT EXISTS` for `!Any`, `All` and `== null`) in the statement's own `WHERE` — one statement, inside the transaction | the same `EXISTS` in the `UPDATE`/`DELETE` — one statement; on MySQL and MariaDB, when the relation reads the written table itself, the matching keys are read first with `FOR UPDATE` and the write runs by them (below) |
| MongoDB | the **related keys resolved first**: one aggregation over the related collection per test (`$match`, then `$group` on the key), inside the open transaction's session, then `$in` (`$nin`) over them; past 10,000 keys or 1 MiB of them, a **`$lookup`** of a related document meeting the test, in the read's own aggregation | the same: the keys first, then `updateMany`/`deleteMany`/`findOneAndUpdate` filtered by them — a write's filter cannot hold a `$lookup`, so past the bound one aggregation with it reads the matching ids, and the write runs over them in batches |
| Cosmos DB | the **related keys resolved first**: one `SELECT DISTINCT VALUE` over the related container per test (cross-partition), then `IN` (`NOT IN`) over them | the same; each item is then patched (or deleted) **under the filter holding those keys** |
| Cassandra | the **related keys resolved first**, through the same planner and gates as any read and **under the read's own opt-ins** — a related read that names none of the related table's partitions (a test with no condition among them) is a scan, behind `.AllowFiltering()` — then `IN` over them where the table's key serves it, in chunks of 100 keys — `NOT IN` and anything else CQL cannot express runs client-side behind `.AllowClientEvaluation()` | the keys first, then the write finds its rows by them as by any key: a write carries no opt-ins, so its related read has to be partition-scoped — by the relation's condition, or by the rows the write finds when its filter names the written table's partition — and is refused otherwise; a negated test leaves out, of the rows the rest of the filter finds, those whose key the related read returned, and writes each other row by its full key in a lightweight transaction |

```sql
-- relational: x => x.Mentions.Any(m => m.UserId == @u && m.DeletedAt == null) && x.Container == null
SELECT … FROM "items"
WHERE (EXISTS (SELECT 1 FROM "mentions" "eq_rel0"
               WHERE "eq_rel0"."item_id" = "items"."id"
                 AND ("eq_rel0"."user_id" = @p0 AND "eq_rel0"."deleted_at" IS NULL))
   AND NOT (EXISTS (SELECT 1 FROM "containers" "eq_rel1" WHERE "eq_rel1"."id" = "items"."container_id")))
```

`Explain()` names the mechanism: the relational plan shows the `EXISTS` and a note per relation; the
other stores' plans note what is read first and from where (the key lists show empty there — an
explain runs nothing).

### What each store costs, and what it guarantees

- **Relational** stores join on the server: the subquery is correlated on the foreign key, so an
  index on it (the migrations' `Index(x => x.ItemId)`) makes each test an index probe. The relation
  is evaluated by the statement itself, under the isolation of the transaction it runs in.
- **MongoDB, Cosmos DB and Cassandra** read the related keys **before** the filtered read or write,
  and **every key travels** into its `IN` — a test that matches many related rows makes a long list.
  `!x.Runs.Any()` and `x.Container == null` read the keys of *every* related row (over the whole
  collection, container or table), so they cost a full read of the related keys, which Cassandra
  makes only behind `.AllowFiltering()`, and a Cassandra write only for the rows it finds. MongoDB stops
  reading them past 10,000 keys or 1 MiB and joins the related documents with a `$lookup` in the read's
  own aggregation instead, one lookup per owner document — index the related key, as on the relational
  stores (see [MongoDB](../providers/mongodb.md#filters-across-relations-in-or-lookup)).
- The keys and the read are **two operations**, not one snapshot: a related row written between them
  is seen or not by chance. MongoDB reads both inside the open transaction's session, so inside an
  explicit transaction they are one snapshot; Cosmos DB and Cassandra have no read transaction to
  hold them together. On Cosmos DB a set-based write's condition holds the resolved keys: an item
  is written only while its foreign key is still one of them.
- **Cosmos DB** reads the related container cross-partition unless its partition key pins it, and a
  container shared by several entity types returns every type's documents to the key read — give
  each related entity its own container, or a global filter that tells its documents apart.
- **Cassandra** applies its gates to the related read: a read that names none of the related
  table's partitions — a test with no condition (`x.Runs.Any()`, `!x.Runs.Any()`,
  `x.Container == null`) reads every related row's key — or an `IN` the related table's key does not
  serve needs `.AllowFiltering()`, a condition CQL cannot express (`!=`, a null test, `NOT IN`) needs
  `.AllowClientEvaluation()` — both on the read's own options, which the related read inherits, and
  checked before anything is read. Model the related table partitioned by the key the filter names,
  and the relation is one routed query; the `IN` the keys make runs in chunks of 100 keys, a query
  each. An `IN` over a clustering column pushes down only when every clustering column before it is
  restricted too (CQL refuses it otherwise, `ALLOW FILTERING` or not): `keys.Contains(x.Id)` on a table
  clustered by another column before `Id` runs client-side, behind `.AllowClientEvaluation()`. A
  set-based write carries no opt-ins, so its related read has to be partition-scoped: by the
  relation's condition, or — when the write's filter names the written table's partition — by the
  rows the write finds, their keys read from the related table by its partition key
  (`x.Space == s && !x.Runs.Any()` reads only the runs of the items of `s`); any other is refused. A
  set-based write with a negated relation cannot put `NOT IN` in a lightweight transaction's `IF`, so
  it reads the rows the rest of its filter finds (under the written table's partition, which the
  filter has to name), leaves out those whose key the related read returned, and writes each other row
  by its full key, `IF` the filter's other conditions still hold and every column the negated test read
  (`ContainerId`) still holds the value read — `IF EXISTS` when there is nothing else to hold. A row it
  meets that was not among the rows its relation was read for is left alone. The count is the
  transactions Cassandra applied.
- **MySQL and MariaDB** refuse an `UPDATE`/`DELETE` whose subquery reads the table being written
  (error 1093), as a self-referencing relation does (a node filtered by its children). There a
  set-based write reads the matching keys first, inside the operation's transaction (the open one, or
  its own), with `SELECT … FOR UPDATE` — a `SELECT` may read its own table — so the set cannot change
  before the write; the `UPDATE`/`DELETE` then runs by those keys, the filter's other conjuncts still
  applied. PostgreSQL and SQL Server keep the single statement.

A relation test may read the entity's own members beside the related row's
(`x.Items.Any(i => i.OwnerId == x.CreatedBy)`) on the **relational** engines, where both rows are in the
statement. The other stores read the related rows first, before any row of the entity is known, so they
compare them with **values** and refuse that test with the reason. A collection navigation used otherwise
than through `Any`/`All` (`x.Items.Count > 0`) is refused on every store.

A choice may guard a relation, and every store answers each side of it on its own:
`x.Carrier == null ? x.Weight > 5 : x.Carrier.Limit > 5` keeps the rows with no carrier that weigh more than 5, and so does
`(x.Carrier == null ? x.Weight : x.Carrier.Limit) > 5`. The same goes for `??`, `&&` and `||` inside a comparison.

The condition is **written inline**: `x.Items.Any(i => i.Done)`. A condition held in a delegate — a
`Func<Item, bool>` variable, a compiled expression (`expr.Compile()`), a method group — has no body the
store could run, and dropping it would answer another question (whether any row is related at all), so
`Any`, `All` and a relation count (`x.Items.Count(f)`) refuse it with a `NotSupportedException` naming
the navigation (`'Items.Any'`) and saying to write the lambda inline.

## What a negation keeps

A comparison with a null is false in C#, so its negation is true. Every store answers that, whatever the
negation covers and however deep it sits:

| You write | A row whose `Name` is null |
|---|---|
| `!(x.Kind == 1 && x.Name == "b")`, `!(x.Kind == 1 \|\| x.Name == "b")` | `Name == "b"` is false for it: it comes back, unless `Kind` decides otherwise |
| `!names.Contains(x.Name)` | comes back, unless `names` holds a null |
| `!x.Name.StartsWith("b")` (and `Contains`, `EndsWith`) | comes back: a null has no text to match, where C# would throw |
| `!(x.Weight > 3 && x.Kind == 1)`, with a null `Weight` | comes back |
| `x.Items.All(i => i.Count == 1 && i.Label == "a")`, with an item whose `Label` is null | that item fails the condition, so the entity does not |

`UpdateManyAsync`, `DeleteManyAsync`, `CountAsync` and a global filter read a filter the same way: **a delete by a
negated filter deletes the rows without a value too**. Add `x.Name != null &&` to leave them alone.

SQL and Cosmos DB cannot decide a test over a null, nor its negation, so each test under a `NOT` says that it is
false there: `NOT (kind = 1 AND (name = 'b' AND name IS NOT NULL))` on the relational engines, `NOT (c.kind = 1 AND
(IS_DEFINED(c.name) AND NOT IS_NULL(c.name) AND c.name = "b"))` on Cosmos DB, where a member the document does not
have reads as null. A member that cannot be null (`string Name`, `int Kind`, a required column) keeps the plain form,
which is the one an index serves. The exception is [a list member](#contains-on-lists-and-arrays) that is null.
The condition over a group answers a null the same way: see [HAVING semantics](aggregates.md#having-semantics).

A **partial index** whose predicate negates is written in the same form. On PostgreSQL, one that an earlier version
created keeps the form it had. An upsert still finds it by its conflict filter, but a read by that filter now returns
rows the old index does not hold, so it is served another way until the index is created again.

## A member that may be null, through `Value`, `HasValue` or a default

Every store reads these, negated or not:

| You write | An entity whose `Weight` is null |
|---|---|
| `x.Weight.Value > 5` | reads as `x.Weight > 5`, which is false for it, where C# would throw |
| `x.Weight.HasValue`, `x.Weight.HasValue == false` | false, true |
| `(x.Weight ?? 0) < 3` | compares the default, so it comes back |
| `(x.Priority ?? Priority.Low) >= Priority.High` | compares the default by its value, on an enum kept as its labels too |

On Cosmos DB, `Value` is the member itself, the form an index serves. `HasValue` is `IS_DEFINED(c.weight) AND NOT
IS_NULL(c.weight)`. A default is computed for each document, as `(NOT IS_DEFINED(c.weight) OR IS_NULL(c.weight)) ? 0 :
c.weight`, since Cosmos DB's own `??` leaves a null as it is. Maps and aggregates read a member the same way. A sort takes
`x.Weight.Value`, and refuses the other two.

### A document without the member, on Cosmos DB

A member added to an entity is missing from the documents written before it. Cosmos DB tells that from a null, and a filter
that negates nothing follows it: `x.Name == null`, `x.Name != v` and a list that holds null `.Contains(x.Name)` **leave those
documents out**, and so does the soft-delete filter (`x.DeletedAt == null`). `!(x.Name != null)` finds both kinds, as every
negated filter does, and so does `!x.Weight.HasValue`.

MongoDB reads a missing member as null in every filter. In a projection or an aggregate its driver holds a missing member
unequal to null, so `x.Weight.HasValue` is true there: write `x.Weight ?? 0`.

## Text without regard to case

| You write | It matches |
|---|---|
| `string.Equals(x.Name, v, StringComparison.OrdinalIgnoreCase)`, `x.Name.Equals(v, …IgnoreCase)` | the whole text, whatever the case |
| `x.Name.Contains(v, …IgnoreCase)`, `StartsWith`, `EndsWith` | a part of it, whatever the case |
| `x.Name.ToLower() == v`, `x.Name.ToUpper().StartsWith(v)` (and `Contains`, `EndsWith`, `Equals`) | the member's lower- or upper-cased text against the value **as it is** — as in C#, `ToLower() == "ACME"` matches nothing |

A **negated equality** keeps the rows whose member is null, on every store, as C# does:
`!string.Equals(x.Name, v, StringComparison.OrdinalIgnoreCase)` is true for a null `Name`, and
`!x.Name.Equals(v, …IgnoreCase)`, `!v.Equals(x.Name, …IgnoreCase)`, `x.Name.ToLower() != v` and
`!(x.Name.ToUpper() == V)` read the same way, as `x.Name != v` does (see
[What a negation keeps](#what-a-negation-keeps); the residual on Cassandra, where a null member's
text fails a text test and stays null when folded instead of throwing).

A **null value**: `string.Equals(x.Name, null, …IgnoreCase)` (either argument) and
`x.Name.Equals(null, …IgnoreCase)` are `x.Name == null` on every store, and `Contains`/`StartsWith`/
`EndsWith` against null is refused (`NotSupportedException`), as C# refuses it. A folded text against
null is the member's own null test on every store, since null folds to null and a text to a text:
`x.Name.ToLower() == null` (and `ToUpper()`, the invariant forms, `null` on either side) holds for a
null `Name`, `!= null` for the others, and `x.Name.ToLower().Equals(null)` for none, so its negation
holds for every row (`IS NULL`/`IS NOT NULL`, pushed down, on the relational engines; the residual on
Cassandra, behind `.AllowClientEvaluation()`, as any null test there). On Cosmos DB, whose
`STRINGEQUALS`, `STARTSWITH` and `LOWER` answer undefined for null, `string.Equals(x.A, x.B, …)` also
holds where both are null, and a test with no member is evaluated as C# evaluates it.

`InvariantCultureIgnoreCase` reads as `OrdinalIgnoreCase`. The value's wildcard characters are
**literal** on every store (`%`, `_`, `[`, a regular expression's metacharacters), escaped where the
store needs it. A one-argument `Contains`/`StartsWith`/`EndsWith` keeps following the store's
collation, as equality does: declare `[Facet(Comparison = …)]` or `CompareText(…)` for the same answer on
every engine (see [Annotations](../modeling/annotations.md)).

| Store | Mechanism | Cost |
|---|---|---|
| PostgreSQL | `lower(col) = lower(@p)`; `col ILIKE @p ESCAPE '!'` for a part of it | an expression index on `lower(col)` serves equality; a declared search index (GIN trigram) serves `ILIKE` |
| SQL Server | `LOWER(col) = LOWER(@p)`, `LIKE` with `%`, `_` and `[` escaped | a `LOWER()` call defeats a plain index; a persisted computed column can carry one |
| MySQL / MariaDB | `LOWER(col) = LOWER(@p)`, `LIKE … ESCAPE '!'` | as SQL Server; the default collations also ignore accents, so `é` matches `e` under them |
| MongoDB | an escaped, anchored, case-insensitive regular expression (`{ name: /^acme corp\z/i }`) | a case-insensitive regular expression scans the index (or the collection): it cannot seek |
| Cosmos DB | `STRINGEQUALS`, `CONTAINS`, `STARTSWITH`, `ENDSWITH` with their case-insensitive flag (`LOWER`/`UPPER` for the folded forms) | a case-insensitive comparison scans (the index, or the documents of the query's scope) where a case-sensitive one seeks: its RU charge follows what it scans |
| Cassandra | a `LIKE` on a SASI index the member declares case-insensitive (`SearchIndex(x => x.Name, CassandraSearchMode.Contains, caseInsensitive: true)`, or `[SearchIndex(CaseInsensitive = true)]`) **and the cluster holds case-insensitive** | the index serves the match; elsewhere — no such index, an index the cluster holds case-sensitive, a literal `%` in the value (SASI's `LIKE` has no escape), a mode that cannot serve the position — the test runs client-side behind `.AllowClientEvaluation()` |

On Cassandra the declaration alone never pushes a match that ignores case down: the read looks up the
index in `system_schema.indexes` (the SASI index on the column, as `EnsureCollection()` names it) and
takes the declaration only where that index has the non-tokenizing analyzer, `case_sensitive: false`
and a mode that serves the declared one. A declaration turned case-insensitive on an index that already
exists changes nothing on the cluster until the index is rebuilt — the migration's `#error` says how —
and a `LIKE` on the old index would miss every row whose case differs. An index found case-insensitive
is remembered for the session; one that is not is read again by the next read that needs it.

On Cosmos DB a set-based write's patch carries the filter as its condition; where the store cannot
evaluate a function there (the emulator refuses `STRINGEQUALS` in a patch condition), each item is
patched under the `_etag` of a read that still finds it matching — the same compare-and-set, in two
round trips. A filter that tests text without regard to case is **never** sent as a patch's condition:
the emulator answers a case-insensitive `CONTAINS` or `STARTSWITH` there with 412, which reads as "no
longer matches" and would patch nothing; such a filter always takes the `_etag` path.

## `Contains` on lists and arrays

What holds the values decides what `Contains` means. Over **your** list, it tests the member:
`ids.Contains(x.Id)` is an `IN` on every store, whether `ids` is a `List<T>` or an array. Over a **member**
that is a list of scalars, it looks inside the row:

```csharp
// The subscriptions to every event, or to this one.
x => x.EventTypes.Contains("*") || x.EventTypes.Contains(type)
```

| Store | A test of what a list member holds |
|---|---|
| PostgreSQL | `@p = ANY(col)` |
| SQL Server | `EXISTS` over `OPENJSON(col)`, compared under a binary collation (compatibility level 130 or later) |
| MySQL, MariaDB | `JSON_CONTAINS(col, @p)` |

Text compares exactly there, by case, whatever the database's collation, and wildcards are plain
characters. A row whose list is **null** matches neither the test nor its negation: add
`x.EventTypes == null ||` when it should. None of these seeks an index on its own (PostgreSQL's array GIN
index does not serve `= ANY`), so on a large table narrow the read with another clause first. An
overload with a comparer (`Contains(value, StringComparer.OrdinalIgnoreCase)`) is refused.

Under C# 14 an array's `Contains` binds to `MemoryExtensions.Contains` over a `ReadOnlySpan<T>`, which a
LINQ provider (Cosmos DB's) cannot evaluate and an expression compiler cannot always run; the engine
rewrites it to `Enumerable.Contains` before the expression reaches a driver or the client-side
residual, so both spellings run the same everywhere. On Cassandra, an `IN` on a column outside the
primary key — which CQL refuses — runs client-side behind `.AllowClientEvaluation()`.
