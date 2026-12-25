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

    public int Units { get; set; }

    public OrderStage Stage { get; set; } = OrderStage.Draft;

    /// <summary>Stored as its text (<c>NO-0007</c>), which the database never compares with a number.</summary>
    public OrderNumber Number { get; set; } = new(0);

    /// <summary>The order this one replaces: another member of the same type, with a converter of its own.</summary>
    public OrderNumber Replaces { get; set; } = new(0);

    /// <summary>Two numbers kept as text, which orders 9 after 10.</summary>
    public int Low { get; set; }

    public int High { get; set; }

    [Modeling.DateStorage(WithoutZone = true)]
    public DateTime OpenedAt { get; set; }

    [Modeling.DateStorage(WithoutZone = true, Precision = 3)]
    public DateTime DueAt { get; set; }

    [Modeling.Facet(Length = 40)]
    public string? Note { get; set; }

    public CustomerCard? Customer { get; set; }

    public List<PricedLine> Lines { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Kept as its labels, whose text orders otherwise than the values do (approved, draft, packed).</summary>
[Modeling.EnumType]
public enum OrderStage
{
    Approved = 3,
    Draft = 1,
    Packed = 2,
}

/// <summary>A number of the consumer's own type, which a converter stores.</summary>
public sealed record OrderNumber(int Value);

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

    public Guid CustomerOrderId { get; set; }

    public decimal Price { get; set; }

    public int Quantity { get; set; }

    public int Packs { get; set; } = 1;

    public int? Bonus { get; set; }

    public float Weight { get; set; }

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
                .Entity<CustomerOrder>(order => order.Table("customer_orders")
                    .Converts(x => x.Number, number => $"NO-{number.Value:D4}", text => new OrderNumber(int.Parse(text[3..])))
                    .Converts(x => x.Low, number => number.ToString(System.Globalization.CultureInfo.InvariantCulture), int.Parse)
                    .Converts(x => x.High, number => number.ToString(System.Globalization.CultureInfo.InvariantCulture), int.Parse)
                    .Converts(x => x.Replaces, number => $"NO-{number.Value:D4}", text => new OrderNumber(int.Parse(text[3..]))))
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
        Units = index % 7,
        Stage = (OrderStage)(1 + (index % 3)),
        Number = new OrderNumber(index),
        Replaces = new OrderNumber(index / 2),
        Low = index,
        High = index + 1,
        OpenedAt = Start.AddHours(index),
        DueAt = Start.AddHours(index + 3 * (index % 4)),
        Note = index % 5 == 0 ? null : index % 2 == 0 ? "a gift" : "for the office",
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
    /// <param name="inMemory">Whether some of the steps are code only the application can run, so the chain ends in memory.</param>
    [TestCase(false)]
    [TestCase(true)]
    public async Task Chains_of_any_steps_answer_as_LINQ_to_Objects_does(bool inMemory)
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var random = new Random(20261223);
        var wrong = new List<string>();
        for (var number = 0; number < 80; number++)
        {
            var (chain, steps, ordered) = RandomChain(random, inMemory);
            var expected = chain(seeded.AsQueryable()).ToList();
            QueryOptions<CustomerOrder> Options() => inMemory ? After(chain).AllowClientEvaluation() : After(chain);
            try
            {
                var rows = (await db.Orders.GetAllAsync(Options())).Select(order => order.Id).ToList();
                var count = await db.Orders.CountAsync(Options());
                var same = ordered
                    ? rows.SequenceEqual(expected.Select(order => order.Id))
                    : rows.OrderBy(id => id).SequenceEqual(expected.Select(order => order.Id).OrderBy(id => id));
                if (!same || count != expected.Count)
                {
                    wrong.Add($"{steps}: {rows.Count} rows, a count of {count}, and {expected.Count} expected{(same ? "" : " (other rows, or another order)")}");
                }

                if (ordered)
                {
                    var page = await db.Orders.GetPagedAsync(new PageRequest(2, 3), Options());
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
    private static (Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> Chain, string Steps, bool Ordered) RandomChain(Random random, bool inMemory)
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

        // The store takes the read up to a step like these; what comes after it runs over its rows.
        void Code()
        {
            switch (random.Next(3))
            {
                case 0: Add("Where(IsPriority)", q => q.Where(o => IsPriority(o))); break;
                case 1: Add("Where(every other)", q => q.Where((_, index) => index % 2 == 0)); break;
                default: Add("SkipWhile(IsPriority)", q => q.SkipWhile(o => IsPriority(o))); break;
            }
        }

        if (inMemory && random.Next(2) == 0)
        {
            Code();
        }

        for (var length = random.Next(2, 7); steps.Count < length;)
        {
            if (inMemory && random.Next(3) == 0)
            {
                Code();
            }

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

    /// <summary>A card per customer; <paramref name="seeded" /> gets them in memory, for LINQ to Objects to read.</summary>
    private static async Task SeedCardsAsync(ContractDatabase db, List<CustomerOrder>? seeded = null)
    {
        foreach (var order in seeded ?? [])
        {
            order.Customer = new CustomerCard { Id = order.CustomerId, Name = "card-" + (char)('e' - Array.IndexOf(Customers, order.CustomerId)) };
        }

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

    // ---------------------------------------------------------------- what runs in memory answers as the store would

    [Test]
    public async Task A_relation_after_a_step_that_runs_client_side_is_refused()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        await SeedCardsAsync(db, seeded);
        void Refused(QueryOptions<CustomerOrder> options, string relation)
        {
            var failure = Assert.CatchAsync(() => db.Orders.GetAllAsync(options.AllowClientEvaluation()));
            Assert.That(failure, Is.TypeOf<NotSupportedException>(), "nothing loads the relation, so answering would be guessing");
            Assert.That(failure!.Message, Does.Contain(relation));
        }

        Refused(new QueryOptions<CustomerOrder>().Where(order => order.Lines.Any())
            .WithBeforeCustomization(orders => orders.Take(orders.Count() / 2)), "Lines");
        Refused(After(orders => orders.Where(order => IsPriority(order)).Take(5).Where(order => !order.Lines.Any())), "Lines");
        Refused(After(orders => orders.Where(order => IsPriority(order)).Take(5).Where(order => order.Customer!.Name == "card-a")), "Customer");
        Refused(After(orders => orders.Where(order => IsPriority(order)).Take(5).OrderBy(order => order.Customer!.Name)), "Customer");

        // Before that step the store still runs it.
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> before = orders => orders
            .Where(order => order.Customer!.Name != "card-c").OrderBy(order => order.PlacedAt).Where(order => IsPriority(order)).Take(4);
        AssertSame(await db.Orders.GetAllAsync(After(before).AllowClientEvaluation()), before(seeded.AsQueryable()), ordered: true);
    }

    [Test]
    public async Task An_indexed_filter_runs_client_side_with_the_opt_in()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> everyOther =
            orders => orders.OrderBy(order => order.PlacedAt).Where((_, index) => index % 2 == 0);

        var refused = Assert.CatchAsync(() => db.Orders.GetAllAsync(After(everyOther)));

        Assert.That(refused, Is.TypeOf<NotSupportedException>());
        Assert.That(refused!.Message, Does.Contain("Where(").And.Contain("AllowClientEvaluation()"));
        AssertSame(await db.Orders.GetAllAsync(After(everyOther).AllowClientEvaluation()), everyOther(seeded.AsQueryable()), ordered: true);
    }

    [Test]
    public async Task A_captured_delegate_runs_client_side_with_the_opt_in()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        Func<CustomerOrder, bool> large = order => order.Total > 200;
        var compiled = ((System.Linq.Expressions.Expression<Func<CustomerOrder, bool>>)(order => order.Total > 200)).Compile();
        var expected = seeded.Where(order => order.Status == "open" && order.Total > 200).ToList();
        foreach (var filtered in new Func<QueryOptions<CustomerOrder>>[]
                 {
                     () => After(orders => orders.Where(order => order.Status == "open").Where(order => large(order))),
                     () => After(orders => orders.Where(order => order.Status == "open" && compiled(order))),
                     () => new QueryOptions<CustomerOrder>().Where(order => order.Status == "open" && large(order)),
                 })
        {
            var refused = Assert.CatchAsync(() => db.Orders.GetAllAsync(filtered()));
            var plan = Explain(db, filtered().AllowClientEvaluation());

            Assert.That(refused, Is.TypeOf<NotSupportedException>());
            Assert.That(refused!.Message, Does.Contain("AllowClientEvaluation()"));
            Assert.That(plan.Parameters, Does.Contain("open"), "the store still runs what is beside it");
            AssertSame(await db.Orders.GetAllAsync(filtered().AllowClientEvaluation()), expected, ordered: false);
        }
    }

    [Test]
    public async Task A_filter_that_runs_client_side_may_guard_a_captured_null()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        CustomerOrder? like = null;
        decimal? floor = null;

        var rows = await db.Orders.GetAllAsync(After(orders => orders.Where(order => IsPriority(order)).OrderBy(order => order.PlacedAt).Take(5)
            .Where(order => (like == null || order.Status == like.Status) && (!floor.HasValue || order.Total > floor.Value))).AllowClientEvaluation());

        AssertSame(rows, seeded.Where(IsPriority).OrderBy(order => order.PlacedAt).Take(5), ordered: true);
    }

    [Test]
    public async Task A_text_test_that_runs_client_side_does_not_match_a_missing_text()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        QueryOptions<CustomerOrder> Gifts() => new QueryOptions<CustomerOrder>().Where(order => order.Note!.Contains("gift"));
        var gifts = seeded.Where(order => order.Note is { } note && note.Contains("gift")).ToList();

        AssertSame(await db.Orders.GetAllAsync(Gifts()), gifts, ordered: false);
        AssertSame(await db.Orders.GetAllAsync(Gifts().AllowClientEvaluation()
            .WithBeforeCustomization(orders => orders.Take(orders.Count()))), gifts, ordered: false);
        AssertSame(await db.Orders.GetAllAsync(After(orders => orders.SkipWhile((_, index) => index < 0)
            .Where(order => order.Note!.Contains("gift"))).AllowClientEvaluation()), gifts, ordered: false);
    }

    [Test]
    public async Task An_order_that_runs_client_side_places_the_missing_values_where_the_store_does()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> shipped =
            orders => orders.OrderBy(order => order.ShippedAt).ThenBy(order => order.Total);
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> latest =
            orders => orders.OrderByDescending(order => order.ShippedAt).ThenByDescending(order => order.Stage).ThenBy(order => order.Total);

        foreach (var order in new[] { shipped, latest })
        {
            var store = await db.Orders.GetAllAsync(After(order));
            var memory = await db.Orders.GetAllAsync(After(orders => order(orders.SkipWhile((_, index) => index < 0))).AllowClientEvaluation());

            AssertSame(memory, store, ordered: true);
        }
    }

    [Test]
    public async Task What_an_aggregate_computes_in_memory_reads_no_relation_the_rows_do_not_carry()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), CustomerOrderId = seeded[0].Id, Quantity = 1, Price = 1 });
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), CustomerOrderId = seeded[0].Id, Quantity = 1, Price = 1 });
        await db.CommitAsync();
        var aggregates = (IAggregateReadRepository<CustomerOrder>)db.Orders;
        QueryOptions<CustomerOrder> Opted() => new QueryOptions<CustomerOrder>().AllowClientEvaluation();

        Assert.CatchAsync<NotSupportedException>(() => db.Orders.SumAsync(order => order.Lines.Count, Opted()));
        Assert.CatchAsync<NotSupportedException>(() => aggregates.MaxAsync(order => order.Lines.Count, Opted()));
        Assert.CatchAsync<NotSupportedException>(() => db.Orders.AllAsync(order => order.Lines.Count == 0 && IsPriority(order), Opted()));
        Assert.That(await db.Orders.SumAsync(order => order.Lines.Count, Opted().Include(order => order.Lines)), Is.EqualTo(2),
            "an include loads them");
        Assert.That(await db.Orders.AllAsync(order => order.Note!.Contains("gift") || !IsPriority(order), Opted()), Is.False,
            "a row without a note does not hold the text, and does not stop the read");
    }

    [Test]
    public async Task A_row_lock_is_refused_over_a_customization_that_ends_in_memory()
    {
        using var db = await OpenAsync();
        await SeedAsync(db);
        var uow = (Data.Relational.Repository.RelationalUnitOfWork)db.Resolve<IUnitOfWork>();
        await uow.BeginTransactionAsync();

        var failure = Assert.CatchAsync(() => db.Orders.GetAllAsync(
            After(orders => orders.Where(order => IsPriority(order)).Take(5)).ForUpdate().AllowClientEvaluation()));

        Assert.That(failure, Is.TypeOf<NotSupportedException>(), "rows read without a lock are not claimed");
        Assert.That(failure!.Message, Does.Contain("ForUpdate"));
        await uow.RollbackTransactionAsync();
    }

    // ---------------------------------------------------------------- what the store computes means what C# does

    [Test]
    public Task The_values_of_a_projected_set_are_counted_once() =>
        AssertTranslatesAsync(orders =>
        {
            var customers = orders.Select(order => order.CustomerId);
            return orders.Where(order => order.Units < customers.Distinct().Count());
        }, ordered: false);

    [Test]
    public async Task Sets_of_values_are_compared_by_the_value()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var wrong = new List<string>();
        foreach (var (name, sets) in new (string, Func<IQueryable<CustomerOrder>, IQueryable<Guid>>)[]
                 {
                     ("Union", q => q.Select(o => o.CustomerId).Union(q.Where(o => o.Total > 400).Select(o => o.CustomerId))),
                     ("Concat", q => q.Select(o => o.CustomerId).Concat(q.Where(o => o.Total > 400).Select(o => o.CustomerId))),
                     ("Intersect", q => q.Select(o => o.CustomerId).Intersect(q.Where(o => o.Total > 400).Select(o => o.CustomerId))),
                     ("Except", q => q.Select(o => o.CustomerId).Except(q.Where(o => o.Total > 400).Select(o => o.CustomerId))),
                     ("Distinct", q => q.Where(o => o.Total > 400).Select(o => o.CustomerId).Distinct()),
                 })
        {
            var size = sets(seeded.AsQueryable()).Count();
            var sized = await db.Orders.CountAsync(After(orders =>
            {
                var set = sets(orders);
                return orders.Where(_ => set.Count() == size);
            }));
            var member = After(orders =>
            {
                var set = sets(orders);
                return orders.Where(order => set.Contains(order.CustomerId));
            });
            var held = (await db.Orders.GetAllAsync(member)).Select(order => order.Id).ToHashSet();
            var expected = sets(seeded.AsQueryable()).ToHashSet();
            if (sized != seeded.Count || !held.SetEquals(seeded.Where(order => expected.Contains(order.CustomerId)).Select(order => order.Id)))
            {
                wrong.Add($"{name}: {sized} rows when the set has {size} values, {held.Count} rows in it");
            }
        }

        var dates = seeded.Select(order => order.ShippedAt).Distinct().Count();
        Assert.That(wrong, Is.Empty, string.Join("\n", wrong));
        Assert.That(await db.Orders.CountAsync(After(orders =>
        {
            var shipped = orders.Select(order => order.ShippedAt);
            return orders.Where(_ => shipped.Distinct().Count() == dates);
        })), Is.EqualTo(seeded.Count), "the rows without a value hold one value between them, as in C#");
    }

    [Test]
    public async Task The_newest_rows_label_and_converted_member_are_compared_as_what_they_stand_for()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var number = seeded[17].Number;
        foreach (var customization in new Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>[]
                 {
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderByDescending(n => n.PlacedAt).First().Stage == OrderStage.Packed),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderByDescending(n => n.PlacedAt).First().Stage != OrderStage.Packed),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderByDescending(n => n.PlacedAt).First().Stage >= OrderStage.Packed),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderByDescending(n => n.PlacedAt).First().Stage == order.Stage),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderByDescending(n => n.PlacedAt).First().Number == number),
                 })
        {
            var expected = customization(seeded.AsQueryable()).ToList();
            Assert.That(expected, Is.Not.Empty.And.Count.LessThan(seeded.Count), "the comparison tells rows apart");
            AssertSame(await db.Orders.GetAllAsync(After(customization)), expected, ordered: false);
        }
    }

    [Test]
    public async Task Two_members_stored_in_one_form_are_compared_in_the_store()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var cutoff = Start.AddHours(22);
        foreach (var customization in new Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>[]
                 {
                     orders => orders.Where(order => orders.Any(n => n.Replaces == order.Number)),
                     orders => orders.Where(order => orders.Select(n => n.Replaces).Contains(order.Number)),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).OrderBy(n => n.PlacedAt).First().Number == order.Replaces),
                     orders => orders.Where(order => orders.Any(n => n.CustomerId == order.CustomerId && n.Id != order.Id && n.OpenedAt < order.DueAt && n.OpenedAt > order.OpenedAt)),
                     orders => orders.Where(order => order.DueAt == orders.Where(n => n.CustomerId == order.CustomerId).Max(n => n.DueAt)),
                     orders => orders.Where(order => orders.Where(n => n.CustomerId == order.CustomerId).Max(n => n.DueAt) > cutoff),
                 })
        {
            var expected = customization(seeded.AsQueryable()).ToList();
            Assert.That(expected, Is.Not.Empty.And.Count.LessThan(seeded.Count), "the comparison tells rows apart");
            AssertSame(await db.Orders.GetAllAsync(After(customization)), expected, ordered: false);
        }
    }

    [Test]
    public async Task Two_members_kept_as_text_are_never_ordered_by_it()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> above =
            orders => orders.Where(order => orders.Any(n => n.CustomerId == order.CustomerId && n.Low > order.High));
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> equal = orders => orders.Where(order => orders.Any(n => n.Low == order.High));

        Assert.CatchAsync<NotSupportedException>(() => db.Orders.GetAllAsync(After(above)));
        AssertSame(await db.Orders.GetAllAsync(After(above).AllowClientEvaluation()), above(seeded.AsQueryable()), ordered: false);
        AssertSame(await db.Orders.GetAllAsync(After(equal)), equal(seeded.AsQueryable()), ordered: false);
    }

    [Test]
    public async Task The_largest_label_is_not_the_one_whose_text_comes_last()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> furthest =
            orders => orders.Where(order => order.Stage == orders.Where(n => n.CustomerId == order.CustomerId && n.Units > 1).Max(n => n.Stage));

        Assert.CatchAsync<NotSupportedException>(() => db.Orders.GetAllAsync(After(furthest)));
        AssertSame(await db.Orders.GetAllAsync(After(furthest).AllowClientEvaluation()), furthest(seeded.AsQueryable()), ordered: false);
    }

    [Test]
    public async Task A_sort_by_what_a_cast_leaves_is_never_the_columns_own()
    {
        using var db = await OpenAsync();
        var rows = Twenty().Take(6).ToList();
        foreach (var (row, total) in rows.Zip(new[] { 10.90m, 10.10m, 10.50m, 9.75m, 11.25m, 10.30m }))
        {
            row.Total = total;
        }

        await SeedAsync(db, rows);
        foreach (var sorted in new Func<QueryOptions<CustomerOrder>>[]
                 {
                     () => new QueryOptions<CustomerOrder>().OrderBy(order => (int)order.Total, NullsOrder.Last).ThenBy(order => order.PlacedAt),
                     () => new QueryOptions<CustomerOrder>().OrderBy(order => (long)(int)order.Total).ThenBy(order => order.PlacedAt),
                 })
        {
            Assert.CatchAsync<NotSupportedException>(() => db.Orders.GetAllAsync(sorted().WithAfterCustomization(orders => orders.Take(3))));
            var kept = await db.Orders.GetAllAsync(sorted().WithAfterCustomization(orders => orders.Take(3)).AllowClientEvaluation());
            Assert.That(kept.Select(order => order.Total), Is.EqualTo(new[] { 9.75m, 10.90m, 10.10m }));
        }

        var whole = await db.Orders.GetAllAsync(After(orders => orders.OrderByDescending(order => (double)order.Total).Take(2)));
        Assert.That(whole.Select(order => order.Total), Is.EqualTo(new[] { 11.25m, 10.90m }), "a cast that keeps the order runs in the store");
    }

    [Test]
    public async Task A_filter_over_a_cast_that_drops_something_never_compares_the_whole_column()
    {
        using var db = await OpenAsync();
        var rows = Twenty().Take(6).ToList();
        foreach (var (row, total) in rows.Zip(new[] { 10.90m, 10.10m, 10m, 9.75m, 11.25m, 12m }))
        {
            row.Total = total;
        }

        await SeedAsync(db, rows);
        foreach (var filter in new System.Linq.Expressions.Expression<Func<CustomerOrder, bool>>[]
                 {
                     order => (int)order.Total == 10,
                     order => (int)order.Total > 10,
                     order => (long)order.Total != 10,
                     order => !((int)order.Total == 10),
                     order => new[] { 10, 12 }.Contains((int)order.Total),
                     order => (int)order.Total == order.Units + 8,
                 })
        {
            var expected = rows.Where(filter.Compile()).Select(order => order.Total).ToList();
            List<decimal> read;
            try
            {
                read = (await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>().Where(filter).AllowClientEvaluation())).Select(order => order.Total).ToList();
            }
            catch (NotSupportedException refused)
            {
                Assert.Fail($"{filter}: {refused.Message}");
                throw;
            }

            Assert.That(read, Is.EquivalentTo(expected), filter.ToString());
        }

        // A cast over an aggregate of the whole set, and one inside a value the filter only compares with.
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> whole =
            orders => orders.Where(order => (int)orders.Max(n => n.Total) == order.Units + 8 || (int)orders.Min(n => n.Total) == order.Units + 8);
        Assert.CatchAsync<NotSupportedException>(() => db.Orders.GetAllAsync(After(whole)));
        AssertSame(await db.Orders.GetAllAsync(After(whole).AllowClientEvaluation()), whole(rows.AsQueryable()), ordered: false);
        Assert.That(whole(rows.AsQueryable()), Is.Not.Empty);

        decimal[] limits = [1.9m, 3.2m];
        var limit = 4.8m;
        foreach (var filter in new System.Linq.Expressions.Expression<Func<CustomerOrder, bool>>[]
                 {
                     order => order.Units == limits.Sum(each => (int)each),
                     order => order.Units == (int)limits.Sum(each => each),
                     order => limits.Select(each => (int)each).Contains(order.Units),
                     order => order.Units == (int)limit,
                     order => order.Total > (decimal)limits.Max(each => (double)each) + 8,
                 })
        {
            var expected = rows.Where(filter.Compile()).Select(order => order.Total).ToList();
            Assert.That(expected, Is.Not.Empty, filter.ToString());
            Assert.That((await db.Orders.GetAllAsync(new QueryOptions<CustomerOrder>().Where(filter))).Select(order => order.Total),
                Is.EquivalentTo(expected), filter.ToString());
        }
    }

    [Test]
    public async Task A_group_projects_its_sum_cast_as_the_cast_leaves_it_and_never_groups_by_the_whole_column()
    {
        using var db = await OpenAsync();
        var rows = Twenty().Take(6).ToList();
        foreach (var (row, total) in rows.Zip(new[] { 10.90m, 10.10m, 10.50m, 9.75m, 11.25m, 10.30m }))
        {
            row.Total = total;
            row.Status = total > 10.4m ? "a" : "b";
        }

        await SeedAsync(db, rows);
        var grouped = (IGroupedReadRepository<CustomerOrder>)db.Orders;

        var cast = await grouped.GroupByAsync(order => order.Status,
            orders => new { orders.Key, Sum = (int)orders.Sum(order => order.Total), Average = (long)orders.Average(order => order.Total), Whole = (double)orders.Max(order => order.Total), Exact = (decimal)(int)orders.Sum(order => order.Total) });

        Assert.That(cast, Is.EquivalentTo(rows.GroupBy(order => order.Status)
            .Select(orders => new { orders.Key, Sum = (int)orders.Sum(order => order.Total), Average = (long)orders.Average(order => order.Total), Whole = (double)orders.Max(order => order.Total), Exact = (decimal)(int)orders.Sum(order => order.Total) })));
        Assert.CatchAsync<NotSupportedException>(() => grouped.GroupByAsync(order => (int)order.Total, orders => new { orders.Key, Count = orders.Count() }));
        Assert.CatchAsync<NotSupportedException>(() => grouped.GroupByAsync(order => order.Status, orders => new { orders.Key, Sum = orders.Sum(order => (int)order.Total) }));
        Assert.CatchAsync<NotSupportedException>(() => grouped.GroupByAsync(order => order.Status, orders => new { orders.Key }, orders => (int)orders.Max(order => order.Total) == 10));
    }

    [Test]
    public async Task An_aggregate_of_a_column_cast_to_a_number_that_holds_it_runs_in_the_store()
    {
        using var db = await OpenAsync();
        foreach (var (price, quantity) in new[] { (2.25m, 2_000_000_000), (10.5m, 2_000_000_000), (0.75m, 4) })
        {
            await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Quantity = quantity, Bonus = quantity, Price = price });
        }

        // A sum skips a null, cast or not, as SQL does.
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Quantity = 0, Bonus = null, Price = 0m });
        await db.CommitAsync();
        var aggregates = (IAggregateReadRepository<PricedLine>)db.Lines;

        Assert.That(await db.Lines.SumAsync(line => (double)line.Price), Is.EqualTo(13.5d).Within(1e-9));
        Assert.That(await db.Lines.SumAsync(line => (float)line.Price), Is.EqualTo(13.5f).Within(1e-4f));
        Assert.That(await aggregates.AverageAsync(line => (double)line.Price), Is.EqualTo(3.375d).Within(1e-9));
        Assert.That(await aggregates.MaxAsync(line => (double)line.Price), Is.EqualTo(10.5d));
        Assert.That(await aggregates.MinAsync(line => (float)line.Price), Is.EqualTo(0f));
        Assert.That(await db.Lines.SumAsync(line => (long)line.Bonus!), Is.EqualTo(4_000_000_004L));
        Assert.That(await db.Lines.SumAsync(line => (long?)line.Bonus), Is.EqualTo(4_000_000_004L));
        Assert.That(await db.Lines.SumAsync(line => (long)line.Bonus! * 2), Is.EqualTo(8_000_000_008L));
        Assert.That(await aggregates.MaxAsync(line => (int)line.Bonus! - line.Packs), Is.EqualTo(1_999_999_999));
        Assert.That(await aggregates.MaxAsync(line => line.Bonus!.Value - line.Packs), Is.EqualTo(1_999_999_999));
        Assert.That(await db.Lines.SumAsync(line => (decimal)line.Quantity), Is.EqualTo(4_000_000_004m));
        Assert.That(await db.Lines.SumAsync(line => (double)line.Price * line.Quantity), Is.EqualTo(25_500_000_003d).Within(1e-3));
        Assert.That(await db.Lines.SumAsync(line => (double)line.Price / line.Packs), Is.EqualTo(13.5d).Within(1e-9));
        Assert.CatchAsync<NotSupportedException>(() => aggregates.MaxAsync(line => (int)line.Price));
        Assert.CatchAsync<NotSupportedException>(() => aggregates.MaxAsync(line => (long)(int)line.Price));
    }

    [Test]
    public async Task A_sum_of_floats_is_added_in_double_as_CSharp_adds_it()
    {
        using var db = await OpenAsync();
        foreach (var price in new[] { 16_777_216m, 1m, 1m })
        {
            await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Price = price, Quantity = (int)price, Packs = 1, Weight = (float)price });
        }

        await db.CommitAsync();

        Assert.That(await db.Lines.SumAsync(line => (float)line.Price * line.Packs), Is.EqualTo(16_777_218f));
        Assert.That(await db.Lines.SumAsync(line => (float)line.Price), Is.EqualTo(16_777_218f));
        Assert.That(await db.Lines.SumAsync(line => line.Weight), Is.EqualTo(16_777_218f));
        Assert.That(await db.Lines.SumAsync(line => line.Weight * line.Packs), Is.EqualTo(16_777_218f));
        Assert.That((await db.Lines.GetAllAsync(new QueryOptions<PricedLine>()
            .WithAfterCustomization(lines => lines.Where(line => lines.Sum(n => n.Weight) > 16_777_217f && line.Price > 1)))).Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task TakeWhile_and_SkipWhile_may_test_a_relation_or_the_set()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        await SeedCardsAsync(db, seeded);
        foreach (var customization in new Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>[]
                 {
                     orders => orders.OrderBy(order => order.PlacedAt).TakeWhile(order => order.Customer!.Name != "card-b"),
                     orders => orders.OrderBy(order => order.Customer!.Name).ThenBy(order => order.PlacedAt).SkipWhile(order => order.Customer!.Name != "card-b"),
                     orders => orders.OrderBy(order => order.PlacedAt).SkipWhile(order => !orders.Any(n => n.CustomerId == order.CustomerId && n.PlacedAt < order.PlacedAt)),
                     orders => orders.OrderBy(order => order.PlacedAt).TakeWhile(order => orders.Count(n => n.CustomerId == order.CustomerId && n.PlacedAt < order.PlacedAt) < 2).Take(9),
                 })
        {
            var options = After(customization);
            AssertSame(await db.Orders.GetAllAsync(options), customization(seeded.AsQueryable()), ordered: true);
            Assert.That(Explain(db, options).ClientEvaluation, Is.False);
        }
    }

    [Test]
    public async Task A_negated_comparison_keeps_the_rows_without_a_value()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        var cutoff = Start.AddDays(20);
        foreach (var customization in new Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>[]
                 {
                     orders => orders.Where(order => orders.Any(n => n.CustomerId == order.CustomerId && n.Id != order.Id && !(n.ShippedAt > order.ShippedAt))),
                     orders => orders.Where(order => !orders.Any(n => n.CustomerId == order.CustomerId && !(n.ShippedAt <= order.ShippedAt))),
                     orders => orders.Where(order => !(orders.Where(n => n.Id == order.Id).Max(n => n.ShippedAt) > cutoff)),
                     orders => orders.Where(order => !(orders.Where(n => n.Id == order.Id).Max(n => n.Total) > order.Total)),
                 })
        {
            AssertSame(await db.Orders.GetAllAsync(After(customization)), customization(seeded.AsQueryable()), ordered: false);
        }
    }

    [Test]
    public async Task Rows_that_tie_are_kept_by_their_key()
    {
        using var db = await OpenAsync();
        var rows = Twenty();
        // Stored in an order of their own, so what the engine happens to read first says nothing.
        await SeedAsync(db, rows.OrderBy(order => (order.Id.GetHashCode(), order.Total)).ToList());
        var wrong = new List<string>();
        foreach (var (name, customization) in new (string, Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>>)[]
                 {
                     ("Take", q => q.OrderBy(o => o.Status).Take(4)),
                     ("Skip", q => q.OrderByDescending(o => o.Status).Skip(3).Take(4)),
                     ("TakeLast", q => q.OrderBy(o => o.Status).TakeLast(5)),
                     ("SkipLast", q => q.OrderBy(o => o.Status).SkipLast(5)),
                     ("Reverse", q => q.OrderBy(o => o.Status).Reverse().Take(5)),
                     ("code", q => q.OrderBy(o => o.Status).SkipWhile((_, index) => index < 0).Take(4)),
                 })
        {
            var kept = (await db.Orders.GetAllAsync(After(customization).AllowClientEvaluation())).Select(order => order.Id).ToHashSet();
            if (!kept.SetEquals(customization(rows.AsQueryable()).Select(order => order.Id)))
            {
                wrong.Add(name);
            }
        }

        Assert.That(wrong, Is.Empty, "a page is cut the same way on every read");
    }

    [Test]
    public async Task A_computation_is_made_in_the_type_CSharp_makes_it_in()
    {
        using var db = await OpenAsync();
        var seeded = await SeedAsync(db);
        foreach (var (quantity, packs) in new[] { (1, 2), (3, 4), (100_000, 100_000) })
        {
            await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Quantity = quantity, Packs = packs, Price = 1m });
        }

        await db.CommitAsync();
        var aggregates = (IAggregateReadRepository<PricedLine>)db.Lines;

        Assert.That(await db.Lines.SumAsync(line => (decimal)line.Quantity / line.Packs), Is.EqualTo(2.25m));
        Assert.That(await db.Lines.SumAsync(line => 1m / line.Packs), Is.EqualTo(0.75001m), "a constant is divided to its last digit");
        Assert.That(await db.Lines.SumAsync(line => (double)line.Quantity / line.Packs), Is.EqualTo(2.25d).Within(1e-9));
        Assert.That(await db.Lines.SumAsync(line => (long)line.Quantity * line.Packs), Is.EqualTo(10_000_000_014L));
        Assert.That(await aggregates.MaxAsync(line => (long)line.Quantity * line.Packs), Is.EqualTo(10_000_000_000L));
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Quantity = 2_000_000_000, Price = 2.5m });
        await db.Lines.AddAsync(new PricedLine { Id = Guid.NewGuid(), Quantity = 2_000_000_000, Price = 2.5m });
        await db.CommitAsync();
        Assert.That(await db.Lines.SumAsync(line => (long)line.Quantity), Is.EqualTo(4_000_100_004L), "no int holds the sum");
        Assert.CatchAsync<NotSupportedException>(() => db.Lines.SumAsync(line => (int)line.Price), "C# drops the cents of each row");
        Assert.That(await db.Lines.SumAsync(line => (int)line.Price, new QueryOptions<PricedLine>().AllowClientEvaluation()), Is.EqualTo(7));
        Func<IQueryable<CustomerOrder>, IQueryable<CustomerOrder>> busy =
            orders => orders.Where(order => order.Units >= orders.Average(n => (double)n.Units));
        AssertSame(await db.Orders.GetAllAsync(After(busy)), busy(seeded.AsQueryable()), ordered: false);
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
