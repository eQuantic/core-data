# MySQL / MariaDB — deep dive

One package, two dialects — because the engines genuinely differ and the dialect is where the
truth lives.

## MySQL vs MariaDB

| Concern | MySQL dialect | MariaDB dialect |
|---|---|---|
| Registration | `AddMySqlDatabase(…)` | `AddMariaDbDatabase(…)` |
| Generated keys | read back with `LAST_INSERT_ID()`, in the insert's own batch | **`INSERT … RETURNING`** (native) |
| Filtered unique index | an expression after the key (MySQL 8.0.13 or later) | a virtual, invisible generated column after the key |
| Everything else | identical — both run the shared relational engine over MySqlConnector | identical |

## Capabilities

- Atomic batched commit in a transaction, identity readback. MySQL numbers one column per table
  (`AUTO_INCREMENT`), so a second one, or one beside a generated key, is refused when the model is built;
  MariaDB numbers the member with a sequence object of its own.
- Named locks through `GET_LOCK`, a **session** lock no transaction releases: inside a transaction the
  engine releases it right after the commit or rollback, outside one on dispose. Lock names are
  **server-wide**, and MySQL rounds its wait to whole seconds (MariaDB does not) — see
  [Named locks](../writing/locks.md).
- A date declared `[DateStorage(Precision = p)]` is a `datetime(p)` (`datetime` for 0, `datetime(6)` with
  no precision, as every other date) holding UTC, rounded to `p` and read back as UTC; MySQL's `datetime`
  holds no zone either way. A member declared required is `NOT NULL`.
- Concurrency tokens, composite keys, facets (`varchar(n)`, `decimal(p,s)`), converters,
  navigations/includes, GROUP BY/HAVING, UNION/UNION ALL — the full
  [relational engine surface](../concepts/contracts.md).
- Text compares by the database's collation, which by default ignores case and accents. Declare
  `[Facet(Comparison = …)]`, or `CompareText(…)` for the whole model, to tell `abc` from `ABC` (see
  [Annotations](../modeling/annotations.md)). On MariaDB `CaseSensitive` needs 10.10.1 or later.
- A `byte[]` is a `longblob`, which neither engine indexes whole: with a length it is a `varbinary(n)`. A
  length over what a row holds (16383 characters, 65532 bytes) is `longtext` or `longblob`.
- A list of scalars (`List<string>`, `Guid[]`) is a `JSON` column holding an array, and
  `x.Tags.Contains(v)` is `JSON_CONTAINS` — see [Fluent configuration](../modeling/fluent.md). MariaDB
  compares JSON numbers as doubles, so an integer too long for one is looked for in the column's text as
  well. A required list (or any JSON member) added to a table with rows takes its default as an
  expression, which MySQL accepts from 8.0.13.
- A `float` is a `FLOAT` column, which both servers send as a text of six digits. Every read takes it as a `DOUBLE` instead
  (`col * 1E0`), so `1f / 3` comes back as it was saved. A `SELECT` of your own that lists such a column needs the same. A
  filter that computes with one (`x.Reading * 3f`), or casts a member to one beside another member, needs MySQL 8.0.17 or later,
  the first that casts to a `FLOAT`. Neither server has infinity: a `float` computed past the largest one is held as `1E150`, which is
  past any other, and what is computed from that one again is not C#'s.
- Read shapes on both dialects: shaped includes ranked with `ROW_NUMBER()` (MySQL 8.0, MariaDB
  10.2 or later), relation counts as correlated subqueries, nulls placed by ordering on
  `CASE WHEN col IS NULL` (neither engine has `NULLS FIRST`), `LIMIT`/`OFFSET` pages without a count
  and `SELECT DISTINCT` — see [Querying](../querying/includes.md).
- Filters across relations run as a correlated `EXISTS` / `NOT EXISTS` on both dialects, in reads,
  counts and set-based writes. A set-based write whose relation reads the very table it writes (a
  self-referencing navigation), which both engines refuse in one statement (error 1093), reads the
  matching keys first with `SELECT … FOR UPDATE` inside its transaction and writes by them, the rest
  of the filter still applied — see [Relations and text in filters](../querying/predicates.md). Text ignoring case is
  `LOWER(col) = LOWER(@p)` / `LOWER(col) LIKE LOWER(@p) ESCAPE '!'`; the default collations also
  ignore accents.
- `[SearchIndex]` materializes **no index** on MySQL (no trigram equivalent in the box) — `LIKE`
  still pushes down, unindexed, and [`Explain()`](../modeling/explain.md) says exactly that. The
  declaration stays portable; the plan differs per dialect, visibly.

## Upserts and write outcomes

`ON DUPLICATE KEY UPDATE` fires on **any** unique key and cannot be told which one is the target, so
`UpsertAsync` works in a transaction (the caller's, or one of its own). It first takes the engine's
named lock on the target — `GET_LOCK`, named by the table and the target's values (a text value by its
column's collation, so the values the column compares equal take one lock), hashed to fit MySQL's 64
characters and its case-insensitive lock names, and released when the transaction ends — so upserts of
one target run one after another, however many there are and whether or not they run inside explicit
transactions, while upserts of different targets never wait for each other (save text values that
differ only in trailing spaces, which share a lock). It then reads the target
without a row lock, updates the row it finds under `SELECT … FOR UPDATE`, or inserts it; when another
insert of the target won (error 1062, which rolls back that statement alone) it updates the row that
won. The wait for the lock is the session's `innodb_lock_wait_timeout`, then `TimeoutException`. Outside
an explicit transaction it also runs again when InnoDB picks it as a deadlock victim (1213) against a
writer that is not an upsert. An upsert on a key the store generates takes no lock. `InsertManyAsync(…, skipDuplicates: true)` inserts row by row in one
transaction, discarding only error 1062; `UpdateAndGetAsync` locks the matching rows, updates them and
reads them back in one transaction (neither engine has `RETURNING` for an `UPDATE`). The data source
always reports the rows a statement **found** (`UseAffectedRows=false`, whatever the connection string
says), so `UpdateManyAsync` counts the rows it matched. Error 1062 — and a bulk load's duplicate-key
warning, which `LOAD DATA LOCAL` would otherwise skip silently — is `DuplicateKeyException`, and the
load is undone whole: its own transaction rolled back, or, inside the caller's, a savepoint the engine
set before it. See
[Upserts and write outcomes](../writing/upserts.md).

## Filtered indexes

Neither engine has them, and the same migration still means the same:

- **`Unique().Filtered(x => …)`** compares only the rows the filter takes. Both engines leave a row out of
  a unique index's comparison when one of its members is null, so the index gets one member more, `1` for
  the rows the filter takes and null for the others:

  ```sql
  -- MySQL
  CREATE UNIQUE INDEX `ux_invites_open` ON `invites` (`email`, (CASE WHEN `accepted_at` IS NULL THEN 1 END));
  -- MariaDB
  ALTER TABLE `invites`
    ADD COLUMN `ux_invites_open` tinyint(1) GENERATED ALWAYS AS (CASE WHEN `accepted_at` IS NULL THEN 1 END) VIRTUAL INVISIBLE,
    ADD UNIQUE INDEX `ux_invites_open` (`email`, `ux_invites_open`);
  ```

  The key's own columns come first, so a lookup by them uses the index. MariaDB's column has the index's
  name. It takes no room in the row, no `SELECT *` or insert sees it, and the drift check leaves it out.
  Drop it with the index: `ALTER TABLE … DROP INDEX …, DROP COLUMN …`.
- **`Filtered(x => …)` on an index that is not unique** only says which rows are worth indexing. The index
  covers them all: it answers the same queries and takes more room.

## Migrations

Both engines commit DDL as it runs, so a migration that fails keeps the steps before the failure, and
[runs again from there](../migrations/index.md#after-a-failure-on-mysql-and-mariadb). Two things follow:

- **An index that is already there** is compared by the server itself: the migration creates the declared
  one on an empty temporary table with the same columns, and reads both definitions back. The account
  that migrates needs the `CREATE TEMPORARY TABLES` privilege for it, and only when an index of that name
  exists. Without it the migration fails with `Access denied for user ... to database`. Grant it and start
  the application again: a session that is already open does not see the grant.
- **A table is created with its foreign keys**, in one statement. When it references a table that a later
  step creates, `foreign_key_checks` is off for that statement and goes back to what it was right after.

## Honest refusals you may meet

> `MySQL has no 'Gin' index structure; use a default index, or the store's native tooling via Run(...).`

The fluent surface never pretends: what the engine cannot do, the dialect names, and the `Run(...)`
escape hatch in [migrations](../migrations/index.md) remains for engine-specific DDL.

## Registration recap

```csharp
services.AddMySqlDatabase(connectionString, model => { /* entities */ });    // or AddMariaDbDatabase
services.AddMySqlRepositories();
services.AddMySqlMigrations(assemblies);
```
