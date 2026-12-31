using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     CQL computes nothing in a <c>WHERE</c>: a filter that computes is refused unless the read opts into evaluating it
///     here, where it answers as C# does and as the other stores do. A date against a value is a range of the column, which
///     Cassandra runs itself.
/// </summary>
[TestFixture]
public sealed partial class CassandraComputedFilterTests : CassandraIntegrationTest
{
    private const string Partition = "all";

    private CassandraTestDatabase? _db;

    [OneTimeTearDown]
    public void DropKeyspace() => _db?.Dispose();

    /// <summary>The keyspace the tests share: none of them gets to write to it.</summary>
    private async Task<IServiceScope> ReadingAsync()
    {
        if (_db is not null)
        {
            return _db.NewScope();
        }

        var database = new CassandraTestDatabase(CassandraTestServer.Host, CassandraTestServer.Port, "ks_" + Guid.NewGuid().ToString("N"),
            model => model
                .Entity<Shipment>(entity => entity.PartitionKey(x => x.Category).ClusteringKey(x => x.Id).Key(x => x.Id))
                .Entity<Carrier>(entity => entity.PartitionKey(x => x.Category).ClusteringKey(x => x.Id).Key(x => x.Id))
                .Entity<Leg>(entity => entity.PartitionKey(x => x.Category).ClusteringKey(x => x.Id).Key(x => x.Id))
                .Entity<Departure>(entity => entity.PartitionKey(x => x.Day).ClusteringKey(x => x.Id).Key(x => x.Id))
                .Entity<Sounding>(entity => entity.PartitionKey(x => x.Depth).ClusteringKey(x => x.Id).Key(x => x.Id)),
            [typeof(SchemaSetupMigration).Assembly]);
        await database.Resolve<IMigrationExecutor>().ApplyAsync(new MigrationBuilder()
            .For<Shipment>(table => table.EnsureCollection())
            .For<Carrier>(table => table.EnsureCollection())
            .For<Leg>(table => table.EnsureCollection())
            .For<Departure>(table => table.EnsureCollection())
            .For<Sounding>(table => table.EnsureCollection())
            .Operations);
        using (var scope = database.NewScope())
        {
            await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Rows(Partition));
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Carrier, string>>().AddRangeAsync(ComputedFilterShapes.Carriers(Partition));
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Leg, string>>().AddRangeAsync(ComputedFilterShapes.Legs(Partition));
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Departure, string>>().AddRangeAsync(Departures());
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sounding, string>>().AddRangeAsync(Soundings());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        return (_db = database).NewScope();
    }

    private static IAsyncRepository<Shipment, string> Shipments(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shipment, string>>();

    private static Expression<Func<Shipment, bool>> Within(Expression<Func<Shipment, bool>> filter) =>
        Expression.Lambda<Func<Shipment, bool>>(Expression.AndAlso(
            Expression.Equal(Expression.Property(filter.Parameters[0], nameof(Shipment.Category)), Expression.Constant(Partition)), filter.Body), filter.Parameters);

    /// <summary>Every shape Cassandra takes: a relation is read by its keys first, so its rows are tested against values only.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
    [
        .. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(), .. ComputedFilterShapes.Dated(),
        .. ComputedFilterShapes.AcrossAReference().Where(shape => shape.Text == "a reference's member computed" || shape.Text.StartsWith("guarded", StringComparison.Ordinal)),
    ];

    [TestCaseSource(nameof(Shapes))]
    public async Task Behind_the_opt_in_a_computed_filter_answers_as_LINQ_to_Objects_does(ComputedCase computed)
    {
        using var scope = await ReadingAsync();
        var rows = ComputedFilterShapes.Related(Partition);
        foreach (var filter in new[] { computed, computed.Negated() })
        {
            var options = new QueryOptions<Shipment>().Where(Within(filter.Filter)).AllowFiltering().AllowClientEvaluation();
            var found = await Shipments(scope).GetAllAsync(options);
            Assert.That(ComputedFilterShapes.Difference(filter.Text, found.Select(row => row.Id), rows.Where(filter.InMemory)), Is.Null);
        }
    }

    /// <summary>One shape of each kind.</summary>
    public static IEnumerable<ComputedCase> Refused() => Shapes().Where(shape => shape.Text
        is "two dates" or "a product" or "a cast of a decimal" or "Trim" or "Length" or "Year of two members" or "Math.Round to 2");

    [TestCaseSource(nameof(Refused))]
    public async Task Without_the_opt_in_a_computed_filter_is_refused_and_a_write_by_it_writes_nothing(ComputedCase computed)
    {
        using var scope = await ReadingAsync();
        var filter = Within(computed.Filter);

        var refusal = Assert.CatchAsync<NotSupportedException>(() =>
            Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(filter).AllowFiltering()));
        Assert.That(refusal!.Message, Does.Contain("AllowClientEvaluation"));
        Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).UpdateManyAsync(filter, x => new Shipment { Marked = true }));
        Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).DeleteManyAsync(filter));

        var left = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(x => x.Category == Partition));
        Assert.That((left.Count(), left.Count(row => row.Marked)), Is.EqualTo((ComputedFilterShapes.Rows(Partition).Count, 0)));
    }

    [Test]
    public async Task A_projected_count_that_reads_the_entity_beside_the_related_rows_is_refused()
    {
        using var scope = await ReadingAsync();

        var refusal = Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetMappedAsync(x => new { x.Id, Same = x.Legs!.Count(leg => leg.CarrierId == x.CarrierId) }));

        Assert.That(refusal!.Message, Does.Contain("Legs").And.Contain("entity's own members"));
    }

    [Test]
    public async Task A_date_that_is_the_partition_key_is_tested_here_since_the_ring_orders_it_by_its_token()
    {
        using var scope = await ReadingAsync();
        var departures = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Departure, string>>();
        Expression<Func<Departure, bool>> filter = x => x.Day.Year == 2026;

        var refusal = Assert.CatchAsync<NotSupportedException>(() => departures.GetAllAsync(new QueryOptions<Departure>().Where(filter).AllowFiltering()));
        Assert.That(refusal!.Message, Does.Contain("AllowClientEvaluation"));

        var found = await departures.GetAllAsync(new QueryOptions<Departure>().Where(filter).AllowFiltering().AllowClientEvaluation());
        Assert.That(found.Select(row => row.Id), Is.EquivalentTo(Departures().Where(filter.Compile()).Select(row => row.Id)));
    }

    [Test]
    public async Task A_double_that_is_the_partition_key_is_cast_here_since_the_ring_orders_it_by_its_token()
    {
        using var scope = await ReadingAsync();
        var soundings = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sounding, string>>();
        Expression<Func<Sounding, bool>> filter = x => (float)x.Depth >= 2.9f;

        var refusal = Assert.CatchAsync<NotSupportedException>(() => soundings.GetAllAsync(new QueryOptions<Sounding>().Where(filter).AllowFiltering()));
        Assert.That(refusal!.Message, Does.Contain("AllowClientEvaluation"));

        var found = await soundings.GetAllAsync(new QueryOptions<Sounding>().Where(filter).AllowFiltering().AllowClientEvaluation());
        Assert.That(found.Select(row => row.Id), Is.EquivalentTo(Soundings().Where(filter.Compile()).Select(row => row.Id)));
    }

    /// <summary>A sounding at each tenth, one of which reads as 2.9 of a float.</summary>
    private static List<Sounding> Soundings() => Enumerable.Range(0, 40).Select(tenth => new Sounding { Id = $"s{tenth:D2}", Depth = 1 + (tenth / 10.0) }).ToList();

    [Test]
    public async Task A_double_cast_to_a_float_runs_in_Cassandra_as_a_range_of_the_column()
    {
        using var scope = await ReadingAsync();
        foreach (Expression<Func<Shipment, bool>> filter in new Expression<Func<Shipment, bool>>[]
                 {
                     // CQL takes one bound on each side of a column.
                     x => (float)x.Weight == 2.9f && x.Weight > 0, x => x.Weight >= 2.5 && (float)x.Weight >= 2.9f && x.Weight < 100, x => (float)x.Weight < 2.9f && x.Weight < 2 && x.Weight >= -2.5 && x.Weight > -2.5,
                     x => (float)x.Weight >= 2.9f, x => (float)x.Weight < 2.9f, x => (float)x.Weight == 2.9f, x => (float)x.Weight > 2.9, x => 2.9 >= (float)x.Weight,
                 })
        {
            var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(Within(filter)).AllowFiltering());
            var expected = ComputedFilterShapes.Rows(Partition).Where(filter.Compile()).ToList();

            Assert.That(expected, Is.Not.Empty.And.Count.LessThan(ComputedFilterShapes.Rows(Partition).Count), "a filter that no row, or every row, passes proves nothing");
            Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found.Select(row => row.Id), expected), Is.Null);
        }
    }

    /// <summary>Of two bounds on one side the tighter one is sent, and what is no number bounds no value.</summary>
    [Test]
    public async Task Two_bounds_of_a_column_are_compared_as_the_server_reads_them()
    {
        using var scope = await ReadingAsync();
        var rows = ComputedFilterShapes.Rows(Partition);
        var moment = rows.Select(row => row.PlacedAt).Order().ElementAt(rows.Count / 2);
        foreach (var (local, utc) in new[] { (moment, moment.AddTicks(TimeSpan.TicksPerHour)), (moment.AddTicks(TimeSpan.TicksPerHour), moment) })
        {
            var (own, other) = (DateTime.SpecifyKind(local, DateTimeKind.Utc).ToLocalTime(), DateTime.SpecifyKind(utc, DateTimeKind.Utc));
            var unmarked = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
            foreach (var filter in new Expression<Func<Shipment, bool>>[] { x => x.PlacedAt >= own && x.PlacedAt >= other, x => x.PlacedAt >= other && x.PlacedAt >= own, x => x.PlacedAt.Year >= 2000 && x.PlacedAt >= unmarked && x.PlacedAt >= own })
            {
                var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(Within(filter)).AllowFiltering());

                Assert.That(found.Select(row => row.Id), Is.EquivalentTo(rows.Where(row => row.PlacedAt >= moment.AddTicks(TimeSpan.TicksPerHour)).Select(row => row.Id)), filter.ToString());
            }
        }

        var none = double.NaN;
        foreach (var filter in new Expression<Func<Shipment, bool>>[] { x => x.Weight > none && x.Weight > 2, x => x.Weight < none, x => x.Weight > 2 && x.Weight <= none })
        {
            Assert.That(await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(Within(filter)).AllowFiltering()), Is.Empty, filter.ToString());
        }
    }

    /// <summary>A day of each month of three years.</summary>
    private static List<Departure> Departures() => Enumerable.Range(0, 36)
        .Select(month => new Departure { Id = $"d{month:D2}", Day = new DateTime(2025, 1, 15, 0, 0, 0, DateTimeKind.Utc).AddMonths(month) }).ToList();

    [Test]
    public async Task A_date_moved_by_a_known_span_is_compared_with_the_moment_a_value_is([Values] DateTimeKind kind)
    {
        using var scope = await ReadingAsync();
        var moment = new DateTime(2026, 7, 6, 1, 30, 0, DateTimeKind.Utc);
        var later = kind == DateTimeKind.Local ? moment.ToLocalTime() : DateTime.SpecifyKind(moment, kind);

        var found = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Where(Within(x => x.PlacedAt.AddDays(120) >= later)).AllowFiltering());

        var expected = ComputedFilterShapes.Rows(Partition).Where(x => x.PlacedAt.AddDays(120) >= moment).ToList();
        Assert.That(expected.Any(x => x.PlacedAt.AddDays(120) == moment), "a bound no row is on would hide an hour");
        Assert.That(ComputedFilterShapes.Difference("a known span", found.Select(row => row.Id), expected), Is.Null);
    }

    [Test]
    public async Task A_date_against_a_value_runs_in_Cassandra_as_a_range_of_the_column()
    {
        using var scope = await ReadingAsync();
        var since = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (Expression<Func<Shipment, bool>> filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.PlacedAt.Year == 2026, x => x.PlacedAt.Date == since, x => x.PlacedAt.Year > 2025, x => x.PlacedAt.AddDays(10) > since,
                 })
        {
            var options = new QueryOptions<Shipment>().Where(Within(filter)).AllowFiltering();
            var found = await Shipments(scope).GetAllAsync(options);
            var expected = ComputedFilterShapes.Rows(Partition).Where(filter.Compile()).ToList();

            Assert.That(expected, Is.Not.Empty.And.Count.LessThan(ComputedFilterShapes.Rows(Partition).Count), "a filter that no row, or every row, passes proves nothing");
            Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found.Select(row => row.Id), expected), Is.Null);
        }
    }
}

/// <summary>What leaves on a day, which is the partition it is kept in.</summary>
public sealed class Departure : IEntity<string>
{
    public string Id { get; set; } = "";

    public DateTime Day { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>What was measured at a depth, which is the partition it is kept in.</summary>
public sealed class Sounding : IEntity<string>
{
    public string Id { get; set; } = "";

    public double Depth { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}
