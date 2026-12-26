# SQL Server — deep dive

The shared relational engine over `Microsoft.Data.SqlClient`, with SQL Server's genuine strengths
(filtered indexes, `OUTPUT INSERTED`) and its dialect quirks handled where they belong.

## Capabilities

| Area | Support |
|---|---|
| Atomic commit | batched flush in a transaction; identity keys via `OUTPUT INSERTED` |
| Filtered indexes | fully supported, typed predicates (`o.Filtered(x => x.Quantity > 0)`) |
| Concurrency | versioned token — see [Concurrency](../writing/concurrency.md) |
| Named locks | `sp_getapplock` (exclusive), owned by the transaction inside one and by a pinned session outside one, waiting on the server; result codes checked — see [Named locks](../writing/locks.md) |
| Composite keys / facets / converters / includes | full relational engine surface |
| Filters across relations | a correlated `EXISTS` / `NOT EXISTS` in reads, counts and set-based writes (`UPDATE … OUTPUT INSERTED` included) — see [Relations and text in filters](../querying/predicates.md) |
| Text ignoring case | `LOWER(col) = LOWER(@p)` and `LOWER(col) LIKE LOWER(@p) ESCAPE '!'`, with `%`, `_` **and `[`** escaped (SQL Server's `LIKE` reads `[` as a character class) |
| `(float)x.Weight` of a `double` | compared with a value, a range of the column; computed with, a `real` held in a `float(53)`, where `1E150` stands for the infinity the server has not. Computing with a `real` column stays in `real`, and fails past its largest value. A `double` compared with an infinity is compared with the largest one |
| Lists of scalars | a JSON array in `nvarchar(max)`, held to JSON by an `ISJSON` check; `x.Tags.Contains(v)` reads it with `OPENJSON`, which needs database compatibility level 130 (SQL Server 2016) or later — see [Fluent configuration](../modeling/fluent.md) |
| GROUP BY / HAVING / UNION | fully native |
| Paging | `OFFSET … FETCH`; keyset continuation over the key |
| Upserts | `MERGE … WITH (HOLDLOCK) … OUTPUT INSERTED` (race-free; a filtered unique index is the conflict filter); `InsertManyAsync(…, skipDuplicates: true)` is a `TRY…CATCH` per row; `UpdateAndGetAsync` is `UPDATE … OUTPUT INSERTED`; errors 2627/2601 are `DuplicateKeyException` — see [Upserts and write outcomes](../writing/upserts.md) |
| Read shapes | shaped includes ranked with `ROW_NUMBER()`, relation counts as correlated subqueries, nulls placed by ordering on `CASE WHEN col IS NULL` (SQL Server has no `NULLS FIRST`), `SELECT DISTINCT` — see [Querying](../querying/includes.md) |

## Dialect specifics

- **Strings default to `nvarchar(450)`** — deliberately within the index key-size limit, so
  conventional string columns are always indexable. Size explicitly with `[Facet(Length = …)]` /
  `Facet(x => …, length: …)`, which produces `nvarchar(n)`, or `nvarchar(max)` over 4000 characters, the
  most the server sizes. A `byte[]` is `varbinary(max)`, which no index takes: with a length it is
  `varbinary(n)`, up to 8000 bytes.
- **Text compares by the database's collation**, which by default ignores case. Declare
  `[Facet(Comparison = …)]`, or `CompareText(…)` for the whole model, to tell `abc` from `ABC` whatever
  the database was created with (see [Annotations](../modeling/annotations.md)).
- **A unique index leaves out the rows with no value.** SQL Server takes two nulls for the same value and
  would refuse the second row, where the other engines take any number of them. A migration's unique
  index over a member that may be missing is therefore created with `WHERE [column] IS NOT NULL`, added to
  the predicate the index declares. An index a previous version created keeps its shape: drop it and
  create it again to change it.
- Decimals with `[Facet(Precision, Scale)]` produce `numeric(p,s)`.
- A date declared `[DateStorage(Precision = p)]` is a `datetime2(p)` (`datetime2`, seven digits, with no
  precision) holding UTC, rounded to `p` and read back as UTC. Every date binds as `datetime2`, not as the
  `datetime` SqlClient picks by default, which keeps a three-hundredth of a second. A member declared
  required is `NOT NULL`.
- Entra ID sign-in (`Authentication=Active Directory ...`) comes with the provider: SqlClient 7 keeps it in
  `Microsoft.Data.SqlClient.Extensions.Azure`, which the provider references.
- `[SearchIndex]` materializes no index on this dialect (SQL Server's full-text search is a
  different subsystem with different semantics — `CONTAINS` word-matching, not `LIKE` substring
  matching; mapping one onto the other would change meaning). `LIKE` pushes down as always, and
  `Explain()` reports the declaration as unindexed here.

## Registration recap

```csharp
services.AddSqlServerDatabase(connectionString, model => { /* entities */ });
services.AddSqlServerRepositories();
services.AddSqlServerMigrations(assemblies);
services.AddRelationalResilience();     // optional transient-fault retry
```
