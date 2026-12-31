using System.Collections.Concurrent;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace eQuantic.Core.Data.RelatedMembers.Suite;

/// <summary>A purchase whose own members share their names with its patron's: what a read must never mix up.</summary>
public sealed class Purchase : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    public int Year { get; set; }

    /// <summary>Named as PostgreSQL would name an unaliased <c>COUNT(*)</c>.</summary>
    public int Count { get; set; }

    public DateTime PlacedAt { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public Guid? PatronId { get; set; }

    public Patron? Patron { get; set; }

    public List<PurchaseLine> Lines { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Who a purchase is for.</summary>
public sealed class Patron : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    [Facet(Length = 40)]
    public string? City { get; set; }

    public decimal Credit { get; set; }

    public DateTime? Since { get; set; }

    public bool Retired { get; set; }

    public Guid? NationId { get; set; }

    public Nation? Nation { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Where a patron is from: two references away from a purchase.</summary>
public sealed class Nation : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40)]
    public string Name { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A line of a purchase.</summary>
public sealed class PurchaseLine : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PurchaseId { get; set; }

    public int Quantity { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     Ordering by and projecting the members of a referenced entity means the same on every relational engine, and is
///     never answered from the read entity's own member of the same name.
/// </summary>
public abstract class RelatedMemberSuite
{
    private readonly Statements _statements = new();
    private Func<IServiceScope> _newScope = null!;

    /// <summary>Opens a database of the engine under test with the given services; the suite's tables are created in it.</summary>
    protected abstract Task<Func<IServiceScope>> OpenAsync(Action<IServiceCollection> register);

    private static readonly Nation Brazil = new() { Name = "brazil" };
    private static readonly Nation Portugal = new() { Name = "portugal" };

    // The purchases' names sort the other way round from their patrons', and the nations' another way still.
    private static readonly Patron Ana = new() { Name = "ana", City = "Porto", Credit = 10.5m, NationId = Portugal.Id, Since = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc) };
    private static readonly Patron Bia = new() { Name = "bia", City = null, Credit = 20m, NationId = Brazil.Id };
    private static readonly Patron Caio = new() { Name = "caio", City = "Lisboa", Credit = 30m, Retired = true };
    private static readonly Purchase ForAna = new() { Name = "z", Year = 3, Count = 1, PatronId = Ana.Id };
    private static readonly Purchase ForBia = new() { Name = "y", Year = 2, Count = 2, PatronId = Bia.Id };
    private static readonly Purchase ForCaio = new() { Name = "x", Year = 1, PatronId = Caio.Id };
    private static readonly Purchase ForNobody = new() { Name = "w", Year = 9 };

    [SetUp]
    public Task CreateAsync() => CreateAsync(_ => { });

    private async Task CreateAsync(Action<IServiceCollection> configure)
    {
        _newScope = await OpenAsync(services =>
        {
            services.AddRelationalModel(model => model
                .Entity<Purchase>(purchase => purchase.Table("purchases"))
                .Entity<Patron>(patron => patron.Table("patrons"))
                .Entity<Nation>(nation => nation.Table("nations"))
                .Entity<PurchaseLine>(line => line.Table("purchase_lines")));
            services.AddSingleton<ILoggerFactory>(_ =>
            {
                var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
                factory.AddProvider(_statements);
                return factory;
            });
            configure(services);
        });

        using var scope = _newScope();
        var builder = new MigrationBuilder();
        builder.For<Nation>(nation => nation.EnsureCollection());
        builder.For<Patron>(patron => patron.EnsureCollection());
        builder.For<Purchase>(purchase => purchase.EnsureCollection());
        builder.For<PurchaseLine>(line => line.EnsureCollection());
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);

        await AddAsync(scope, Brazil, Portugal);
        await AddAsync(scope, Ana, Bia, Caio);
        await AddAsync(scope, ForAna, ForBia, ForCaio, ForNobody);
        await AddAsync(scope,
            new PurchaseLine { PurchaseId = ForAna.Id, Quantity = 1 },
            new PurchaseLine { PurchaseId = ForAna.Id, Quantity = 5 },
            new PurchaseLine { PurchaseId = ForBia.Id, Quantity = 2 });
        _statements.Clear();
    }

    private static async Task AddAsync<TEntity>(IServiceScope scope, params TEntity[] entities) where TEntity : class, IEntity<Guid>
    {
        var repository = scope.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, Guid>>();
        foreach (var entity in entities)
        {
            await repository.AddAsync(entity);
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
    }

    private static QueryOptions<Purchase> Options => new();

    private IAsyncRepository<Purchase, Guid> Purchases() =>
        _newScope().ServiceProvider.GetRequiredService<IAsyncRepository<Purchase, Guid>>();

    private async Task<List<string>> NamesAsync(QueryOptions<Purchase> options) =>
        (await Purchases().GetAllAsync(options)).Select(purchase => purchase.Name).ToList();

    // ---------------------------------------------------------------- ordering

    [Test]
    public async Task A_sort_by_a_related_member_ignores_the_entitys_own_of_the_same_name()
    {
        var names = await NamesAsync(Options.Where(p => p.PatronId != null).OrderBy(p => p.Patron!.Name));

        Assert.That(names, Is.EqualTo(new[] { "z", "y", "x" }), "ana, bia, caio: the patrons' order, not the purchases'");
    }

    [Test]
    public async Task A_sort_by_a_part_of_a_member_ignores_the_entitys_own_of_the_same_name()
    {
        using var scope = _newScope();
        var purchases = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Purchase, Guid>>();
        await AddAsync(scope,
            new Purchase { Name = "late", Year = 1, PlacedAt = new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new Purchase { Name = "early", Year = 7, PlacedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc) });

        var names = (await purchases.GetAllAsync(Options.Where(p => p.Name == "late" || p.Name == "early").OrderBy(p => p.PlacedAt.Year))).Select(p => p.Name);

        Assert.That(names, Is.EqualTo(new[] { "early", "late" }), "the year it was placed in, and not the Year the purchase has of its own");
    }

    [Test]
    public async Task A_sort_by_a_path_string_takes_the_first_rows()
    {
        var names = await NamesAsync(Options.Where(p => p.PatronId != null).OrderBy("patron.name").Take(2));

        Assert.That(names, Is.EqualTo(new[] { "z", "y" }));
    }

    [Test]
    public async Task A_sort_reaches_two_references_deep()
    {
        var names = await NamesAsync(Options.Where(p => p.Patron!.NationId != null).OrderBy(p => p.Patron!.Nation!.Name));

        Assert.That(names, Is.EqualTo(new[] { "y", "z" }), "brazil, portugal");
    }

    [Test]
    public async Task A_missing_related_row_sorts_as_a_null()
    {
        Assert.That(await NamesAsync(Options.OrderBy(p => p.Patron!.Name, NullsOrder.Last)), Is.EqualTo(new[] { "z", "y", "x", "w" }));
        Assert.That(await NamesAsync(Options.OrderByDescending(p => p.Patron!.Name, NullsOrder.First)), Is.EqualTo(new[] { "w", "x", "y", "z" }));
    }

    [Test]
    public async Task A_related_sort_pages_and_combines_with_the_entitys_own()
    {
        var page = await Purchases().GetPagedAsync(new PageRequest(2, 2),
            Options.OrderBy(p => p.Patron!.Retired, NullsOrder.Last).ThenByDescending(p => p.Name));

        Assert.That(page.TotalCount, Is.EqualTo(4));
        Assert.That(page.Items.Select(p => p.Name), Is.EqualTo(new[] { "x", "w" }), "z and y are on the first page");
    }

    [Test]
    public async Task A_stream_follows_a_related_sort()
    {
        var names = new List<string>();
        await foreach (var purchase in ((IStreamingReadRepository<Purchase>)Purchases()).GetStreamAsync(
                           Options.Where(p => p.PatronId != null).OrderByDescending(p => p.Patron!.Name)))
        {
            names.Add(purchase.Name);
        }

        Assert.That(names, Is.EqualTo(new[] { "x", "y", "z" }));
    }

    [Test]
    public void The_plan_shows_where_a_related_sort_reads()
    {
        var plan = ((IExplainableRepository<Purchase>)Purchases()).Explain(Options.OrderBy(p => p.Patron!.Name));

        Assert.That(plan.Statement, Does.Contain("ORDER BY (SELECT").And.Contain("patrons"));
        Assert.That(plan.Notes, Has.Some.Contains("Patron.Name"));
    }

    // ---------------------------------------------------------------- projecting

    [Test]
    public async Task A_projection_reads_the_related_member_beside_its_own_in_one_statement()
    {
        var rows = (await Purchases().GetMappedAsync(p => new { p.Name, Patron = p.Patron!.Name, p.Patron.City },
            Options.Where(p => p.PatronId != null).OrderBy(p => p.Name))).ToList();

        Assert.That(rows.Select(row => (row.Name, row.Patron, row.City)),
            Is.EqualTo(new (string, string, string?)[] { ("x", "caio", "Lisboa"), ("y", "bia", null), ("z", "ana", "Porto") }));
        Assert.That(_statements.All, Has.Count.EqualTo(1), "the related rows come with the read, not after it");
    }

    [Test]
    public async Task A_guarded_reference_answers_from_the_row_that_is_there()
    {
        var cities = await Purchases().GetMappedAsync(p => p.Patron == null ? "none" : p.Patron.City ?? "unknown", Options.OrderBy(p => p.Name));

        Assert.That(cities, Is.EqualTo(new[] { "none", "Lisboa", "unknown", "Porto" }));
    }

    [Test]
    public async Task A_missing_row_projects_as_null_or_the_types_default()
    {
        var row = await Purchases().GetFirstMappedAsync(
            p => new { p.Patron!.City, p.Patron.Credit, p.Patron.Since, HasPatron = p.Patron != null }, Options.Where(p => p.Name == "w"));

        Assert.That(row, Is.EqualTo(new { City = (string?)null, Credit = 0m, Since = (DateTime?)null, HasPatron = false }));
    }

    [Test]
    public async Task A_projection_computes_over_related_members_two_references_deep()
    {
        var rows = await Purchases().GetMappedAsync(
            p => new { Label = p.Name + "/" + p.Patron!.Nation!.Name, Twice = p.Patron.Credit * 2, p.Patron.Name.Length },
            Options.Where(p => p.Name == "z"));

        Assert.That(rows.Single(), Is.EqualTo(new { Label = "z/portugal", Twice = 21m, Length = 3 }));
    }

    [Test]
    public async Task A_related_member_goes_beside_a_relations_count_and_test()
    {
        var rows = (await Purchases().GetPagedAsync(new PageRequest(1, 10),
            p => new { p.Patron!.City, Lines = p.Lines.Count(), Large = p.Lines.Any(line => line.Quantity > 3), Empty = !p.Lines.Any() },
            Options.OrderBy(p => p.Name))).Items.ToList();

        Assert.That(rows.Select(row => (row.City, row.Lines, row.Large, row.Empty)), Is.EqualTo(new (string?, int, bool, bool)[]
        {
            (null, 0, false, true), ("Lisboa", 0, false, true), (null, 1, false, false), ("Porto", 2, true, false),
        }));
    }

    [Test]
    public async Task A_relations_count_goes_beside_a_sort_by_a_column_called_count()
    {
        var rows = await Purchases().GetMappedAsync(p => new { p.Name, Lines = p.Lines.Count() },
            Options.Where(p => p.Count > 0).OrderBy(p => p.Count));

        Assert.That(rows.Select(row => (row.Name, row.Lines)), Is.EqualTo(new[] { ("z", 2), ("y", 1) }));
    }

    [Test]
    public async Task A_related_member_survives_a_filter_that_runs_client_side()
    {
        var rows = await Purchases().GetMappedAsync(p => p.Patron!.Name,
            Options.Where(p => IsLate(p.Name)).OrderBy(p => p.Patron!.Name).AllowClientEvaluation());

        Assert.That(rows, Is.EqualTo(new[] { "ana", "bia" }));
    }

    private static bool IsLate(string name) => string.CompareOrdinal(name, "y") >= 0;

    [Test]
    public async Task A_related_entitys_global_filter_hides_its_row()
    {
        await CreateAsync(services => services.AddSingleton(new QueryFilters().For<Patron>(patron => !patron.Retired)));

        var rows = await Purchases().GetMappedAsync(p => new { p.Name, Patron = p.Patron!.Name }, Options.OrderBy(p => p.Name));

        Assert.That(rows.Select(row => (row.Name, row.Patron)),
            Is.EqualTo(new (string, string?)[] { ("w", null), ("x", null), ("y", "bia"), ("z", "ana") }));
    }

    [Test]
    public async Task A_count_and_a_test_of_a_relation_leave_out_what_its_global_filter_hides()
    {
        await CreateAsync(services => services.AddSingleton(new QueryFilters().For<PurchaseLine>(line => line.Quantity > 2)));

        async Task<(string, int, bool, bool)[]> ReadAsync(QueryOptions<Purchase> options) => (await Purchases().GetMappedAsync(
                p => new { p.Name, Lines = p.Lines.Count(), Any = p.Lines.Any(), Small = p.Lines.Any(line => line.Quantity < 3) },
                options.Where(p => p.PatronId != null).OrderBy(p => p.Name)))
            .Select(row => (row.Name, row.Lines, row.Any, row.Small)).ToArray();

        Assert.That(await ReadAsync(Options), Is.EqualTo(new[] { ("x", 0, false, false), ("y", 0, false, false), ("z", 1, true, false) }),
            "ana's line of 5 is the only one a read of the lines would return");
        Assert.That(await NamesAsync(Options.Where(p => p.Lines.Any())), Is.EqualTo(new[] { "z" }), "and the one a filter sees");
        Assert.That(await ReadAsync(Options.IgnoringQueryFilters()),
            Is.EqualTo(new[] { ("x", 0, false, false), ("y", 1, true, true), ("z", 2, true, true) }), "the read opts out for its counts too");
    }

    [Test]
    public async Task A_read_that_ignores_the_global_filters_sees_the_related_row_one_hides()
    {
        await CreateAsync(services => services.AddSingleton(new QueryFilters().For<Patron>(patron => !patron.Retired)));

        var rows = await Purchases().GetMappedAsync(p => new { p.Name, Patron = p.Patron!.Name },
            Options.IgnoringQueryFilters().Where(p => p.PatronId != null).OrderByDescending(p => p.Patron!.Name));

        Assert.That(rows.Select(row => (row.Name, row.Patron)), Is.EqualTo(new[] { ("x", "caio"), ("y", "bia"), ("z", "ana") }));

        var customized = await NamesAsync(Options.IgnoringQueryFilters().Where(p => p.PatronId != null)
            .WithAfterCustomization(purchases => purchases.OrderByDescending(p => p.Patron!.Name)));
        Assert.That(customized, Is.EqualTo(new[] { "x", "y", "z" }), "a customized read sorts by the row the filter hides too");
    }

    // ---------------------------------------------------------------- the entity whole, with what an include loaded

    [Test]
    public async Task A_projection_that_takes_the_entity_whole_reads_what_an_include_loaded()
    {
        var rows = (await Purchases().GetMappedAsync(p => new { Purchase = p, p.Patron, Name = p.Patron!.Name },
            Options.Include(nameof(Purchase.Patron)).Where(p => p.PatronId != null).OrderBy(p => p.Name))).ToList();

        Assert.That(rows.Select(row => row.Name), Is.EqualTo(new[] { "caio", "bia", "ana" }));
        Assert.That(rows.Select(row => row.Patron!.Id), Is.EqualTo(new[] { Caio.Id, Bia.Id, Ana.Id }));
        Assert.That(rows.Select(row => row.Purchase.Patron), Is.EqualTo(rows.Select(row => row.Patron)), "the row the include loaded");
    }

    [Test]
    public async Task What_no_include_loaded_still_comes_from_the_database_beside_the_entity()
    {
        var rows = (await Purchases().GetMappedAsync(
            p => new { Purchase = p, Large = p.Lines.Any(line => line.Quantity > 3), Lines = p.Lines.Count, Nation = p.Patron!.Nation!.Name },
            Options.Include(p => p.Lines).Where(p => p.PatronId != null).OrderBy(p => p.Name))).ToList();

        Assert.That(rows.Select(row => (row.Purchase.Name, row.Large, row.Lines, row.Nation)),
            Is.EqualTo(new (string, bool, int, string?)[] { ("x", false, 0, null), ("y", false, 1, "brazil"), ("z", true, 2, "portugal") }));
        Assert.That(rows.Select(row => row.Purchase.Lines.Count), Is.EqualTo(new[] { 0, 1, 2 }), "the lines are loaded");
        Assert.That(rows.Select(row => row.Purchase.Patron), Is.All.Null, "the patron is not, and its nation's name was read all the same");
    }

    [Test]
    public async Task A_relation_is_counted_beside_the_entity_whole_and_another_include()
    {
        var rows = (await Purchases().GetMappedAsync(p => new { Purchase = p, Lines = p.Lines.Count(), City = p.Patron!.City },
            Options.Include(nameof(Purchase.Patron)).Where(p => p.PatronId != null).OrderBy(p => p.Name))).ToList();

        Assert.That(rows.Select(row => (row.Purchase.Patron!.Name, row.Lines, row.City)),
            Is.EqualTo(new (string, int, string?)[] { ("caio", 0, "Lisboa"), ("bia", 1, null), ("ana", 2, "Porto") }));
    }

    // ---------------------------------------------------------------- refusals

    [Test]
    public void A_relation_is_no_value_to_sort_by_or_project()
    {
        var sorted = Assert.ThrowsAsync<NotSupportedException>(() => NamesAsync(Options.OrderBy(p => p.Patron)));
        var reference = Assert.ThrowsAsync<NotSupportedException>(() => Purchases().GetMappedAsync(p => new { p.Name, p.Patron }));
        var collection = Assert.ThrowsAsync<NotSupportedException>(() => Purchases().GetMappedAsync(p => p.Lines.Sum(line => line.Quantity)));

        Assert.That(sorted!.Message, Does.Contain("Patron"));
        Assert.That(reference!.Message, Does.Contain("Patron").And.Contain("Include"));
        Assert.That(collection!.Message, Does.Contain("Lines").And.Contain("Include"));
    }

    [Test]
    public void A_group_a_distinct_read_and_an_aggregate_never_take_the_entitys_own_member_for_the_related_one()
    {
        var purchases = Purchases();
        var refusals = new[]
        {
            Assert.ThrowsAsync<NotSupportedException>(() => ((IGroupedReadRepository<Purchase>)purchases)
                .GroupByAsync(p => p.Patron!.Name, group => new { group.Key, Count = group.Count() })),
            Assert.ThrowsAsync<NotSupportedException>(() => ((IAggregateReadRepository<Purchase>)purchases).MaxAsync(p => p.Patron!.Name)),
            Assert.ThrowsAsync<NotSupportedException>(() => purchases.SumAsync(p => p.Patron!.Credit)),
        };

        Assert.That(refusals.Select(refusal => refusal!.Message), Has.All.Contains("Patron."));
        Assert.ThrowsAsync<NotSupportedException>(() => ((IDistinctReadRepository<Purchase>)purchases).GetDistinctAsync(p => p.Patron!.Name));
    }

    /// <summary>The statements the engine ran.</summary>
    private sealed class Statements : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _all = new();

        public IReadOnlyCollection<string> All => _all;

        public void Clear() => _all.Clear();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 10001)
            {
                _all.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
