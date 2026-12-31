# Customizations

`WithBeforeCustomization` and `WithAfterCustomization` hand the read to you as an `IQueryable<TEntity>`
and take back whatever you build on it. They are for the reads `QueryOptions` has no word for, and every
store honours them.

```csharp
// Each customer's newest order:
var newest = await orders.GetAllAsync(new QueryOptions<Order>()
    .Where(o => o.Status == OrderStatus.Open)
    .WithAfterCustomization(query => query.Where(order =>
        !query.Any(newer => newer.CustomerId == order.CustomerId && newer.PlacedAt > order.PlacedAt))));
```

## The order things apply in

1. the global query filters
2. the before-customization
3. the `Specification`, the `Filter` and the call's own filter (an id, `GetFilteredAsync`'s predicate)
4. the sortings
5. the after-customization
6. `Skip`/`Take`, the page, the count or the aggregate the call asks for

So a customization receives exactly what the stages before it built, and what the call asks for applies to
what the customization returns: a page is cut from it, and `CountAsync` counts it.

## What runs where

### PostgreSQL, SQL Server, MySQL, MariaDB

The whole read is one statement. The customization is translated into a derived table that stands where the
table would, so everything else the engine does (paging, counting, grouping, related members) works over it.

| You write | The database runs |
|---|---|
| `Where`, `OrderBy`, `ThenBy`, `Skip`, `Take`, in any order | the clause, or a derived table where one step cannot share a `SELECT` with the one before |
| `query.Any(…)`, `query.All(…)` inside a `Where` | `EXISTS`, `NOT EXISTS`, correlated |
| `query.Count(…)`, `Max`, `Min`, `Sum`, `Average`, `First().Member`, compared to a value | a correlated scalar subquery |
| `query.Select(x => x.Member).Contains(value)` | a correlated `EXISTS` |
| the same set after `Distinct`, `Union`, `Intersect`, `Except`, `Skip`, `Take` | the operator over the member's values, not over the rows |
| `Distinct`, `Concat`, `Union`, `Intersect`, `Except` | `UNION ALL` and tests on the key |
| `DistinctBy`, `TakeWhile`, `SkipWhile`, `SkipLast` | `ROW_NUMBER()` and running counts |
| `TakeLast`, `Reverse` | the order inverted |
| `OrderBy(order => order.Price * order.Quantity)`, any computed key | as in [sorts](paging.md#a-computed-key) |
| a member of a reference (`order.Customer.Name`), a relation's `Any` | as in [filters](predicates.md) and [sorts](paging.md) |

A tested set is the one the customization received, filters and all: in the example above, an older open
order is its customer's newest when the newer one is closed.

Correlated subqueries want an index on what correlates them: for the example, `(CustomerId, PlacedAt)`.

Rows that tie on an order are taken by their key, so a `Take` keeps the same ones on every run.

What is left is code the database cannot run: a method of your own, a delegate you captured, an indexed
`Where((order, index) => …)`. It needs `.AllowClientEvaluation()`, runs over the rows the database selected,
and a set it tests is read whole. So does a customization that runs the query while building it
(`query.Take(query.Count() / 2)`). Without the opt-in the read throws and names the step.

Two things are refused outright: `ForUpdate`, which locks the rows of a table and not of a query, and
keyset paging over a customization that orders the read.

Two members compare in the store when it holds both in one form. Members of one type with a `Converts(...)`
each are taken to be: write both converters alike, or the filter compares what each one wrote. A member stored
as an enum's text compares for equality only, since its text does not order as the enum does.

MariaDB cannot read an enclosing row inside a derived table, so a set narrowed to the row, then paged, then
tested (`query.Where(o => o.CustomerId == order.CustomerId).OrderByDescending(…).Take(2).Any(…)`) needs the
opt-in there.

### Cassandra

CQL has no subquery, offset or set operator. A customization's filters join the read's filter, under the
same `.AllowFiltering()` rule; an order along the clustering key joins its order, and `Take` is the
statement's `LIMIT`. Any other step, and an aggregate over a `Take`, runs client-side behind
`.AllowClientEvaluation()`.

### The steps that run in memory

On the relational stores and on Cassandra, a step behind the opt-in keeps to the store's rules, so where it
runs does not change what it answers:

- A null is placed where the store places it: last in an ascending order on PostgreSQL, first on the others.
- A test on the text of a member that is null fails, and does not throw.
- A row is its key: `Distinct`, `Union`, `Except` and `Contains` match rows of two reads.
- Text is ordered by code point, whatever the machine's culture. A relational database orders it by the
  column's collation, so sort text before the step that has to run in memory if that order matters.
- A relation cannot be read there, because the rows carry none: `query.Take(10).Where(o => MyRule(o)).Where(o => o.Lines.Any())`
  throws before anything is read, with the opt-in too. Test the relation first.

### MongoDB, Cosmos DB, Entity Framework

The query goes to the driver's own LINQ provider, which translates it or says what it cannot.

## Seeing it

`Explain()` lists each step of a customization and where it runs, with the statement:

```csharp
var plan = ((IExplainableRepository<Order>)orders).Explain(options);
// plan.Notes: "The after-customization's Where(order => (order.Total > 100)) runs in the store."
```
