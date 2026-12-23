using System.Collections.Concurrent;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace eQuantic.Core.Data.Customizations.Contract;

/// <summary>An order with what the issue's read needs: a customer, a time, a total.</summary>
public sealed class CustomerOrder : IEntity<Guid>
{
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public DateTime PlacedAt { get; set; }

    public decimal Total { get; set; }

    public string Status { get; set; } = "open";

    public bool Paid { get; set; }

    public bool Deleted { get; set; }

    public DateTime? ShippedAt { get; set; }

    public CustomerCard? Customer { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Whose an order is: another table, for what a customization reads across a reference.</summary>
public sealed class CustomerCard : IEntity<Guid>
{
    public Guid Id { get; set; }

    [Modeling.Facet(Length = 40)]
    public string Name { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>An order line priced per unit — the shape of an aggregate over a computation.</summary>
public sealed class PricedLine : IEntity<Guid>
{
    public Guid Id { get; set; }

    public decimal Price { get; set; }

    public int Quantity { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A per-customer tally, for grouped reads.</summary>
public sealed class CustomerTally
{
    public Guid CustomerId { get; set; }

    public int Orders { get; set; }
}

/// <summary>A database of the provider under test, with the contract's entities migrated.</summary>
public sealed class ContractDatabase(IServiceScope scope) : IDisposable
{
    public T Resolve<T>() where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

    public IAsyncRepository<CustomerOrder, Guid> Orders => Resolve<IAsyncRepository<CustomerOrder, Guid>>();

    public IAsyncRepository<PricedLine, Guid> Lines => Resolve<IAsyncRepository<PricedLine, Guid>>();

    public Task<int> CommitAsync() => Resolve<IUnitOfWork>().CommitAsync();

    public void Dispose() => scope.Dispose();
}

/// <summary>
///     The contract of eQuantic/core-data#9 on a relational provider: a customization takes effect, in one fixed
///     order, as one statement for every shape SQL can express — and client-side only for code the store cannot
///     run, behind <c>AllowClientEvaluation()</c>, never against a partial set. Every result is checked against LINQ
///     to Objects over the same rows, because that is what the customization means.
/// </summary>
public abstract class CustomizationContract
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Guid[] Customers = Enumerable.Range(1, 5)
        .Select(index => new Guid($"00000000-0000-0000-0000-{index:D12}")).ToArray();

    private static readonly decimal[] Totals =
        [50, 1200, 150, 300, 75, 220, 90, 410, 130, 60, 980, 175, 45, 260, 1500, 310, 85, 140, 205, 99];

    /// <summary>Opens a database of the engine under test with the given services; the contract's tables are created in it.</summary>
    protected abstract Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register);

    private async Task<ContractDatabase> OpenAsync(Action<IServiceCollection>? configure = null)
    {
        var newScope = await NewDatabaseAsync(services =>
        {
            services.AddRelationalModel(model => model
                .Entity<CustomerOrder>(order => order.Table("customer_orders"))
                .Entity<CustomerCard>(card => card.Table("customer_cards"))
                .Entity<PricedLine>(line => line.Table("priced_order_lines")));
            configure?.Invoke(services);
        });

        var db = new ContractDatabase(newScope());
        var builder = new MigrationBuilder();
        // The index a correlated subquery over each customer's orders wants.
        builder.For<CustomerOrder>(order => order
            .EnsureCollection()
            .CompositeIndex(keys => keys.Ascending(x => x.CustomerId).Descending(x => x.PlacedAt)));
        builder.For<CustomerCard>(card => card.EnsureCollection());
        builder.For<PricedLine>(line => line.EnsureCollection());
        await db.Resolve<IMigrationExecutor>().ApplyAsync(builder.Operations);
        return db;
    }

    /// <summary>The keyword the provider's dialect limits a statement with.</summary>
    protected abstract string LimitKeyword { get; }

    /// <summary>Whether the server lets a derived table inside a subquery read the subquery's enclosing row.</summary>
    protected virtual bool CorrelatesInsideDerivedTables => true;

    /// <summary>A method of the consumer's own — no store can run it.</summary>
    public static bool IsPriority(CustomerOrder order) => order.Total >= 200;

    /// <summary>Another method of the consumer's own.</summary>
    public static decimal Discounted(PricedLine line) => line.Price * line.Quantity * 0.9m;

    /// <summary>Twenty orders across five customers, placed an hour apart, every total distinct.</summary>
    protected static List<CustomerOrder> Twenty() => Enumerable.Range(0, 20).Select(index => new CustomerOrder
    {
        Id = new Guid($"10000000-0000-0000-0000-{index:D12}"),
        CustomerId = Customers[index % 5],
        PlacedAt = Start.AddHours(index),
        Total = Totals[index],
        Status = index % 3 == 0 ? "closed" : "open",
        Paid = true,
        ShippedAt = index % 4 == 0 ? null : Start.AddDays(30 - index),
    }).ToList();

    private static async Task<List<CustomerOrder>> SeedAsync(ContractDatabase db, List<CustomerOrder>? orders = null)
    {
        orders ??= Twenty();
        foreach (var order in orders)
        {
            await db.Orders.AddAsync(order);
        }

        await db.CommitAsync();
        return orders;
    }

    private static QueryOptions<CustomerOrder> After(Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> customization) =>
        new QueryOptions<CustomerOrder>().WithAfterCustomization(customization);

    private static IQueryable<CustomerOrder> NewestPerCustomer(IQueryable<CustomerOrder> orders) =>
        orders.Where(order => !orders.Any(newer => newer.CustomerId == order.CustomerId && newer.PlacedAt > order.PlacedAt));

    private static QueryPlan Explain(ContractDatabase db, QueryOptions<CustomerOrder> options) =>
        ((IExplainableRepository<CustomerOrder>)db.Orders).Explain(options);

    private static void AssertSame(IEnumerable<CustomerOrder> actual, IEnumerable<CustomerOrder> expected, bool ordered)
    {
        var actualIds = actual.Select(order => order.Id).ToList();
        var expectedIds = expected.Select(order => order.Id).ToList();
        if (ordered)
        {
            Assert.That(actualIds, Is.EqualTo(expectedIds), "the same rows as LINQ to Objects, in the same order");
        }
        else
        {
            Assert.That(actualIds, Is.EquivalentTo(expectedIds), "the same rows as LINQ to Objects");
        }
    }

    /// <summary>Runs the after-customization through the repository and through LINQ to Objects, and compares.</summary>
    private async Task AssertTranslatesAsync(Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> customization,
        bool ordered)
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var options = After(customization);

        var rows = await db.Orders.GetAllAsync(options);

        AssertSame(rows, customization(seeded.AsQueryable()), ordered);
        var plan = Explain(db, options);
        Assert.That(plan.ClientEvaluation, Is.False, $"every step runs in the store: {plan.Statement}");
        Assert.That(plan.Notes, Has.None.Contains("client-side"));
    }

    // ---------------------------------------------------------------- whatever the chain

    /// <summary>
    ///     Chains drawn from a fixed seed, each run through the store and through LINQ to Objects: what the operators do
    ///     together, which a test per operator does not say. A chain that differs is named by its steps.
    /// </summary>
    [Test]
    public async Task Chains_of_any_steps_answer_as_LINQ_to_Objects_does()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var random = new Random(20261223);
        var wrong = new List<string>();
        for (var number = 0; number < 80; number++)
        {
            var (chain, steps, ordered) = RandomChain(random);
            var expected = chain(seeded.AsQueryable()).ToList();
            try
            {
                var rows = (await db.Orders.GetAllAsync(After(chain))).Select(order => order.Id).ToList();
                var count = await db.Orders.CountAsync(After(chain));
                var same = ordered
                    ? rows.SequenceEqual(expected.Select(order => order.Id))
                    : rows.OrderBy(id => id).SequenceEqual(expected.Select(order => order.Id).OrderBy(id => id));
                if (!same || count != expected.Count)
                {
                    wrong.Add($"{steps}: {rows.Count} rows, a count of {count}, and {expected.Count} expected{(same ? "" : " (other rows, or another order)")}");
                }

                if (ordered)
                {
                    var page = await db.Orders.GetPagedAsync(new PageRequest(2, 3), After(chain));
                    if (!page.Items.Select(order => order.Id).SequenceEqual(expected.Skip(3).Take(3).Select(order => order.Id)) || page.TotalCount != expected.Count)
                    {
                        wrong.Add($"{steps}: page 2 of 3");
                    }
                }
            }
            catch (Exception exception)
            {
                wrong.Add($"{steps}: {exception.GetType().Name} {exception.Message.Split('\n')[0]}");
            }
        }

        Assert.That(wrong, Is.Empty, string.Join("\n", wrong));
    }

    /// <summary>
    ///     Up to six steps, their constants drawn beforehand so both runs see the same ones. A sort always ends in a member no
    ///     two orders share, and a concatenation is sorted at once: the rest is what SQL leaves open.
    /// </summary>
    private static (Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> Chain, string Steps, bool Ordered) RandomChain(Random random)
    {
        var steps = new List<Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>>();
        var names = new List<string>();
        var (ordered, sets) = (false, 0);

        void Add(string name, Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> step)
        {
            names.Add(name);
            steps.Add(step);
        }

        void Sort()
        {
            ordered = true;
            switch (random.Next(4))
            {
                case 0: Add("OrderBy(PlacedAt)", q => q.OrderBy(o => o.PlacedAt)); break;
                case 1: Add("OrderByDescending(Total)", q => q.OrderByDescending(o => o.Total)); break;
                case 2: Add("OrderBy(Customer).ThenByDescending(PlacedAt)", q => q.OrderBy(o => o.CustomerId).ThenByDescending(o => o.PlacedAt)); break;
                default: Add("OrderByDescending(Status).ThenBy(Total)", q => q.OrderByDescending(o => o.Status).ThenBy(o => o.Total)); break;
            }
        }

        for (var length = random.Next(2, 7); steps.Count < length;)
        {
            var total = Totals[random.Next(Totals.Length)];
            var few = random.Next(0, 6);
            var many = random.Next(4, 16);
            var customer = Customers[random.Next(Customers.Length)];
            switch (random.Next(sets < 2 ? 24 : 18))
            {
                case 0 or 1: Sort(); break;
                case 2: Add($"Where(Total > {total})", q => q.Where(o => o.Total > total)); break;
                case 3: Add("Where(open)", q => q.Where(o => o.Status == "open")); break;
                case 4: Add("Where(not shipped, or cheap)", q => q.Where(o => o.ShippedAt == null || o.Total < total)); break;
                case 5: Add("Where(not the customer's)", q => q.Where(o => !(o.CustomerId == customer && o.Total > total))); break;
                case 6 or 7: Add($"Take({many})", q => q.Take(many)); break;
                case 8: Add($"Skip({few})", q => q.Skip(few)); break;
                case 9: Add($"TakeLast({many})", q => q.TakeLast(many)); break;
                case 10: Add($"SkipLast({few})", q => q.SkipLast(few)); break;
                case 11: Add($"TakeWhile(Total != {total})", q => q.TakeWhile(o => o.Total != total)); break;
                case 12: Add($"SkipWhile(Total != {total})", q => q.SkipWhile(o => o.Total != total)); break;
                case 13: Add("Reverse()", q => q.Reverse()); break;
                case 14: Add("DistinctBy(Customer)", q => q.DistinctBy(o => o.CustomerId)); break;
                case 15: Add("Distinct()", q => q.Distinct()); break;
                case 16: Add($"Except(Total > {total})", q => q.Except(q.Where(o => o.Total > total))); break;
                case 17: Add("Intersect(open)", q => q.Intersect(q.Where(o => o.Status == "open"))); break;
                case 18:
                    sets++;
                    Add($"Union(Total < {total})", q => q.Where(o => o.Status == "closed").Union(q.Where(o => o.Total < total)));
                    Sort();
                    break;
                case 19:
                    sets++;
                    Add("Concat(the others)", q => q.Where(o => o.Total > total).Concat(q.Where(o => o.Total <= total)));
                    Sort();
                    break;
                case 20:
                    sets++;
                    Add("Where(no newer)", q => q.Where(o => !q.Any(n => n.CustomerId == o.CustomerId && n.PlacedAt > o.PlacedAt)));
                    break;
                case 21:
                    sets++;
                    Add($"Where(Count >= {1 + (few % 3)})", q => q.Where(o => q.Count(n => n.CustomerId == o.CustomerId) >= 1 + (few % 3)));
                    break;
                case 22:
                    sets++;
                    Add("Where(the customer's largest)", q => q.Where(o => o.Total == q.Where(n => n.CustomerId == o.CustomerId).Max(n => n.Total)));
                    break;
                default:
                    sets++;
                    Add($"Where(customers with Total > {total})",
                        q => q.Where(o => q.Where(n => n.Total > total).Select(n => n.CustomerId).Contains(o.CustomerId)));
                    break;
            }
        }

        return (query => steps.Aggregate(query, (current, step) => step(current)), string.Join(".", names), ordered);
    }

    // ---------------------------------------------------------------- a customization takes effect

    [Test]
    public async Task An_after_customization_filters_the_read()
    {
        using var db = await OpenAsync();
        await SeedAsync(db, [Order(50), Order(150), Order(300)]);

        var rows = await db.Orders.GetAllAsync(After(orders => orders.Where(order => order.Total > 100)));

        Assert.That(rows.Select(order => order.Total), Is.EquivalentTo(new[] { 150m, 300m }));
    }

    [Test]
    public async Task A_before_customization_filters_the_read()
    {
        using var db = await OpenAsync();
        await SeedAsync(db, [Order(50), Order(150), Order(300)]);

        var rows = await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>()
            .WithBeforeCustomization(orders => orders.Where(order => order.Total > 100)));

        Assert.That(rows.Select(order => order.Total), Is.EquivalentTo(new[] { 150m, 300m }));
    }

    // ---------------------------------------------------------------- in a fixed order

    [Test]
    public async Task An_after_customization_ordering_replaces_the_sortings()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);

        var rows = await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>()
            .OrderBy(order => order.CustomerId)
            .WithAfterCustomization(orders => orders.OrderByDescending(order => order.PlacedAt)));

        AssertSame(rows, seeded.OrderByDescending(order => order.PlacedAt), ordered: true);
    }

    [Test]
    public async Task An_after_customization_can_extend_the_sortings()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);

        var rows = await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>()
            .OrderBy(order => order.CustomerId)
            .WithAfterCustomization(orders => ((IOrderedQueryable<CustomerOrder>)orders).ThenByDescending(order => order.PlacedAt)));

        // The customer ids differ only in their last byte, so every store orders them the way .NET does.
        AssertSame(rows, seeded.OrderBy(order => order.CustomerId).ThenByDescending(order => order.PlacedAt), ordered: true);
    }

    [Test]
    public async Task The_paging_pages_over_what_the_after_customization_returns()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);

        var page = await db.Orders.GetPagedAsync(new PageRequest(2, 5),
            After(orders => orders.OrderBy(order => order.PlacedAt).Take(7)));

        var oldest = seeded.OrderBy(order => order.PlacedAt).ToList();
        AssertSame(page.Items, [oldest[5], oldest[6]], ordered: true);
        Assert.That(page.TotalCount, Is.EqualTo(7), "the total counts what the customization keeps");
    }

    [Test]
    public async Task A_before_customization_combines_with_the_filter()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);

        var rows = await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>()
            .Where(order => order.Status == "open")
            .WithBeforeCustomization(orders => orders.Where(order => order.Total > 100)));

        AssertSame(rows, seeded.Where(order => order.Status == "open" && order.Total > 100), ordered: false);
    }

    [Test]
    public async Task A_globally_filtered_row_is_not_part_of_what_a_customization_receives()
    {
        using var db = await OpenAsync(services =>
            services.AddSingleton(new QueryFilters().For<CustomerOrder>(order => !order.Deleted)));
        var seeded = Twenty();
        var newest = seeded.Where(order => order.CustomerId == Customers[0]).MaxBy(order => order.PlacedAt)!;
        newest.Deleted = true;
        await SeedAsync(db, seeded);

        var rows = await db.Orders.GetAllAsync(After(NewestPerCustomer));

        var live = seeded.Where(order => !order.Deleted).AsQueryable();
        AssertSame(rows, NewestPerCustomer(live), ordered: false);
        Assert.That(rows.Select(order => order.Id), Does.Not.Contain(newest.Id));
        Assert.That(rows.Count(order => order.CustomerId == Customers[0]), Is.EqualTo(1),
            "the customer's newest order that is not deleted takes its place");
    }

    // ---------------------------------------------------------------- every step SQL can express runs in the store

    [Test]
    public async Task A_translatable_after_customization_needs_no_opt_in() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Total > 100).OrderBy(order => order.PlacedAt).Take(10), ordered: true);

    [Test]
    public async Task A_filter_after_a_page_filters_the_page() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).Take(10).Where(order => order.Total > 100), ordered: true);

    [Test]
    public async Task An_ordering_after_a_page_orders_the_page() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.Total).Take(8).OrderByDescending(order => order.PlacedAt), ordered: true);

    [Test]
    public async Task Skips_and_takes_compose_in_any_order() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).Skip(2).Take(10).Skip(3).Take(4), ordered: true);

    [Test]
    public async Task SkipWhile_runs_in_the_store() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).SkipWhile(order => order.Total < 1000), ordered: true);

    [Test]
    public async Task TakeWhile_runs_in_the_store() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).TakeWhile(order => order.Total < 1000), ordered: true);

    [Test]
    public async Task Each_customers_newest_order_asked_with_DistinctBy() =>
        await AssertTranslatesAsync(orders => orders.OrderByDescending(order => order.PlacedAt).DistinctBy(order => order.CustomerId), ordered: true);

    [Test]
    public async Task Two_filters_combined_as_a_union() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Status == "open").Union(orders.Where(order => order.Total > 1000)), ordered: false);

    [Test]
    public async Task A_concat_keeps_both_sides_and_orders_after_it() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Total > 1000).Concat(orders.Where(order => order.Total > 300))
            .OrderBy(order => order.Total), ordered: true);

    [Test]
    public async Task Distinct_after_a_concat_keeps_each_row_once() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Total > 1000).Concat(orders.Where(order => order.Total > 300)).Distinct(), ordered: false);

    [Test]
    public async Task Intersect_keeps_the_rows_both_sides_hold() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Total > 100).Intersect(orders.Where(order => order.Status == "closed")), ordered: false);

    [Test]
    public async Task Except_keeps_the_rows_only_the_left_holds() =>
        await AssertTranslatesAsync(orders => orders.Where(order => order.Total > 100).Except(orders.Where(order => order.Status == "closed")), ordered: false);

    [Test]
    public async Task The_newest_rows_oldest_of_them_first() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).TakeLast(3), ordered: true);

    [Test]
    public async Task SkipLast_leaves_the_last_rows_out() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.PlacedAt).SkipLast(15), ordered: true);

    [Test]
    public async Task Reverse_inverts_the_order() =>
        await AssertTranslatesAsync(orders => orders.OrderBy(order => order.Total).Take(6).Reverse(), ordered: true);

    // ---------------------------------------------------------------- a filter over the queried set runs in the store

    [Test]
    public async Task Each_customers_newest_order() =>
        await AssertTranslatesAsync(NewestPerCustomer, ordered: false);

    [Test]
    public async Task Each_customers_newest_open_order()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var options = new QueryOptions<CustomerOrder>().Where(order => order.Status == "open").WithAfterCustomization(NewestPerCustomer);

        var rows = await db.Orders.GetAllAsync(options);

        AssertSame(rows, NewestPerCustomer(seeded.Where(order => order.Status == "open").AsQueryable()), ordered: false);
        Assert.That(Explain(db, options).ClientEvaluation, Is.False);
    }

    [Test]
    public async Task Each_customers_highest_total_order_asked_with_All() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            orders.All(other => other.CustomerId != order.CustomerId || other.Total <= order.Total)), ordered: false);

    [Test]
    public async Task Each_customers_newest_order_asked_with_Max() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            order.PlacedAt == orders.Where(other => other.CustomerId == order.CustomerId).Max(other => other.PlacedAt)), ordered: false);

    [Test]
    public async Task Each_customers_newest_order_asked_with_First() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            order.Id == orders.Where(other => other.CustomerId == order.CustomerId)
                .OrderByDescending(other => other.PlacedAt).First().Id), ordered: false);

    [Test]
    public async Task Customers_with_more_than_one_large_order_asked_with_Count() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            orders.Count(other => other.CustomerId == order.CustomerId && other.Total > 200) > 1), ordered: false);

    [Test]
    public async Task Orders_of_customers_who_have_a_large_order_asked_with_Contains() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            orders.Where(other => other.Total > 1000).Select(other => other.CustomerId).Contains(order.CustomerId)), ordered: false);

    [Test]
    public async Task Orders_above_their_customers_average_asked_with_Average() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            order.Total > orders.Where(other => other.CustomerId == order.CustomerId).Average(other => other.Total)), ordered: false);

    [Test]
    public async Task Customers_whose_orders_add_up_asked_with_Sum() =>
        await AssertTranslatesAsync(orders => orders.Where(order =>
            orders.Where(other => other.CustomerId == order.CustomerId).Sum(other => other.Total) > 1500), ordered: false);

    [Test]
    public async Task A_set_paged_inside_the_predicate_is_tested_as_paged()
    {
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> twoNewest = orders => orders.Where(order =>
            orders.Where(other => other.CustomerId == order.CustomerId).OrderByDescending(other => other.PlacedAt).Take(2)
                .Any(other => other.Id == order.Id));

        if (CorrelatesInsideDerivedTables)
        {
            await AssertTranslatesAsync(twoNewest, ordered: false);
            return;
        }

        // The server cannot run this shape, so it is refused before a statement is sent — and with the opt-in it
        // still returns the right rows, tested against the whole set.
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        Assert.ThrowsAsync<NotSupportedException>(() => db.Orders.GetAllAsync(After(twoNewest)));
        AssertSame(await db.Orders.GetAllAsync(After(twoNewest).AllowClientEvaluation()), twoNewest(seeded.AsQueryable()), ordered: false);
    }

    // ---------------------------------------------------------------- what the store cannot run, client-side only when opted in

    [Test]
    public async Task A_method_of_the_consumers_is_refused_without_the_opt_in()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);

        var failure = Assert.ThrowsAsync<NotSupportedException>(() =>
            db.Orders.GetAllAsync(After(orders => orders.Where(order => IsPriority(order)))));

        Assert.That(failure!.Message, Does.Contain("IsPriority").And.Contain("AllowClientEvaluation()"));
    }

    [Test]
    public async Task A_method_of_the_consumers_runs_client_side_with_the_opt_in()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var options = After(orders => orders.Where(order => IsPriority(order))).AllowClientEvaluation();

        var rows = await db.Orders.GetAllAsync(options);

        AssertSame(rows, seeded.Where(IsPriority), ordered: false);
        Assert.That(Explain(db, options).Notes, Has.Some.Contains("IsPriority").And.Contains("client-side"));
    }

    [Test]
    public async Task A_customization_that_runs_its_query_while_built_runs_client_side_with_the_opt_in()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db, Twenty().Take(10).ToList());
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> half =
            orders => orders.OrderBy(order => order.PlacedAt).Take(orders.Count() / 2);

        Assert.ThrowsAsync<NotSupportedException>(() => db.Orders.GetAllAsync(After(half)));
        var rows = await db.Orders.GetAllAsync(After(half).AllowClientEvaluation());

        AssertSame(rows, seeded.OrderBy(order => order.PlacedAt).Take(5), ordered: true);
    }

    [Test]
    public async Task A_tested_set_that_itself_runs_client_side_is_read_whole_even_a_page_at_a_time()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var options = new QueryOptions<CustomerOrder>()
            .Where(order => IsPriority(order))
            .WithAfterCustomization(NewestPerCustomer)
            .AllowClientEvaluation();

        var page = await db.Orders.GetPagedAsync(new PageRequest(1, 2), options);

        var expected = NewestPerCustomer(seeded.Where(IsPriority).AsQueryable()).Select(order => order.Id).ToList();
        Assert.That(expected, Has.Count.EqualTo(5), "five customers have priority orders");
        Assert.That(page.TotalCount, Is.EqualTo(5));
        Assert.That(page.Items.Count(), Is.EqualTo(2));
        Assert.That(page.Items.Select(order => order.Id), Is.SubsetOf(expected),
            "each is its customer's newest priority order — tested against every priority order, not the page");
    }

    [Test]
    public async Task A_mixed_customization_is_explained_step_by_step()
    {
        using var db = await OpenAsync();
        var options = After(orders => orders.Where(order => order.Total > 100).Where(order => IsPriority(order)))
            .AllowClientEvaluation();

        var plan = Explain(db, options);

        Assert.That(plan.Notes, Has.Some.Contains("Total").And.Contains("runs in the store"));
        Assert.That(plan.Notes, Has.Some.Contains("IsPriority").And.Contains("client-side"));
        Assert.That(plan.Statement, Does.Contain(">"), "the Total filter is in the statement");
    }

    // ---------------------------------------------------------------- every read takes the composed query

    [Test]
    public async Task Every_read_takes_a_customization_that_pages()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var options = After(orders => orders.OrderByDescending(order => order.Total).Take(3));
        var top = seeded.OrderByDescending(order => order.Total).Take(3).ToList();
        var aggregates = (IAggregateReadRepository<CustomerOrder>)db.Orders;

        AssertSame(await db.Orders.GetAllAsync(options), top, ordered: true);
        Assert.That(await db.Orders.GetMappedAsync(order => order.Total, options), Is.EqualTo(top.Select(order => order.Total)));
        Assert.That((await db.Orders.GetFirstAsync(options))!.Id, Is.EqualTo(top[0].Id));
        Assert.That(await db.Orders.CountAsync(options), Is.EqualTo(3));
        Assert.That(await db.Orders.AnyAsync(options), Is.True);
        Assert.That(await db.Orders.AnyAsync(After(orders => orders.Where(order => order.Total > 99999))), Is.False);
        Assert.That(await db.Orders.SumAsync(order => order.Total, options), Is.EqualTo(top.Sum(order => order.Total)));
        Assert.That(await aggregates.MinAsync(order => order.Total, options), Is.EqualTo(top.Min(order => order.Total)));
        Assert.That(await aggregates.AverageAsync(order => order.Total, options),
            Is.EqualTo((double)top.Average(order => order.Total)).Within(0.0001));

        var page = await db.Orders.GetPagedAsync(new PageRequest(1, 2), options);
        AssertSame(page.Items, top.Take(2), ordered: true);
        Assert.That(page.TotalCount, Is.EqualTo(3));

        var mappedPage = await db.Orders.GetPagedAsync(new PageRequest(2, 2), order => order.Total, options);
        Assert.That(mappedPage.Items, Is.EqualTo(new[] { top[2].Total }));

        var open = await db.Orders.GetFilteredAsync(order => order.Status == "open", options);
        AssertSame(open, seeded.Where(order => order.Status == "open").OrderByDescending(order => order.Total).Take(3), ordered: true);

        var outside = seeded.OrderByDescending(order => order.Total).ElementAt(5);
        Assert.That((await db.Orders.GetAsync(outside.Id, options))!.Id, Is.EqualTo(outside.Id),
            "the id is the call's own filter, so it applies before the customization, as it does on Entity Framework");

        var streamed = new List<CustomerOrder>();
        await foreach (var order in ((IStreamingReadRepository<CustomerOrder>)db.Orders).GetStreamAsync(options))
        {
            streamed.Add(order);
        }

        AssertSame(streamed, top, ordered: true);
        Assert.That(Explain(db, options).Statement, Does.Contain(LimitKeyword));
    }

    [Test]
    public async Task Keyset_paging_continues_the_composed_read()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var continued = (IContinuationReadRepository<CustomerOrder>)db.Orders;
        var options = After(orders => orders.Where(order => order.Total > 100));

        var first = await continued.GetPageAsync(4, null, options);
        var second = await continued.GetPageAsync(4, first.ContinuationToken, options);

        var expected = seeded.Where(order => order.Total > 100).OrderBy(order => order.Id).ToList();
        AssertSame(first.Items.Concat(second.Items), expected.Take(8), ordered: true);
        Assert.ThrowsAsync<NotSupportedException>(() =>
            continued.GetPageAsync(4, null, After(orders => orders.OrderBy(order => order.PlacedAt))));
    }

    [Test]
    public async Task A_grouped_read_groups_the_composed_read()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var grouped = (IGroupedReadRepository<CustomerOrder>)db.Orders;

        var filtered = await grouped.GroupByAsync(order => order.CustomerId,
            group => new CustomerTally { CustomerId = group.Key, Orders = group.Count() },
            options: After(orders => orders.Where(order => order.Total > 100)));
        var paged = await grouped.GroupByAsync(order => order.CustomerId,
            group => new CustomerTally { CustomerId = group.Key, Orders = group.Count() },
            options: After(orders => orders.OrderBy(order => order.PlacedAt).Take(7)));

        Assert.That(filtered.ToDictionary(tally => tally.CustomerId, tally => tally.Orders),
            Is.EquivalentTo(seeded.Where(order => order.Total > 100).GroupBy(order => order.CustomerId)
                .ToDictionary(group => group.Key, group => group.Count())));
        Assert.That(paged.Sum(tally => tally.Orders), Is.EqualTo(7), "the groups are made of the seven rows kept");
    }

    // ---------------------------------------------------------------- with the rest of what a read takes

    private static async Task SeedCardsAsync(ContractDatabase db)
    {
        var cards = db.Resolve<IAsyncRepository<CustomerCard, Guid>>();
        for (var index = 0; index < Customers.Length; index++)
        {
            await cards.AddAsync(new CustomerCard { Id = Customers[index], Name = "card-" + (char)('e' - index) });
        }

        await db.CommitAsync();
    }

    [Test]
    public async Task A_customization_filters_and_sorts_across_a_reference()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        await SeedCardsAsync(db);
        var options = After(orders => orders.Where(order => order.Customer!.Name != "card-c")
            .OrderBy(order => order.Customer!.Name).ThenByDescending(order => order.PlacedAt).Take(6));

        var rows = await db.Orders.GetAllAsync(options);

        // card-a is the last customer's, so the names sort the customers the other way round.
        AssertSame(rows, seeded.Where(order => order.CustomerId != Customers[2])
            .OrderByDescending(order => order.CustomerId).ThenByDescending(order => order.PlacedAt).Take(6), ordered: true);
        Assert.That(Explain(db, options).ClientEvaluation, Is.False);
    }

    [Test]
    public async Task A_projection_reads_related_rows_over_a_customized_read()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        await SeedCardsAsync(db);

        var rows = await db.Orders.GetMappedAsync(order => new { order.Total, order.Customer!.Name },
            After(orders => orders.OrderByDescending(order => order.Total).Take(2)));

        var top = seeded.OrderByDescending(order => order.Total).Take(2).ToList();
        Assert.That(rows.Select(row => (row.Total, row.Name)), Is.EqualTo(top.Select(order =>
            (order.Total, "card-" + (char)('e' - Array.IndexOf(Customers, order.CustomerId))))));
    }

    [Test]
    public async Task The_sortings_place_their_nulls_under_a_customization()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        QueryOptions<CustomerOrder> Missing(NullsOrder nulls) => new QueryOptions<CustomerOrder>()
            .OrderBy(order => order.ShippedAt, nulls).ThenBy(order => order.Total)
            .WithAfterCustomization(orders => orders.Take(7));

        var first = await db.Orders.GetAllAsync(Missing(NullsOrder.First));
        var last = await db.Orders.GetAllAsync(Missing(NullsOrder.Last));

        AssertSame(first, seeded.OrderBy(order => order.ShippedAt.HasValue).ThenBy(order => order.ShippedAt).ThenBy(order => order.Total).Take(7), ordered: true);
        AssertSame(last, seeded.OrderBy(order => !order.ShippedAt.HasValue).ThenBy(order => order.ShippedAt).ThenBy(order => order.Total).Take(7), ordered: true);
    }

    [Test]
    public async Task The_options_skip_and_take_apply_after_the_customization()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);

        var rows = await db.Orders.GetAllAsync(After(orders => orders.OrderBy(order => order.PlacedAt).Take(5)).Skip(3).Take(10));

        AssertSame(rows, seeded.OrderBy(order => order.PlacedAt).Take(5).Skip(3), ordered: true);
    }

    [Test]
    public async Task An_optional_clause_goes_away_inside_a_customization()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        string? status = null;
        decimal? floor = 300;
        var options = After(orders => orders.Where(order => (status == null || order.Status == status) && (floor == null || order.Total > floor)));

        AssertSame(await db.Orders.GetAllAsync(options), seeded.Where(order => order.Total > 300), ordered: false);
        Assert.That(Explain(db, options).ClientEvaluation, Is.False);
    }

    [Test]
    public async Task Taking_nothing_returns_nothing()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);

        Assert.That(await db.Orders.GetAllAsync(After(orders => orders.OrderBy(order => order.Total).Take(0))), Is.Empty);
        Assert.That(await db.Orders.CountAsync(After(orders => orders.Take(0))), Is.Zero);
    }

    [Test]
    public async Task A_row_lock_is_refused_over_a_customization()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);
        var uow = (Data.Relational.Repository.RelationalUnitOfWork)db.Resolve<IUnitOfWork>();
        await uow.BeginTransactionAsync();

        var failure = Assert.ThrowsAsync<NotSupportedException>(() =>
            db.Orders.GetAllAsync(After(orders => orders.Where(order => order.Total > 100)).ForUpdate()));

        Assert.That(failure!.Message, Does.Contain("ForUpdate"));
        await uow.RollbackTransactionAsync();
    }

    [Test]
    public async Task A_read_without_a_customization_reads_the_table_itself()
    {
        using var db = await OpenAsync();

        var plan = Explain(db, new QueryOptions<CustomerOrder>().Where(order => order.Total > 1).OrderBy(order => order.PlacedAt));

        Assert.That(plan.Statement.Split("SELECT"), Has.Length.EqualTo(2), "one SELECT, over the table");
    }

    // ---------------------------------------------------------------- aggregate reads

    [Test]
    public async Task A_count_after_a_customization_that_pages_is_one_value()
    {
        var log = new CommandLog();
        using var db = await OpenAsync(log.Attach);
        await SeedAsync(db, Twenty().Take(10).ToList());
        log.Clear();

        var count = await db.Orders.CountAsync(After(orders => orders.OrderBy(order => order.PlacedAt).Take(3)));

        Assert.That(count, Is.EqualTo(3));
        Assert.That(log.Statements, Has.Count.EqualTo(1), "one statement answers it");
        Assert.That(log.Statements.Single(), Does.Contain("COUNT(*)"));
    }

    [Test]
    public async Task A_sum_over_the_largest_orders()
    {
        using var db = await OpenAsync();
        await SeedAsync(db, [Order(50), Order(150), Order(300)]);

        var sum = await db.Orders.SumAsync(order => order.Total,
            After(orders => orders.OrderByDescending(order => order.Total).Take(2)));

        Assert.That(sum, Is.EqualTo(450m));
    }

    [Test]
    public async Task AllAsync_answers_from_the_store_with_at_most_one_row()
    {
        var log = new CommandLog();
        using var db = await OpenAsync(log.Attach);
        var orders = Enumerable.Range(0, 1000).Select(index => Order(index, paid: true)).ToList();
        await SeedAsync(db, orders);
        log.Clear();

        Assert.That(await db.Orders.AllAsync(order => order.Paid), Is.True);
        Assert.That(log.Statements, Has.Count.EqualTo(1));
        Assert.That(log.Statements.Single(), Does.Contain(LimitKeyword), "the store returns at most one row");

        orders[500].Paid = false;
        await db.Orders.ModifyAsync(orders[500]);
        await db.CommitAsync();
        Assert.That(await db.Orders.AllAsync(order => order.Paid), Is.False);
    }

    [Test]
    public async Task AllAsync_refuses_a_predicate_the_store_cannot_express_without_the_opt_in()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);

        var failure = Assert.ThrowsAsync<NotSupportedException>(() => db.Orders.AllAsync(order => IsPriority(order)));

        Assert.That(failure!.Message, Does.Contain("IsPriority").And.Contain("AllowClientEvaluation()"));
        Assert.That(await db.Orders.AllAsync(order => IsPriority(order), new QueryOptions<CustomerOrder>().AllowClientEvaluation()),
            Is.False);
    }

    [Test]
    public async Task The_value_of_every_line_is_summed_in_the_store()
    {
        var log = new CommandLog();
        using var db = await OpenAsync(log.Attach);
        await SeedLinesAsync(db);
        log.Clear();

        var sum = await db.Lines.SumAsync(line => line.Price * line.Quantity);

        Assert.That(sum, Is.EqualTo(40.00m));
        Assert.That(log.Statements, Has.Count.EqualTo(1));
        Assert.That(log.Statements.Single(), Does.Contain("SUM("));
    }

    [Test]
    public async Task The_largest_line_value_is_computed_in_the_store()
    {
        using var db = await OpenAsync();
        await SeedLinesAsync(db);

        var max = await ((IAggregateReadRepository<PricedLine>)db.Lines).MaxAsync(line => line.Price * line.Quantity);

        Assert.That(max, Is.EqualTo(30.00m));
    }

    [Test]
    public async Task A_computation_the_store_cannot_express_needs_the_opt_in()
    {
        using var db = await OpenAsync();
        await SeedLinesAsync(db);

        var failure = Assert.ThrowsAsync<NotSupportedException>(() => db.Lines.SumAsync(line => Discounted(line)));
        var sum = await db.Lines.SumAsync(line => Discounted(line), new QueryOptions<PricedLine>().AllowClientEvaluation());

        Assert.That(failure!.Message, Does.Contain("Discounted").And.Contain("AllowClientEvaluation()"));
        Assert.That(sum, Is.EqualTo(36.00m));
    }

    // ---------------------------------------------------------------- helpers

    private static int _sequence;

    private static CustomerOrder Order(decimal total, bool paid = true) => new()
    {
        Id = Guid.NewGuid(),
        CustomerId = Customers[Interlocked.Increment(ref _sequence) % 5],
        PlacedAt = Start.AddMinutes(Interlocked.Increment(ref _sequence)),
        Total = total,
        Paid = paid,
    };

    private static async Task SeedLinesAsync(ContractDatabase db)
    {
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Price = 2.50m, Quantity = 4 });
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Price = 10.00m, Quantity = 3 });
        await db.CommitAsync();
    }

    /// <summary>Collects every statement the engine logs as executed.</summary>
    protected sealed class CommandLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _statements = new();

        public IReadOnlyList<string> Statements => _statements.ToList();

        public void Attach(IServiceCollection services) =>
            services.AddSingleton<ILoggerFactory>(_ =>
            {
                var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
                factory.AddProvider(this);
                return factory;
            });

        public void Clear() => _statements.Clear();

        public ILogger CreateLogger(string categoryName) => new Logger(_statements);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> statements) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                // CommandExecuted: one entry per statement the engine sent.
                if (eventId.Id == 10001)
                {
                    statements.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
