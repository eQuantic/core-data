using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.ComputedFilters.Contract;

/// <summary>
///     A filter that computes runs in the database, and answers as C# does, on every relational engine. No read here allows
///     client evaluation, so one that the store does not run whole fails.
/// </summary>
public abstract partial class ComputedFilterContract
{
    private Func<IServiceScope>? _shared;
    private Func<IServiceScope>? _declared;

    /// <summary>Opens a database of the engine under test with the given services; the contract's tables are created in it.</summary>
    protected abstract Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register);

    protected async Task<Func<IServiceScope>> SeededAsync(Action<IServiceCollection>? configure = null, Action<RelationalEntityBuilder<Shipment>>? declare = null,
        Action<RelationalEntityBuilder<Carrier>>? related = null)
    {
        var newScope = await NewDatabaseAsync(services =>
        {
            services.AddRelationalModel(model => model
                .Entity<Shipment>(shipment =>
                {
                    shipment.Table("shipments");
                    declare?.Invoke(shipment);
                })
                .Entity<Carrier>(carrier =>
                {
                    carrier.Table("carriers");
                    related?.Invoke(carrier);
                })
                .Entity<Leg>(leg => leg.Table("legs")));
            configure?.Invoke(services);
        });

        using var scope = newScope();
        var builder = new MigrationBuilder();
        builder.For<Shipment>(shipment => shipment.EnsureCollection());
        builder.For<Carrier>(carrier => carrier.EnsureCollection());
        builder.For<Leg>(leg => leg.EnsureCollection());
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Carrier, string>>().AddRangeAsync(ComputedFilterShapes.Carriers());
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Leg, string>>().AddRangeAsync(ComputedFilterShapes.Legs());
        await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Rows());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return newScope;
    }

    /// <summary>The database the reads share, which no test writes to.</summary>
    protected async Task<IServiceScope> ReadingAsync() => (_shared ??= await SeededAsync())();

    protected static IAsyncRepository<Shipment, string> Shipments(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shipment, string>>();

    /// <summary>The rows in memory, each with its carrier and its legs.</summary>
    protected static List<Shipment> InMemory() => ComputedFilterShapes.Related();

    /// <summary>What the engine under test is known not to compute as C# does, by the shape's name; each is refused.</summary>
    protected virtual IReadOnlySet<string> Refused => new HashSet<string>();

    /// <summary>Whether what is computed again from a float past the largest one is infinite still, as C#'s is.</summary>
    protected virtual bool KeepsInfinity => true;

    // ---------------------------------------------------------------- reads

    /// <summary>Every shape.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
    [
        .. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(),
        .. ComputedFilterShapes.Dated(), .. ComputedFilterShapes.AcrossAReference(),
    ];

    [TestCaseSource(nameof(Shapes))]
    public async Task A_computed_filter_answers_as_LINQ_to_Objects_does(ComputedCase computed)
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        Assert.That(rows.Count(computed.InMemory), Is.InRange(1, rows.Count - 1), "a shape that no row, or every row, passes proves nothing");

        foreach (var filter in new[] { computed, computed.Negated() })
        {
            if (Refused.Contains(computed.Text))
            {
                Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(filter.Filter));
                continue;
            }

            var found = await Shipments(scope).GetFilteredAsync(filter.Filter);
            Assert.That(ComputedFilterShapes.Difference(filter.Text, found.Select(row => row.Id), rows.Where(filter.InMemory)), Is.Null);
        }
    }

    [Test]
    public async Task A_double_no_float_has_is_compared_as_the_float_C_sharp_casts_it_to()
    {
        using var scope = (await SeededAsync())();
        await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Extremes());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.Multiple(async () =>
        {
            foreach (var filter in ComputedFilterShapes.AskedOfExtremes())
            {
                var found = (await Shipments(scope).GetFilteredAsync(filter)).Where(row => row.Code == "extreme").Select(row => row.Id);
                Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found, ComputedFilterShapes.Extremes().Where(filter.Compile())), Is.Null);
            }
        });
    }

    /// <summary>Each step of a chain is rounded, which writes it more than once: a statement that grew by as much each time would not run.</summary>
    [Test]
    public async Task A_long_chain_of_floats_is_rounded_at_each_step_as_CSharp_does()
    {
        using var scope = (await SeededAsync())();
        await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Extremes());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => ((((((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 0.1f) * 0.9f) == ((((((((2.9f * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 0.1f) * 0.9f)),
                     x => ((((((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 0.1f) * 0.9f) > 3f,
                 })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var found = (await Shipments(scope).GetFilteredAsync(filter)).Where(row => row.Code == "extreme").Select(row => row.Id);
            var expected = ComputedFilterShapes.Extremes().Where(filter.Compile()).ToList();

            Assert.That(expected, Is.Not.Empty);
            Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found, expected), Is.Null);
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
        }

        // An aggregate takes no subquery on every engine.
        Expression<Func<Shipment, float>> chain = x => (((((((((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 1f) * 0.9f) - 0.25f) * 1.2f) + 3f) * 0.3f;
        var seeded = new QueryOptions<Shipment>().Where(x => x.Code != "extreme");
        Assert.That(await Shipments(scope).SumAsync(chain, seeded), Is.EqualTo(InMemory().Sum(chain.Compile())).Within(0.01f));
        Assert.That(await ((IAggregateReadRepository<Shipment>)Shipments(scope)).MaxAsync(chain, seeded), Is.EqualTo(InMemory().Max(chain.Compile())));
        // A row past the largest float fails no other.
        var greatest = await ((IAggregateReadRepository<Shipment>)Shipments(scope)).MaxAsync(chain);
        Assert.That(KeepsInfinity ? float.IsPositiveInfinity(greatest) : greatest > 1e38f, $"{greatest}");
        var most = InMemory().Max(chain.Compile());
        Assert.That((await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(rows => rows.Where(row =>
            row.Code != "extreme" && rows.Where(other => other.Code != "extreme").Max(x => (((((((((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 1f) * 0.9f) - 0.25f) * 1.2f) + 3f) * 0.3f) == most)))).Count(), Is.EqualTo(InMemory().Count));
    }

    /// <summary>The largest double is a limit an application writes for none, and no infinity.</summary>
    [Test]
    public async Task A_double_is_compared_with_an_infinity_the_store_may_not_have()
    {
        using var scope = (await SeededAsync())();
        var (most, least, few) = (ComputedFilterShapes.Rows()[0], ComputedFilterShapes.Rows()[0], ComputedFilterShapes.Rows()[0]);
        (most.Id, most.Weight, most.Volume) = ("most", double.MaxValue, double.MaxValue);
        (least.Id, least.Weight, least.Volume) = ("least", double.MinValue, double.MinValue);
        (few.Id, few.Volume) = ("few", null);
        await Shipments(scope).AddRangeAsync([most, least, few]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var rows = InMemory().Concat([most, least, few]).ToList();
        foreach (var bound in new[] { double.PositiveInfinity, double.NegativeInfinity })
        {
            foreach (var filter in new Expression<Func<Shipment, bool>>[]
                     {
                         x => x.Weight < bound, x => x.Weight <= bound, x => x.Weight > bound, x => x.Weight >= bound, x => x.Weight == bound, x => x.Weight != bound,
                         x => x.Volume < bound, x => x.Volume <= bound, x => x.Volume > bound, x => x.Volume >= bound, x => x.Volume == bound, x => x.Volume != bound,
                         x => !(x.Volume < bound), x => !(x.Volume >= bound), x => !(x.Weight == bound),
                     })
            {
                var found = (await Shipments(scope).GetFilteredAsync(filter)).Select(row => row.Id);

                Assert.That(found, Is.EquivalentTo(rows.Where(filter.Compile()).Select(row => row.Id)), $"{filter}, {bound}");
            }
        }

        var all = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(set => set.Where(row => set.Max(other => other.Weight) < double.PositiveInfinity)));
        Assert.That(all.Count(), Is.EqualTo(rows.Count));
        Assert.That(await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(set => set.Where(row => set.Max(other => other.Weight) == double.PositiveInfinity))), Is.Empty);
    }

    /// <summary>Nor does a check, whose values are written in it.</summary>
    [Test]
    public async Task A_rule_over_a_double_cast_to_a_float_is_created_and_held()
    {
        double? most = 2.9;
        using var scope = (await SeededAsync(declare: shipment => shipment
            .Check("ck_shipments_number", x => (float)x.Weight >= float.NegativeInfinity && (float)x.Weight <= float.PositiveInfinity)
            .Check("ck_shipments_chain", x => (((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f < 1000f)
            .Check("ck_shipments_most", x => x.Quantity != 77 || !((float)x.Weight > most))))();

        foreach (var (quantity, weight, rule) in new[] { (1, 5000, "ck_shipments_chain"), (77, 2.9, "ck_shipments_most") })
        {
            var refused = ComputedFilterShapes.Rows()[0];
            (refused.Id, refused.Quantity, refused.Weight) = ("refused", quantity, weight);
            using var other = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>().CreateScope();
            await Shipments(other).AddAsync(refused);
            var refusal = Assert.CatchAsync(() => other.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(), rule);

            Assert.That(refusal!.ToString(), Does.Contain(rule));
        }
    }

    /// <summary>What the queried set answers is cast as a member is.</summary>
    [Test]
    public async Task A_double_of_the_queried_set_cast_to_a_float_is_compared_as_CSharp_casts_it()
    {
        using var scope = await ReadingAsync();
        foreach (var customization in new Func<IQueryable<Shipment>, IQueryable<Shipment>>[]
                 {
                     rows => rows.Where(row => (float)rows.Where(other => other.Weight < 10).Max(other => other.Weight) == 2.9f),
                     rows => rows.Where(row => (float)rows.Where(other => other.Weight < 10).Max(other => other.Weight) > 2.9),
                     rows => rows.Where(row => !((float)rows.Where(other => other.Weight < 10).Max(other => other.Weight) != 2.9f)),
                     rows => rows.Where(row => (float?)rows.Max(other => other.Weight) != null && (float?)rows.Where(other => other.Code == "none").Max(other => other.Volume) == null),
                     rows => rows.Where(row => (float)rows.Max(other => other.Weight) <= float.PositiveInfinity && (float)rows.Max(other => other.Weight) > float.NegativeInfinity),
                     rows => rows.Where(row => (float)rows.Max(other => other.Weight) != float.PositiveInfinity && (float?)rows.Max(other => other.Volume) < float.PositiveInfinity),
                 })
        {
            var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(customization));
            Assert.That(found.Count(), Is.EqualTo(InMemory().Count));
        }

        Assert.That(await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(
            rows => rows.Where(row => (float)rows.Where(other => other.Weight < 10).Max(other => other.Weight) != 2.9f))), Is.Empty);
    }

    /// <summary>What a converter writes orders in its own way: a cast of it is no range of the column, and is refused rather than answered wrong.</summary>
    [Test]
    public async Task A_double_a_converter_writes_is_not_cast_as_if_the_column_held_it()
    {
        using var scope = (await SeededAsync(declare: shipment => shipment.Converts(x => x.Weight, weight => -weight, held => -held)))();
        Expression<Func<Shipment, bool>> filter = x => (float)x.Weight > 2f;

        Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(filter));
        var found = await Shipments(scope).GetFilteredAsync(filter, new QueryOptions<Shipment>().AllowClientEvaluation());

        var expected = InMemory().Where(filter.Compile()).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThan(InMemory().Count));
        Assert.That(ComputedFilterShapes.Difference("a cast of a converted double", found.Select(row => row.Id), expected), Is.Null);
    }

    /// <summary>A server that writes a float as a text of six digits has it read as another one.</summary>
    [Test]
    public async Task A_float_is_read_as_it_was_written()
    {
        using var scope = await ReadingAsync();
        var (rows, written) = (InMemory(), InMemory().ToDictionary(row => row.Id));

        foreach (var row in await Shipments(scope).GetAllAsync())
        {
            Assert.That((row.Draft, row.Keel), Is.EqualTo((written[row.Id].Draft, written[row.Id].Keel)), $"{row.Id}, whole");
        }

        foreach (var row in await Shipments(scope).GetMappedAsync(x => new { x.Id, x.Draft, Deep = x.Keel }))
        {
            Assert.That((row.Draft, row.Deep), Is.EqualTo((written[row.Id].Draft, written[row.Id].Keel)), $"{row.Id}, mapped");
        }

        var one = await Shipments(scope).GetAsync(rows[4].Id);
        Assert.That(one!.Draft, Is.EqualTo(1f / 3), "by its key");
        Assert.That((await Shipments(scope).GetMappedAsync(x => x.Draft)).Distinct().Order(), Is.EqualTo(rows.Select(row => row.Draft).Distinct().Order()), "alone");
        Assert.That((await Shipments(scope).GetPagedAsync(new PageRequest(1, 200), new QueryOptions<Shipment>().OrderBy(x => x.Id))).Items.Select(row => row.Draft), Is.EqualTo(rows.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row => row.Draft)), "in a page");

        // Not a digit less for what the store works out of them.
        var (repository, third) = (Shipments(scope), 1f / 3);
        var thirds = new QueryOptions<Shipment>().Where(x => x.Draft == third);
        var aggregates = (IAggregateReadRepository<Shipment>)repository;
        Assert.That(await aggregates.MaxAsync(x => x.Draft, thirds), Is.EqualTo(third), "the largest");
        Assert.That(await aggregates.MinAsync(x => x.Draft * 1f, thirds), Is.EqualTo(third), "the smallest of what is computed");
        Assert.That(await repository.SumAsync(x => x.Draft, new QueryOptions<Shipment>().Where(x => x.Id == rows[4].Id)), Is.EqualTo(third), "a sum");
        Assert.That(await repository.SumAsync(x => x.Draft * 1f, new QueryOptions<Shipment>().Where(x => x.Id == rows[4].Id)), Is.EqualTo(third), "a sum of what is computed");
        Assert.That(await ((IDistinctReadRepository<Shipment>)repository).GetDistinctAsync(x => x.Draft, options: thirds), Is.EqualTo(new[] { third }), "distinct");
        var grouped = await ((IGroupedReadRepository<Shipment>)repository).GroupByAsync(x => x.Draft, g => new { g.Key, Most = g.Max(x => x.Draft), Count = g.Count() }, g => g.Max(x => x.Draft) == third);
        Assert.That(grouped.Select(group => (group.Key, group.Most, group.Count)), Is.EqualTo(new[] { (third, third, rows.Count(row => row.Draft == third)) }), "in a group");

        var unions = (IUnionQueryRunner)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var joined = await unions.UnionAsync(UnionQuery.All(
            Union.Of<Shipment>().Where(x => x.Draft == third).Select(x => new Tolled { Toll = x.Draft }), Union.Of<Carrier>().Select(x => new Tolled { Toll = x.Toll })).OrderBy(row => row.Toll));
        Assert.That(joined.Select(row => row.Toll).Distinct(), Is.EqualTo(new[] { third }), "in a union");
    }

    private sealed class Tolled
    {
        public float Toll { get; set; }
    }

    [Test]
    public async Task A_float_of_a_related_row_is_read_as_it_was_written()
    {
        using var scope = await ReadingAsync();
        var (third, large) = (1f / 3, 16_777_215f);

        var included = (await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(nameof(Shipment.Carrier), nameof(Shipment.Legs)))).ToList();
        Assert.That(included.Where(row => row.Carrier is not null).Select(row => row.Carrier!.Toll).Distinct(), Is.EqualTo(new[] { third }), "a reference");
        Assert.That(included.SelectMany(row => row.Legs ?? []).Select(leg => leg.Toll).Distinct(), Is.EqualTo(new[] { large }), "a list");
        var shaped = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.OrderBy(leg => leg.Id).Take(1)));
        Assert.That(shaped.SelectMany(row => row.Legs ?? []).Select(leg => leg.Toll).Distinct(), Is.EqualTo(new[] { large }), "the first of a list");
        Assert.That((await Shipments(scope).GetMappedAsync(x => new { x.CarrierId, x.Carrier!.Toll })).Where(row => row.CarrierId != null).Select(row => row.Toll).Distinct(), Is.EqualTo(new[] { third }), "mapped");
    }

    [Test]
    public async Task A_float_a_write_answers_with_is_the_one_written()
    {
        using var scope = (await SeededAsync())();
        var (repository, third) = (Shipments(scope), 1f / 3);
        var row = InMemory()[0];

        var kept = await ((IUpsertRepository<Shipment, string>)repository).UpsertAsync(new Shipment { Id = "new", Code = "n", Draft = third, Keel = 16_777_215f });
        Assert.That((kept.Draft, kept.Keel), Is.EqualTo((third, 16_777_215f)), "an upsert");
        var updated = await ((IReturningUpdateRepository<Shipment, string>)repository).UpdateAndGetAsync(x => x.Id == row.Id, x => new Shipment { Draft = x.Draft * 3f, Keel = third });
        Assert.That(updated.Select(each => (each.Draft, each.Keel)), Is.EqualTo(new[] { (row.Draft * 3f, (float?)third) }), "an update");

        // What is read is saved again as it was.
        var read = await repository.GetAsync("new");
        await repository.ModifyAsync(read!);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.That(await repository.CountAsync(new QueryOptions<Shipment>().Where(x => x.Id == "new" && x.Draft == third && x.Keel == 16_777_215f)), Is.EqualTo(1), "saved again");
    }

    /// <summary>With the machine in UTC, where CI once ran, a date of its own zone is any other one.</summary>
    [Test]
    public async Task A_date_beside_a_computed_one_is_what_it_is_beside_the_column_itself([Values] DateTimeKind kind, [Values] bool declared)
    {
        using var scope = declared
            ? (_declared ??= await SeededAsync(declare: shipment => shipment.DateStorage(x => x.PlacedAt, withoutZone: true, precision: 3).DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)))()
            : await ReadingAsync();
        foreach (var (text, computed, plain) in ComputedFilterShapes.BesideAValue(kind))
        {
            var expected = (await Shipments(scope).GetFilteredAsync(plain)).ToList();
            Assert.That(expected, Has.Count.InRange(1, InMemory().Count - 1), $"{text}: what no row, or every row, passes proves nothing");
            Assert.That(ComputedFilterShapes.Difference(text, (await Shipments(scope).GetFilteredAsync(computed)).Select(row => row.Id), expected), Is.Null);
        }
    }

    [Test]
    public async Task A_comparison_between_a_declared_date_and_a_plain_one_is_the_same_from_either_side([Values] DateTimeKind kind)
    {
        using var scope = (await SeededAsync(declare: shipment => shipment.DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)))();
        var value = new DateTime(2026, 3, 8, 1, 30, 0, kind);

        // In each part the value is what it is beside the column it is compared with there.
        var expected = (await Shipments(scope).GetFilteredAsync(x => (x.ShippedAt != null && x.ShippedAt > x.PlacedAt) || (x.ShippedAt == null && x.PlacedAt < value))).ToList();
        var found = await Shipments(scope).GetFilteredAsync(x => (x.ShippedAt ?? value) > x.PlacedAt);
        var swapped = await Shipments(scope).GetFilteredAsync(x => x.PlacedAt < (x.ShippedAt ?? value));

        Assert.That(expected, Has.Count.InRange(1, InMemory().Count - 1));
        Assert.That(ComputedFilterShapes.Difference("a default beside a plain column", found.Select(row => row.Id), expected), Is.Null);
        Assert.That(ComputedFilterShapes.Difference("the sides swapped", swapped.Select(row => row.Id), expected), Is.Null);

        // And so it is beside a choice between the two.
        var plain = (await Shipments(scope).GetFilteredAsync(x => (x.ShippedAt != null && x.ShippedAt >= value) || (x.ShippedAt == null && x.PlacedAt >= value))).ToList();
        var chosen = await Shipments(scope).GetFilteredAsync(x => value <= (x.ShippedAt ?? x.PlacedAt));

        Assert.That(plain, Has.Count.InRange(1, InMemory().Count - 1));
        Assert.That(ComputedFilterShapes.Difference("a choice between the two", chosen.Select(row => row.Id), plain), Is.Null);
    }

    /// <summary>A converter is handed the application's own date, whatever the other side of the choice is compared with.</summary>
    [Test]
    public async Task A_choice_between_a_declared_date_and_one_a_converter_writes_compares_each_as_its_column_is([Values] DateTimeKind kind)
    {
        const string clock = "yyyy-MM-dd HH:mm:ss";
        var handed = new HashSet<DateTimeKind>();
        using var scope = (await SeededAsync(declare: shipment => shipment
            .DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)
            .Converts(x => x.ReturnedAt, at => at == null || handed.Add(at.Value.Kind) && false ? null : at.Value.ToString(clock, System.Globalization.CultureInfo.InvariantCulture),
                text => text == null ? null : (DateTime?)DateTime.ParseExact(text, clock, System.Globalization.CultureInfo.InvariantCulture))))();
        var value = DateTime.SpecifyKind(InMemory().First(row => row is { ShippedAt: null, ReturnedAt: not null }).ReturnedAt!.Value, kind);

        var expected = (await Shipments(scope).GetFilteredAsync(x => x.ShippedAt == value || (x.ShippedAt == null && x.ReturnedAt == value))).ToList();
        handed.Clear();
        var found = await Shipments(scope).GetFilteredAsync(x => (x.ShippedAt ?? x.ReturnedAt) == value);

        Assert.That(handed, Is.EqualTo(new[] { kind }));
        Assert.That(expected.Any(row => row.ShippedAt is null), Is.True);
        Assert.That(ComputedFilterShapes.Difference("a choice of two columns", found.Select(row => row.Id), expected), Is.Null);

        // Two dates of the application's are two moments there, and the row that has neither column is asked of them.
        var now = kind == DateTimeKind.Local ? DateTime.Now : DateTime.SpecifyKind(DateTime.UtcNow, kind);
        var (lately, soon) = (DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        var neither = InMemory().Where(row => row is { ShippedAt: null, ReturnedAt: null }).Select(row => row.Id).ToList();
        var due = await Shipments(scope).GetFilteredAsync(x => x.ShippedAt == null && x.ReturnedAt == null
            && (x.ShippedAt ?? x.ReturnedAt ?? now) >= lately && (x.ShippedAt ?? x.ReturnedAt ?? now) <= soon);

        Assert.That(neither, Is.Not.Empty);
        Assert.That(due.Select(row => row.Id), Is.EquivalentTo(neither));
    }

    /// <summary>A rule of the table has its dates written in it, with no parameter for the store to tell their type by.</summary>
    [Test]
    public async Task A_rule_over_a_choice_between_a_declared_date_and_a_plain_one_is_created_and_held([Values] DateTimeKind kind)
    {
        var since = new DateTime(2000, 1, 1, 0, 0, 0, kind);
        using var scope = (await SeededAsync(declare: shipment => shipment
            .DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)
            .Check("ck_shipments_since", x => (x.ShippedAt ?? x.PlacedAt) >= since)
            .Check("ck_shipments_packed", x => (x.Packs > 1000 ? x.ShippedAt : x.PlacedAt) >= since)))();
        var (before, after) = (new DateTime(1999, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        // No packs are not more than a thousand: the row is held to the date of the other side, as C# holds it.
        foreach (var (packs, shipped, rule) in new (int?, DateTime?, string)[] { (2000, null, "ck_shipments_since"), (null, after, "ck_shipments_packed") })
        {
            var early = ComputedFilterShapes.Rows()[0];
            (early.Id, early.Packs, early.ShippedAt, early.PlacedAt) = ("early", packs, shipped, before);
            using var other = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>().CreateScope();
            await Shipments(other).AddAsync(early);
            var refusal = Assert.CatchAsync(() => other.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(), rule);

            Assert.That(refusal!.ToString(), Does.Contain(rule));
        }
    }

    /// <summary>MySQL and SQL Server have no NaN, and refuse it as a parameter: no row of theirs is one.</summary>
    [Test]
    public async Task A_list_with_a_float_that_is_no_number_is_asked_for_the_others()
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => new[] { 2.5, double.NaN }.Contains(x.Draft), x => !new[] { 0.1f, float.NaN }.Contains(x.Draft), x => new float?[] { 0.7f, float.PositiveInfinity, null }.Contains(x.Keel),
                     x => new[] { 2.5f, float.NaN }.Contains(x.Draft * 1f), x => new[] { double.NaN, rows[0].Weight }.Contains(x.Weight),
                 })
        {
            var expected = rows.Where(filter.Compile()).Select(row => row.Id).ToList();
            Assert.That(expected, Has.Count.InRange(1, rows.Count - 1), $"{filter}: what no row, or every row, passes proves nothing");
            Assert.That((await Shipments(scope).GetFilteredAsync(filter)).Select(row => row.Id), Is.EquivalentTo(expected), filter.ToString());
        }

        Assert.That(await Shipments(scope).CountAsync(new QueryOptions<Shipment>().Where(x => new[] { float.NaN }.Contains(x.Draft))), Is.Zero);
    }

    /// <summary>A rule has its number written in it, where a server may read <c>0.1</c> as a decimal, and <c>1E-05</c> as a double.</summary>
    [Test]
    public async Task A_rule_over_a_float_holds_a_row_as_it_is_written()
    {
        using var scope = (await SeededAsync(declare: shipment => shipment
            .Check("ck_shipments_light", x => x.Code != "light" || x.Keel <= 0.1f)
            .Check("ck_shipments_small", x => x.Code != "light" || x.Draft == 0.00001f)
            .Check("ck_shipments_folded", x => x.Code != "light" || x.Keel * 0.7f == 0.1f * 0.7f || x.Keel == 0.2f)))();

        Assert.That(await RefusalAsync(0.00001f, 0.1f), Is.Null, "a row that keeps them all");
        Assert.That(await RefusalAsync(0.00001f, 0.2f), Does.Contain("ck_shipments_light"));
        Assert.That(await RefusalAsync(0.00002f, 0.1f), Does.Contain("ck_shipments_small"));
        Assert.That(await RefusalAsync(0.00001f, 0.05f), Does.Contain("ck_shipments_folded"));

        async Task<string?> RefusalAsync(float draft, float keel)
        {
            var light = ComputedFilterShapes.Rows()[0];
            (light.Id, light.Code, light.Draft, light.Keel) = ($"light{draft}{keel}", "light", draft, keel);
            using var other = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>().CreateScope();
            await Shipments(other).AddAsync(light);
            try
            {
                await other.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
                return null;
            }
            catch (Exception refusal)
            {
                return refusal.ToString();
            }
        }
    }

    /// <summary>SQL Server takes 2100 parameters in a statement: each side of the choice is asked for the list once.</summary>
    [Test]
    public async Task A_long_list_of_dates_beside_a_choice_between_a_declared_date_and_a_plain_one_is_one_a_statement_takes([Values] DateTimeKind kind)
    {
        using var scope = (await SeededAsync(declare: shipment => shipment.DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)))();
        // Each by its clock and as the moment it is, since a local date is one of them beside the first column and may be the other beside the second.
        var held = InMemory().Where((_, index) => index % 3 == 0).Select(row => DateTime.SpecifyKind(row.ShippedAt ?? row.PlacedAt, DateTimeKind.Utc)).ToList();
        var dates = held.Concat(held.Select(date => date.ToLocalTime())).Select(date => DateTime.SpecifyKind(date, kind)).Distinct().ToList();
        var many = dates.Concat(Enumerable.Range(1, 1000 - dates.Count).Select(day => new DateTime(1900, 1, 1, 0, 0, 0, kind).AddDays(day))).ToArray();

        var expected = (await Shipments(scope).GetFilteredAsync(x => x.ShippedAt != null && dates.Contains(x.ShippedAt.Value) || x.ShippedAt == null && dates.Contains(x.PlacedAt))).ToList();
        var found = await Shipments(scope).GetFilteredAsync(x => many.Contains(x.ShippedAt ?? x.PlacedAt));

        Assert.That(expected, Has.Count.InRange(1, InMemory().Count - 1));
        Assert.That(ComputedFilterShapes.Difference("a long list", found.Select(row => row.Id), expected), Is.Null);
    }

    [Test]
    public async Task Any_combination_of_computed_filters_answers_as_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        var atoms = Shapes().Where(shape => !Refused.Contains(shape.Text)).ToList();
        var wrong = new List<string>();
        foreach (var drawn in ComputedFilterShapes.Drawn(atoms, 200))
        {
            var found = await Shipments(scope).GetFilteredAsync(drawn.Filter);
            if (ComputedFilterShapes.Difference(drawn.Text, found.Select(row => row.Id), rows.Where(drawn.InMemory)) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 200 differ:\n{string.Join("\n", wrong.Take(5))}");
    }

    [Test]
    public async Task A_count_and_a_test_of_every_row_by_a_computed_filter_answer_as_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        Expression<Func<Shipment, bool>> some = x => x.Total * x.Quantity > 20, every = x => x.Total * 2 > -50, not = x => x.PlacedAt.Year > 2025;

        Assert.That(await Shipments(scope).CountAsync(new QueryOptions<Shipment>().Where(some)), Is.EqualTo(rows.Count(some.Compile())));
        Assert.That(await Shipments(scope).AnyAsync(new QueryOptions<Shipment>().Where(some)), Is.True);
        Assert.That(await Shipments(scope).AnyAsync(new QueryOptions<Shipment>().Where(x => x.Total * 2 > 1000)), Is.False);
        Assert.That(await Shipments(scope).AllAsync(every), Is.EqualTo(rows.All(every.Compile())).And.True);
        Assert.That(await Shipments(scope).AllAsync(not), Is.EqualTo(rows.All(not.Compile())).And.False);
        Assert.That(await Shipments(scope).AllAsync(x => x.Name!.Length < 100), Is.False, "a null name is no shorter than any text");
        Assert.That((await Shipments(scope).GetFirstAsync(new QueryOptions<Shipment>().Where(some)))!.Id, Is.AnyOf(rows.Where(some.Compile()).Select(row => (object)row.Id).ToArray()));
    }

    [Test]
    public async Task A_projected_count_reads_the_related_rows_beside_the_entity_s_own_members()
    {
        using var scope = await ReadingAsync();

        var found = await Shipments(scope).GetMappedAsync(x => new
        {
            x.Id,
            Same = x.Legs!.Count(leg => leg.CarrierId == x.CarrierId),
            Longer = x.Legs!.Any(leg => leg.Distance > x.Quantity),
            Named = x.Legs!.Count(leg => leg.Carrier!.Name == x.Name),
        });

        var expected = InMemory().Select(x => new
        {
            x.Id,
            Same = x.Legs!.Count(leg => leg.CarrierId == x.CarrierId),
            Longer = x.Legs!.Any(leg => leg.Distance > x.Quantity),
            Named = x.Legs!.Count(leg => leg.Carrier is { } carrier && carrier.Name == x.Name),
        }).ToList();
        Assert.That(expected.Sum(row => row.Same), Is.GreaterThan(0).And.LessThan(ComputedFilterShapes.Legs().Count), "counts that take no leg, or every leg, prove nothing");
        Assert.That(found, Is.EquivalentTo(expected));
    }

    [Test]
    public async Task The_latest_and_the_earliest_date_of_the_queried_set_are_the_column_s_own([Values] bool latest)
    {
        using var scope = await ReadingAsync();
        var rows = InMemory();
        Func<IQueryable<Shipment>, IQueryable<Shipment>> customization = latest
            ? set => set.Where(x => x.PlacedAt == set.Where(other => other.State == x.State && other.Quantity == x.Quantity).Max(other => other.PlacedAt))
            : set => set.Where(x => x.ShippedAt == set.Where(other => other.Quantity == x.Quantity).Min(other => other.ShippedAt));

        var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithAfterCustomization(customization));

        var expected = customization(rows.AsQueryable()).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThan(rows.Count), "a filter that no row, or every row, passes proves nothing");
        Assert.That(ComputedFilterShapes.Difference("the customization", found.Select(row => row.Id), expected), Is.Null);
    }

    [Test]
    public async Task The_latest_date_of_the_queried_set_compares_with_a_value()
    {
        using var scope = await ReadingAsync();
        var last = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        IQueryable<Shipment> Customization(IQueryable<Shipment> set) =>
            set.Where(x => set.Where(other => other.Code == x.Code && other.Quantity == x.Quantity).Max(other => other.PlacedAt) >= last);

        var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithAfterCustomization(Customization));

        var expected = Customization(InMemory().AsQueryable()).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThan(InMemory().Count), "a filter that no row, or every row, passes proves nothing");
        Assert.That(ComputedFilterShapes.Difference("the customization", found.Select(row => row.Id), expected), Is.Null);
    }

    [Test]
    public async Task A_date_computed_over_the_queried_set_is_refused_and_not_compared_in_another_form()
    {
        using var scope = await ReadingAsync();
        foreach (var customization in new Func<IQueryable<Shipment>, IQueryable<Shipment>>[]
                 {
                     set => set.Where(x => x.PlacedAt > set.Where(other => other.Quantity == x.Quantity).Max(other => other.PlacedAt.AddDays(-300))),
                     set => set.Where(x => x.PlacedAt.AddDays(300) > set.Where(other => other.State == x.State).Max(other => other.PlacedAt)),
                 })
        {
            Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithAfterCustomization(customization)));
        }
    }

    [Test]
    public async Task A_computed_global_filter_is_applied_in_the_database()
    {
        var newScope = await SeededAsync(services => services.AddSingleton(
            new QueryFilters().For<Shipment>(_ => (Expression<Func<Shipment, bool>>)(x => x.Total * x.Quantity > 20))));
        using var scope = newScope();

        var found = await Shipments(scope).GetAllAsync();

        Assert.That(ComputedFilterShapes.Difference("the global filter", found.Select(row => row.Id),
            InMemory().Where(x => x.Total * x.Quantity > 20)), Is.Null);
        Assert.That(await Shipments(scope).CountAsync(), Is.EqualTo(InMemory().Count(x => x.Total * x.Quantity > 20)));
    }

    [Test]
    public async Task A_filtered_include_that_computes_loads_the_related_rows_CSharp_answers()
    {
        using var scope = await ReadingAsync();
        Expression<Func<Leg, bool>> far = leg => leg.Distance * 2 > 3 || !(leg.CarrierId!.Length + leg.Distance > 1);

        var rows = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.Where(far)));

        // C# throws over a leg without a carrier, whose computed length is a null: neither above one nor below it.
        var expected = ComputedFilterShapes.Legs().Where(leg => leg.Distance * 2 > 3 || !(leg.CarrierId?.Length + leg.Distance > 1)).Select(leg => leg.Id).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThan(ComputedFilterShapes.Legs().Count), "a condition that no leg, or every leg, meets proves nothing");
        Assert.That(rows.SelectMany(row => row.Legs ?? []).Select(leg => leg.Id), Is.EquivalentTo(expected));
    }

    [Test]
    public async Task What_no_store_computes_is_refused_by_name_and_runs_behind_the_opt_in()
    {
        using var scope = await ReadingAsync();
        Expression<Func<Shipment, bool>> filter = x => x.Code.Normalize().Length == 2 && x.Quantity > 0;

        var refusal = Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(filter));
        Assert.That(refusal!.Message, Does.Contain("Normalize"));
        Assert.ThrowsAsync<NotSupportedException>(() => Shipments(scope).DeleteManyAsync(filter), "a write has no opt-in");

        var found = await Shipments(scope).GetFilteredAsync(filter, new QueryOptions<Shipment>().AllowClientEvaluation());
        Assert.That(ComputedFilterShapes.Difference("the opt-in", found.Select(row => row.Id), InMemory().Where(filter.Compile())), Is.Null);

        var overNulls = await Shipments(scope).GetFilteredAsync(x => x.Name!.Normalize().Length != 2, new QueryOptions<Shipment>().AllowClientEvaluation());
        Assert.That(ComputedFilterShapes.Difference("the opt-in over nulls", overNulls.Select(row => row.Id), InMemory().Where(x => x.Name?.Normalize().Length != 2)), Is.Null);

        var across = Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(x => x.Carrier!.Name!.Normalize() == "o1",
            new QueryOptions<Shipment>().AllowClientEvaluation()), "a relation is not in memory to be tested there");
        Assert.That(across!.Message, Does.Contain("Normalize"));
    }

    [Test]
    public async Task An_overload_no_store_computes_is_refused_and_not_answered_as_the_one_without_its_arguments()
    {
        using var scope = await ReadingAsync();
        var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        foreach (Expression<Func<Shipment, bool>> filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.Code.ToLower(turkish) == "o1", x => x.Code.ToLower(turkish).Length == 2, x => Markers.Trim(x.Code, "o") == "1",
                 })
        {
            Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(filter), filter.ToString());
            var found = await Shipments(scope).GetFilteredAsync(filter, new QueryOptions<Shipment>().AllowClientEvaluation());
            Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found.Select(row => row.Id), InMemory().Where(filter.Compile())), Is.Null);
        }
    }

    private static class Markers
    {
        public static string Trim(string text, string letters) => text.Trim(letters.ToCharArray());
    }

    // ---------------------------------------------------------------- aggregates

    /// <summary>Values computed per row, which an aggregate is of.</summary>
    public static IEnumerable<TestCaseData> Computations()
    {
        yield return Of("a product", x => x.Total * x.Quantity);
        yield return Of("a default", x => x.Discount ?? 7m);
        yield return Of("a value that may be null", x => x.Discount * 2);
        yield return Of("a condition", x => x.State == ShipmentState.Paid ? x.Total : 0);
        yield return Of("a rounding", x => Math.Round(x.Total));
        yield return Of("a rounding to digits", x => Math.Round(x.Total / 3, 2));
        yield return Of("a floor", x => Math.Floor(x.Total));
        yield return Of("a whole quotient", x => (decimal?)(x.Quantity / 2));
        yield return Of("a remainder", x => (decimal?)(x.Quantity % 3));
        yield return Of("a cast that drops a fraction", x => (decimal?)(int)x.Total);
        yield return Of("a length", x => (decimal?)x.Code.Length);
        yield return Of("a month", x => (decimal?)x.PlacedAt.Month);

        static TestCaseData Of(string text, Expression<Func<Shipment, decimal?>> selector) =>
            new TestCaseData(selector).SetArgDisplayNames(text);
    }

    [TestCaseSource(nameof(Computations))]
    public async Task An_aggregate_of_a_computed_value_answers_as_LINQ_to_Objects_does(Expression<Func<Shipment, decimal?>> selector)
    {
        using var scope = await ReadingAsync();
        var aggregates = (IAggregateReadRepository<Shipment>)Shipments(scope);
        var values = InMemory().Select(selector.Compile()).ToList();

        Assert.That(await Shipments(scope).SumAsync(selector), Is.EqualTo(values.Sum()).Within(1e-9m));
        Assert.That(await aggregates.MaxAsync(selector), Is.EqualTo(values.Max()));
        Assert.That(await aggregates.MinAsync(selector), Is.EqualTo(values.Min()));
        Assert.That(await aggregates.AverageAsync(selector), Is.EqualTo((double)values.Average()!).Within(1e-4));
    }

    // ---------------------------------------------------------------- writes

    /// <summary>One shape of each kind: a write by a filter renders it as a read does.</summary>
    public static IEnumerable<ComputedCase> Written() => Shapes().Where(shape => shape.Text
        is "two dates" or "a product" or "a cast of a decimal" or "Trim" or "Year of two members" or "Math.Round to 2" or "a reference's member and the row's own"
            or "a related row computed with the row's own" or "Year in a list");

    [TestCaseSource(nameof(Written))]
    public async Task An_update_and_a_delete_by_a_computed_filter_write_the_rows_CSharp_answers(ComputedCase computed)
    {
        var newScope = await SeededAsync();
        var expected = InMemory().Where(computed.InMemory).ToList();
        using (var scope = newScope())
        {
            Assert.That(await Shipments(scope).UpdateManyAsync(computed.Filter, x => new Shipment { Marked = true }), Is.EqualTo(expected.Count));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using (var scope = newScope())
        {
            var marked = await Shipments(scope).GetFilteredAsync(x => x.Marked);
            Assert.That(ComputedFilterShapes.Difference(computed.Text, marked.Select(row => row.Id), expected), Is.Null);
            Assert.That(await Shipments(scope).DeleteManyAsync(computed.Filter), Is.EqualTo(expected.Count));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using var reading = newScope();
        var left = await Shipments(reading).GetAllAsync();
        Assert.That(ComputedFilterShapes.Difference($"what {computed.Text} left", left.Select(row => row.Id),
            InMemory().Where(row => !computed.InMemory(row))), Is.Null);
    }

    // ---------------------------------------------------------------- the statement

    [Test]
    public async Task A_date_against_a_constant_compares_the_column_itself()
    {
        using var scope = await ReadingAsync();
        var since = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var column = scope.ServiceProvider.GetRequiredService<Relational.SqlDialect>().Quote("placed_at");
        string Where(Expression<Func<Shipment, bool>> filter)
        {
            var statement = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(new QueryOptions<Shipment>().Where(filter)).Statement;
            return statement[(statement.IndexOf(" WHERE ", StringComparison.Ordinal) + 7)..];
        }

        Assert.That(Where(x => x.PlacedAt.Year == 2026), Is.EqualTo($"({column} >= @p0 AND {column} < @p1)"));
        Assert.That(Where(x => x.PlacedAt.Date == since), Is.EqualTo($"({column} >= @p0 AND {column} < @p1)"));
        Assert.That(Where(x => x.PlacedAt.Date <= since), Is.EqualTo($"{column} < @p0"));
        Assert.That(Where(x => x.PlacedAt.AddDays(10) > since), Is.EqualTo($"{column} > @p0"));
        Assert.That(Where(x => x.ShippedAt.HasValue), Does.EndWith(" IS NOT NULL"));
    }
}
