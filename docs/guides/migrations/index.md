# Migrations

Typed, fluent, model-driven schema — on **all six stores**, with one authoring surface. No SQL
strings for the common cases, member selectors instead of field-name strings, and a `Run(...)`
escape hatch with direct provider access when the fluent surface is not enough.

## Anatomy

```csharp
using eQuantic.Core.Data.Migration;

[Migration("Products setup", 2026, 7, 22, 12, 0, 0)]   // name + timestamp = identity and order
public sealed class ProductsSetup : Migration
{
    public override void Up(IMigrationBuilder migration) => migration
        .For<Product>(product => product
            .EnsureCollection()                          // table/collection/container from the model
            .Index(x => x.Category)
            .Index(x => x.Name, o => o.Unique().Named("ux_products_name"))
            .Index(x => x.Price, o => o.Filtered(x => x.Quantity > 0))     // partial index, typed predicate
            .Index(x => x.Attributes, o => o.Gin())                        // PostgreSQL jsonb GIN
            .Index(x => x.Description, o => o.Text())                      // MongoDB text index
            .Index(x => x.SeenAt, o => o.Ttl(TimeSpan.FromDays(7)))        // MongoDB TTL index
            .CompositeIndex(keys => keys.Descending(x => x.Price).Ascending(x => x.Name)))
        .For<LegacyNote>(note => note
            .AddField(x => x.Stars)                      // evolve a live schema
            .RenameField(x => x.Text, "body")
            .ConvertField(x => x.Stars, MigrationFieldType.String, MigrationFieldType.Int32)
            .DropField("legacy_score")
            .Update(x => x.Stars < 0, update => update.Set(x => x.Stars, 0)))   // typed data migration
        .Run(async (context, ct) =>
        {
            // direct provider access when needed:
            // context.AsRelational().CreateCommand(sql) / context.AsMongo()... / context.AsCassandra().Session ...
        });
}
```

## Running

```csharp
services.AddPostgreSqlMigrations(typeof(ProductsSetup).Assembly);   // discover by scanning
// …or name them explicitly (no reflection — required for trimming/NativeAOT, and a faster startup):
services.AddPostgreSqlMigrations(source => source.Add<ProductsSetup>().Add<ProductsBackfill>());

var applied = await provider.GetRequiredService<IMigrationRunner>().RunAsync();
```

Both forms exist on every provider and behave identically: the `[Migration]` timestamp orders the
run, so registration order never matters. Two different migrations claiming the same id is a
mistake and throws — see [Trimming and NativeAOT](../operations/aot.md) for why the explicit form
is the AOT-safe one.

The runner discovers migrations in the given assemblies, orders them by timestamp, applies each
**once** and records it in the history (a `_migrations` table/collection/container per store).
Re-running is a no-op. On MongoDB the history is read from the primary, even when the application
[reads from secondaries](../providers/mongodb.md#reading-from-secondaries).

### Several instances starting together

On the relational engines the runner holds a named lock (the engine's own: an advisory lock on
PostgreSQL, `sp_getapplock` on SQL Server, `GET_LOCK` on MySQL and MariaDB) from before it reads the
history until its last migration is recorded. Instances that start together queue on it: the first
applies what is pending, and the others then find nothing left to apply. The lock belongs to the
runner's connection, so an instance that dies mid-run releases it with its session. On MongoDB,
Cosmos DB and Cassandra the runner holds the store's named lock, a lease, the same way: an instance
that dies mid-run keeps it until the lease runs out. There the lock comes from the unit of work, so it
needs the repositories registered (`Add…Repositories()`); without them the history write is the only
guard.

### A run that loses the lock

A lease that is not renewed in time is lost, and the instance that waited for it starts its own run. It
happens when the store answers nothing for about as long as the lease lasts (30 seconds by default). The
run that lost it **stops**: the step under way sees its `CancellationToken` cancelled, no other step
starts, and the migration is not recorded, even when its last step finished. `RunAsync` throws an
`InvalidOperationException` that names the migration. Those recorded before it stay recorded.

The next run applies that migration from its first step, as it does after any failure on these stores, so
write a `Run` step so that it can run again, and pass its token on. When the store can go silent for longer than
that during a migration, give the lease more time with
[`NamedLockOptions.LeaseDuration`](../writing/locks.md#tuning). The relational engines hold their lock with
the runner's session, and never report it lost.

### A migration commits as a whole

PostgreSQL and SQL Server run DDL in a transaction, so there each migration runs in one: its steps
and its record in the history commit together, and a migration that fails leaves none of its steps
behind, to run again whole on the next start. MySQL and MariaDB commit DDL as it runs: a migration
that fails there keeps the steps before the failure, and is not recorded.

On MongoDB and Cosmos DB too, each step takes effect as it runs, and a migration that stops in between
[runs again](#a-migration-that-was-not-recorded). On a MongoDB replica set each step and the record
[wait for a majority](../providers/mongodb.md#migrations-on-a-replica-set), so a failover never leaves the
record without the steps.

A `Run` step's SQL takes part in the transaction through the context:

```csharp
.Run(async (context, ct) =>
{
    await using var command = context.AsRelational().CreateCommand(
        "UPDATE products SET slug = lower(name) WHERE slug IS NULL");
    await command.ExecuteNonQueryAsync(ct);
});
```

`CreateCommand` sets the migration's transaction on the command, which SQL Server requires: a
command made with `Connection.CreateCommand()` and no `Transaction` is refused there. A statement
that cannot run inside a transaction (PostgreSQL's `CREATE INDEX CONCURRENTLY`) does not belong in a
migration on these engines.

### A step that takes long

The work of a migration grows with the table: an index over some millions of rows can take minutes. So on
the relational engines a migration's commands do not take the command timeout the connection string gives
a query, 30 seconds unless it says otherwise. Each one waits **10 minutes**, or as long as the connection
string says when that is longer. Register the options to state another limit, which then stands whether
it is shorter or longer:

```csharp
services.AddSingleton(new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromHours(1) });   // Timeout.InfiniteTimeSpan for no limit
```

- **What it covers.** The steps, the catalogue they read, the history, each attempt at the runner's lock,
  and the checks a PostgreSQL transaction defers to its commit. The wait for another instance to finish
  its run has no limit, since it lasts as long as that run's migrations do.
- **In a `Run` step**, make the command with `context.AsRelational().CreateCommand(sql)`. One made with
  `Connection.CreateCommand()` waits only as long as the connection string says.
- **When it runs out**, the run fails and the migration is not recorded. On PostgreSQL and SQL Server
  nothing of it stays, and on MySQL and MariaDB [it goes on from what is there](#after-a-failure-on-mysql-and-mariadb).

A step may also be slow because it waits for a table another session is using, and meanwhile every query
that arrives after it waits behind it. To bound that wait apart from the work, make it the migration's
first step:

```csharp
.Run(async (context, ct) =>
{
    // PostgreSQL. On SQL Server: SET LOCK_TIMEOUT 5000. On MySQL and MariaDB: SET SESSION lock_wait_timeout = 5
    await using var command = context.AsRelational().CreateCommand("SET LOCAL lock_timeout = '5s'");
    await command.ExecuteNonQueryAsync(ct);
})
```

On Cassandra each statement of a migration waits 2 minutes for its answer, not the 12 seconds the driver
gives a query, and `CassandraMigrationOptions.StatementTimeout` changes that. A migration that fails there
keeps the steps before the failure, the step that timed out may still take effect, and running it again
finds what is already done: see [Migrations on Cassandra](../providers/cassandra.md#migrations).

### After a failure on MySQL and MariaDB

These two keep the steps before the failure, and the step the client gave up on may still take effect: a
server at work does not notice that nobody waits for it. Run the migration again. Its steps find what is
already done:

- The evolution steps read the catalogue first, as [below](#steps-on-a-database-created-from-a-newer-model).
- `Index` and `CompositeIndex` pass when the table has that very index: its name, its columns with their
  order and directions, its uniqueness and its filter. The server refuses any other of that name, also
  one made by hand that differs by a comment alone. Comparing them
  [takes a privilege](../providers/mysql.md#migrations), `CREATE TEMPORARY TABLES`.
- `EnsureCollection` creates a table and its foreign keys in one statement, so no table is left without
  them. A migration that ends with a table it ensured referencing one that does not exist fails, naming
  both, until something creates it.
- `ConvertField`, `ResizeField` and `Update` say the same thing again.
- A `Run` step runs whole again. Write it so that it can, or give it a migration of its own.

Do not put in one migration a step that would act on what a later one leaves:

- A `DropField` of `note` and then a `RenameField` to `note` **lose the renamed values** on a second run,
  which drops the column the first one renamed. `DropCollection("b")` and then `RenameCollection("a", "b")`
  lose the table the same way.
- A migration that renames something and then gives the old name to something new cannot tell the two apart
  when it runs again, and fails.

Split into two migrations, the first step is recorded before the second runs.

## Adopting a schema that exists: baselines

A database another tool created (Entity Framework migrations, a DBA's scripts) already has its
tables. To take it over, write a first migration that describes the schema as it stands, and mark
it a baseline:

```csharp
[Migration("Initial schema", 2026, 12, 16, 0, 0, 0, Baseline = true)]
public sealed class InitialSchema : Migration
{
    public override void Up(IMigrationBuilder migration) => migration
        .For<Customer>(customer => customer.EnsureCollection().Index(x => x.Email, unique: true))
        .For<Order>(order => order.EnsureCollection().Index(x => x.CustomerId));
}
```

On the relational engines, before a pending baseline runs, the runner reads the catalogue:

- every table it ensures exists: it is **recorded without running**, and no DDL reaches the
  database (an index it declares and the database lacks is not created either);
- none of them exists: it runs as any migration, so a new database gets the whole schema;
- only some exist: the run stops with the names of both, and records nothing.

The migrations after the baseline then apply as usual, on the adopted database as on a new one. A
baseline holds only `EnsureCollection` and `Index`/`CompositeIndex` steps: one with any other step
(an update, a rename, a `Run`) is refused before it runs, on every engine. On MongoDB, Cosmos DB and
Cassandra, whose ensures create only what is missing, a baseline runs as any migration does.

Adopting checks that the tables exist, not that their columns match the model: run the
[drift check](tooling.md) against the adopted database to see that they do.

## `EnsureCollection()` — the model is the schema

The single most used operation derives schema from the model, so schema and mapping cannot drift:

| Store | `EnsureCollection()` creates |
|---|---|
| Relational | `CREATE TABLE IF NOT EXISTS` with typed columns (facets applied: `varchar(n)`, `numeric(p,s)`), single or **composite** `PRIMARY KEY`, identity DDL — plus the model's search indexes (PostgreSQL GIN trigram) and clustering index |
| MongoDB | the collection, the model's TTL index and clustering compound index |
| Cosmos DB | the container with partition key path(s) — **hierarchical multi-hash included** — default TTL and the model's composite indexes |
| Cassandra | `CREATE TABLE` with partition/clustering keys, `CLUSTERING ORDER BY`, `default_time_to_live`, plus the model's SASI search indexes |

A composite index takes the options a single-key index takes, its keys carrying their own directions:

```csharp
.CompositeIndex(
    keys => keys.Ascending(x => x.State).Ascending(x => x.NextAttemptAt).Ascending(x => x.CreatedAt),
    options => options.Named("ix_outbox_messages_deliverable").Filtered(x => x.State == 0))
```

A store that cannot build it refuses it as it refuses a single key. MySQL and MariaDB have no filtered
index of their own, and [hold what one means](../providers/mysql.md#filtered-indexes).

### Steps on a database created from a newer model

`EnsureCollection()` creates a table from the model as it is when the migration runs, so a database
created today already has what later migrations add, and one whose migration stopped before it was
recorded has what that migration made. On the relational engines, MongoDB and Cosmos DB each evolution
step passes over what is already as it would leave it:

| Step | Passed over on the relational engines when | On MongoDB when | On Cosmos DB when |
|---|---|---|---|
| `AddField` | the column exists | the document has the field | the item has the field |
| `DropField` | the column does not exist | the document does not have the field | [refused](#store-honesty-in-migrations) |
| `RenameField` | the old name is gone and the new one exists | the document does not have the old name | the item does not have the old name |
| `RenameCollection` | the old table is gone and the new one exists | the old collection is gone and the new one exists | [refused](#store-honesty-in-migrations) |
| `DropCollection` | the table does not exist | the collection does not exist | the container does not exist, and its database does |
| `Index`, `CompositeIndex` | on MySQL and MariaDB, the table has the same index, under the same name | the collection has the same index, under the same name | the container has the same index |

On MongoDB and Cosmos DB a field's step goes document by document. One that holds both names of a
`RenameField` keeps the old name's value, under the new name.

Any other step whose starting point is neither (both names exist, say) still fails. The same migrations
therefore take a new database and an old one to the same schema, on every engine.

Cassandra holds its `AddField`, `DropField`, `RenameField` and `DropCollection` to what the table says of the
relational engines, with one more condition: a column `AddField` finds has to have the type the model
declares, or the step fails.

On a relational store, `AddField` adds the column the way `EnsureCollection()` would have created it:
the type the model declares for that member, facets included (`varchar(n)`, `numeric(p,s)`), so the
drift check expects what the operation left behind. `ResizeField` restates an existing column to the
same type, its comparison included, and a required column stays `NOT NULL`.

An `Update` binds its values the way the unit of work binds them: an enum stored as its labels goes as
its label, and on PostgreSQL a JSON member or a string-keyed dictionary goes into its `jsonb` column as a
document.

### A migration that was not recorded

On MongoDB and Cosmos DB, a migration that stopped before it was recorded (the process died, the answer
was lost) runs again from its first step. A step whose change is already there passes: the steps of the
table above as it says, and `EnsureCollection`, `ConvertField` and `Update` because the second time
changes nothing. Two things are left to you:

- A `Run` step runs whole again. Write it so that it can.
- Do not put in one migration a step that would act on what a later one leaves.
  `DropCollection("b")` and then `RenameCollection("a", "b")` lose the data on a second run, which drops
  the collection the first one renamed. Fields are no different: a `DropField` of `note` and then a
  `RenameField` to `note` lose the renamed values, and a `RenameField` from `a` to `b` and then one from
  `c` to `a` leave in `b` what `c` held. An `Update` from state 2 to 3 and then one from 1 to 2 take a
  document from 1 to 3. Split into two migrations, the first step is recorded before the second runs.

### Unique indexes and missing values

`Index(x => x.Email, unique: true)` over a member that may be missing accepts any number of rows without
it, on every relational engine, and refuses the second row with the same value. SQL Server, which holds
nulls equal, gets there with a filter the migration adds (`WHERE [email] IS NOT NULL`, and one for each
such member of a composite index); the others need nothing.

## Store honesty in migrations

Operations that a store cannot express refuse with guidance rather than approximating:

- Cassandra cannot change a column's type → `ConvertField` points you to add-and-backfill via `Run`.
- Cosmos has no set-based unset → `DropField` explains the per-document rewrite path.
- A Cosmos DB container keeps the name it was created with → `RenameCollection` points you to create,
  copy and delete.
- Cosmos DB and Cassandra have no filtered indexes → `Filtered(...)` says so.
- Cassandra secondary indexes are single-column → `CompositeIndex` points to the primary key or `Run`.

The same message discipline as queries: what, why, and the way out.

## Design decisions, stated

- **Forward-only.** There is no `Down()`. Rollbacks in production are new forward migrations —
  the model most operations teams actually run. This is a deliberate simplification, not an
  omission.
- **Timestamps, not sequence numbers**, so parallel branches merge without renumbering.
- **The escape hatch is first-class.** `Run(...)` receives the provider's execution context and a
  cancellation token — anything the store can do, a migration can do, without leaving the
  ordered/recorded pipeline.

## Writing them for you

Everything above is the authoring surface, and it stays the surface: the `eqdata` tool compares your
model against a snapshot committed beside it and writes one of these classes, which you then read and
edit. What it cannot write faithfully — an enum switched between its numbers and its labels, a member
that becomes store-generated — it hands back as a decision the build refuses until you write the step. It also checks a live database for having stopped matching the model — the one question the
migration history cannot answer. See [Generating and drift checking](tooling.md).
