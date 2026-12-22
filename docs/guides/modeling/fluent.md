# Fluent builders

Each provider's registration takes a model builder — the last word in the precedence chain and the
home of everything an attribute cannot express (lambdas, projections, explicit paths). One
`Entity<TEntity>(…)` call per mapped type.

## Relational — `RelationalModelBuilder`

```csharp
services.AddPostgreSqlDatabase(connectionString, model => model
    .Entity<SaleOrder>(entity => entity
        .Table("sale_orders")
        .Key(x => x.Code)                                  // or: .Key(x => x.Id, generated: true)
        .Key(x => new { x.OrderId, x.LineNo })             // composite key (see below)
        .Column(x => x.Name, "client_name")
        .Ignore(x => x.Scratch)
        .Facet(x => x.Name, length: 200)                   // varchar(200)
        .Facet(x => x.Total, precision: 18, scale: 2)      // numeric(18,2)
        .CompareText(x => x.Reference, TextComparison.Ordinal) // 'abc' and 'ABC' are two values
        .Required(x => x.Name)                             // NOT NULL, as [Facet(Required = true)]
        .DateStorage(x => x.PlacedAt, withoutZone: true, precision: 3) // timestamp(3) without time zone, UTC
        .Json(x => x.Metadata)                             // a string holding JSON, in the JSON column
        .Converts(x => x.Email, email => email.Value, EmailAddress.Create)
        .ConcurrencyToken(x => x.Version)                  // int, long or Guid
        .Reference(x => x.Buyer, x => x.BuyerCode)         // FK the {Nav}Id convention can't guess
        .Collection(x => x.Items, item => item.OrderCode)  // element-side FK
        .ForeignKey<Customer>(x => x.BuyerCode, OnDelete.Cascade) // a constraint, with its delete rule
        .Check("ck_sale_orders_total", x => x.Total >= 0)  // a check constraint
        .SearchIndex(x => x.Description)                   // GIN trigram on PostgreSQL
        .ClusteringKey(x => x.PlacedAt, descending: true)));
```

**Composite keys.** `Key(x => new { x.OrderId, x.LineNo })` declares a two-column primary key
(member order = column order). Point lookups take the same shape as a tuple —
`GetAsync((orderId, lineNo))` — and updates/deletes address every key column. Two honest limits: a
composite key cannot be database-generated, and keyset paging / reference `Include` into a
composite-keyed target refuse with guidance (a single FK column cannot address a two-column key).

**Converters.** `Converts(selector, toStored, fromStored)` maps a domain type (a Value Object, an
enum-as-string) to a stored scalar. The conversion applies **everywhere**: DDL column type, insert
and update binding, filter constants, set-based updates and materialization — declared once.

**Required members and dates.** `Required(selector)` makes the column `NOT NULL`, as
`[Facet(Required = true)]` does, and `DateStorage(selector, withoutZone, precision)` stores a date as
`[DateStorage]` does: UTC whatever the session's time zone, rounded to `precision` fractional digits
(0 to 6, `-1` for the store's own), and read back as UTC. A date storage rides the same conversion path
as `Converts`, so a member cannot declare both; see [Annotations](annotations.md) for what each engine
stores.

**How text compares.** `CompareText(selector, comparison)` declares what
`[Facet(Comparison = …)]` does, and `CompareText(comparison)` on the model itself declares it for every
text member that says nothing of its own:

```csharp
services.AddSqlServerDatabase(connectionString, model => model
    .CompareText(TextComparison.Ordinal)
    .Entity<Customer>(customer => customer.CompareText(x => x.DisplayName, TextComparison.CaseSensitive)));
```

A model written against PostgreSQL means the same on the others with `CompareText(TextComparison.Ordinal)`.

The columns the migrations create from then on compare that way on every engine, whatever collation the
database has. A column already there keeps the collation it was created with: the drift check reports it
as a type that differs, and `ResizeField(x => x.Subject)` brings it to the model. SQL Server refuses that
step while an index or a constraint uses the column, so drop those first and create them again after it.

**JSON text.** `Json(selector)` stores a `string` member that already holds serialized JSON in the
engine's JSON column: `jsonb` on PostgreSQL, `JSON` on MySQL and MariaDB, `nvarchar(max)` held to
JSON by an `ISJSON` check on SQL Server, the same column a `JsonNode` member gets. It is written as
JSON from an entity write, a set-based update and a filter value, and the store refuses a value that
is not JSON. It reads back as the store's own rendering: PostgreSQL and MySQL normalize whitespace
and key order, so compare it as JSON, not as a string. A null test (`x.Metadata == null`) means the
same on every engine; any other comparison compares as the store compares JSON. Only a `string`
member can declare it, and not one with its own converter.

**Lists of scalars.** A member that is a list, an array or a set of scalars (`List<string>`, `Guid[]`,
`int?[]`, `HashSet<string>`) needs no declaration. PostgreSQL stores it as an array column. SQL Server, MySQL and MariaDB
have none, so there it is a JSON array in the same column `Json(...)` gets, written by entity writes,
upserts, bulk inserts and a set-based update that assigns the whole list:

```csharp
public List<string>? Tags { get; set; }        // text[]      | ["vip","early"]
public Guid[] Owners { get; set; } = [];       // uuid[]      | ["0197c0de-…"]
public decimal[] Rates { get; set; } = [];     // numeric[]   | ["1.5","0.25"]
```

- The elements keep their order, a null list stays null and an empty one empty.
- In JSON, text, whole numbers, `float`, `double` and booleans are what they look like. A `decimal` is
  text, because MySQL holds a JSON number with a fraction as a double; so are a `Guid`, a `TimeSpan`, a
  date (UTC, ISO 8601), and bytes (base64). An `[EnumType]` enum is its label and any other its number.
- Dates in a list are instants: a `DateTime` without a kind is taken as UTC, and reads back as UTC.
- `x.Tags.Contains("vip")` runs in the store (see
  [Contains on lists and arrays](../querying/predicates.md)). Comparing the whole list with another one
  does not, on a JSON column.
- `Tags = x.Tags.Append("vip")` in a set-based update is PostgreSQL's alone; the others throw
  `NotSupportedException` and write nothing. Assign the whole list, or load the row and modify it.
- `Converts(...)` on the member wins: the column then holds what the converter writes, which no filter
  looks inside.

**Foreign keys.** `ForeignKey<TPrincipal>(selector, onDelete, name)` declares a constraint from the
member to the principal's key: the store refuses a row that points at a row that is not there, and
deleting the referenced row does what `onDelete` says (`NoAction`, `Restrict`, `Cascade`, `SetNull`).
It is named `fk_{table}_{principal table}_{column}` unless you name it, the name Entity Framework's
snake_case naming gives. Unlike `Reference` and `Collection`, which tell `Include` how to load a
relation, it is about the schema, and the two are declared independently.

- The migration that creates a table creates its foreign keys once all of the migration's tables
  exist, so the order of its `EnsureCollection` steps does not matter; a table that already existed is
  left as it is.
- A commit writes in an order the foreign keys accept: a referenced row is inserted before the rows
  that reference it, and those are deleted before it, whatever order you staged them in. Unique values
  have their own rule: see [the write model](../concepts/write-model.md).
- The model refuses, when it is built, a principal it does not map, a principal with a composite key,
  a member whose stored type is not the key's, and `SetNull` on a required member.
- On SQL Server, `Restrict` is `NO ACTION`, which refuses the delete the same way, and the server
  refuses two cascade paths that reach one table.

**Check constraints.** `Check(name, predicate)` adds a named constraint to the table `EnsureCollection`
creates: the predicate renders as SQL the way a filtered index's does, its values inlined, and the
store refuses a write that breaks it. A predicate that cannot be rendered is refused when the model is
built.

## MongoDB — `MongoModelBuilder`

```csharp
services.AddMongoRepositories(connectionString, "shop", model => model
    .Entity<Product>(entity => entity
        .Collection("products")
        .Key(x => x.Code)                                  // the _id member
        .Field(x => x.Label, "l")                          // BSON element name
        .Ignore(x => x.Scratch)
        .Converts(x => x.Grade, g => g.ToString(), s => Enum.Parse<Grade>(s))
        .ConcurrencyToken(x => x.Version)
        .DateStorage(x => x.SeenAt, withoutZone: true, precision: 3)  // a BSON date in UTC, rounded
        .ClusteringKey(x => x.Category).ClusteringKey(x => x.Score, descending: true)
        .TimeToLive(x => x.CreatedAt, TimeSpan.FromHours(1))));
```

Renames and converters flow into the driver's class maps, so **filters and sorts render against
the stored representation** — the driver serializes filter constants through the member's
serializer. The model applies once per process (the driver's class maps are global and freeze on
first use); configure it at startup.

## Cosmos DB — `CosmosModelBuilder`

```csharp
services.AddCosmosDatabase(connectionString, "shop", model => model
    .Converts<OrderStatus, string>(                        // TYPE-level, by design (see below)
        status => status.ToString().ToLowerInvariant(),
        stored => Enum.Parse<OrderStatus>(stored, ignoreCase: true))
    .Entity<Order>(entity => entity
        .Container("orders")
        .Id(x => x.Code)
        .PartitionKey(x => x.Tenant).PartitionKey(x => x.Region)   // hierarchical (≤ 3 levels)
        .ClusteringKey(x => x.Kind).ClusteringKey(x => x.At, descending: true)
        .TimeToLive(TimeSpan.FromDays(30))
        .ConcurrencyToken(x => x.ETag)));                  // string member carrying _etag
```

**Why is Cosmos `Converts` type-level?** The SDK's LINQ translation serializes a filter's
*constants* by their type. A per-member converter could shape the document but not the constant in
`x => x.Status == OrderStatus.Open` — the comparison would silently miss. A type-level converter
keeps documents and filters converting identically; the asymmetry with the relational/Mongo
per-member `Converts` is deliberate and documented rather than papered over.

## Cassandra — `CassandraModelBuilder`

```csharp
services.AddCassandraRepositories(model => model
    .Entity<Reading>(entity => entity
        .Table("readings")
        .PartitionKey(x => x.TenantId).PartitionKey(x => x.SensorId)  // composite partition
        .ClusteringKey(x => x.At, descending: true)
        .Key(x => x.SensorId)                              // point-lookup column (defaults to first partition key)
        .Column(x => x.Value, "reading_value")
        .Counter(x => x.Hits)                              // counter table column
        .SearchIndex(x => x.Quality, CassandraSearchMode.Contains)
        .ConcurrencyToken(x => x.Version)                  // writes become LWTs
        .TimeToLive(TimeSpan.FromDays(7))));               // table default_time_to_live
```

Counter tables enforce Cassandra's own rule at model build: every non-key column must be a counter,
and counters only move through increments (`UpdateMany(filter, x => new Reading { Hits = x.Hits + 1 })`).

## Building without DI

`CosmosModelBuilder.Build()` and `MongoModelBuilder.Build()` are public for manual hosting — the
built model feeds `CosmosClientFactory.Create(connectionString, model)` and gives you
[`Explain()`](explain.md) anywhere.
