using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     The customization contract of eQuantic/core-data#9 where the store has no subquery, offset or set operator: what CQL
///     says joins the read's own filter, order and limit, and the rest runs client-side only when asked to.
/// </summary>
[TestFixture]
public sealed class CassandraCustomizationTests : CassandraIntegrationTest
{
    private static DateTime Utc(int hour) => new(2026, 1, 1, hour, 0, 0, DateTimeKind.Utc);

    private static Reading At(int hour, double value, string quality = "good", int sensor = 1) =>
        new() { SensorId = sensor, At = Utc(hour), Value = value, Quality = quality };

    private static readonly Reading[] Ten = Enumerable.Range(0, 10).Select(hour => At(hour, hour, hour % 3 == 0 ? "bad" : "good")).ToArray();

    private static QueryOptions<Reading> Sensor(Func<IQueryable<Reading>, IQueryable<Reading>> customization) =>
        new QueryOptions<Reading>().Where(x => x.SensorId == 1).WithAfterCustomization(customization);

    [Test]
    public async Task A_limit_is_the_statements_own()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        using var executed = new ExecutedCql();

        var rows = await ReadingRepo(db).GetAllAsync(Sensor(readings => readings.Take(3)));

        Assert.That(rows.Count(), Is.EqualTo(3));
        Assert.That(executed.Statements.Any(statement => statement.Cql.Contains("LIMIT", StringComparison.Ordinal)), Is.True);
        var plan = ((IExplainableRepository<Reading>)ReadingRepo(db)).Explain(Sensor(readings => readings.Take(3)));
        Assert.That(plan.ClientEvaluation, Is.False);
        Assert.That(plan.Notes, Has.Some.Contains("LIMIT 3"));
    }

    [Test]
    public async Task Filters_and_the_clustering_order_run_on_the_cluster()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        var options = new QueryOptions<Reading>()
            .WithBeforeCustomization(readings => readings.Where(x => x.SensorId == 1))
            .WithAfterCustomization(readings => readings.Where(x => x.At >= Utc(5)).OrderByDescending(x => x.At).Take(2));

        var rows = await ReadingRepo(db).GetAllAsync(options);

        Assert.That(rows.Select(row => row.At), Is.EqualTo(new[] { Utc(9), Utc(8) }));
        Assert.That(await ReadingRepo(db).CountAsync(Sensor(readings => readings.Where(x => x.At >= Utc(5)))), Is.EqualTo(5));
    }

    [Test]
    public async Task A_step_CQL_has_no_word_for_needs_the_opt_in()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        QueryOptions<Reading> Rest() => Sensor(readings => readings.OrderBy(x => x.At).Skip(2));

        var refused = Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).GetAllAsync(Rest()));
        var rows = await ReadingRepo(db).GetAllAsync(Rest().AllowClientEvaluation());

        Assert.That(refused!.Message, Does.Contain("Skip(2)").And.Contain("AllowClientEvaluation()"));
        Assert.That(rows.Select(row => row.At), Is.EqualTo(Enumerable.Range(2, 8).Select(Utc)));
    }

    [Test]
    public async Task Each_groups_newest_row_is_tested_against_every_row()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        var newest = Sensor(readings => readings.Where(reading =>
            !readings.Any(newer => newer.Quality == reading.Quality && newer.At > reading.At))).AllowClientEvaluation();

        var rows = await ReadingRepo(db).GetAllAsync(newest);
        var page = await ReadingRepo(db).GetPagedAsync(new PageRequest(1, 1), newest);

        Assert.That(rows.Select(row => row.At), Is.EquivalentTo(new[] { Utc(9), Utc(8) }));
        Assert.That((page.Items.Count(), page.TotalCount), Is.EqualTo((1, 2L)), "the page is cut from the answer, not the set");
    }

    [Test]
    public async Task An_aggregate_runs_over_the_rows_a_customization_keeps()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        var last = Sensor(readings => readings.OrderByDescending(x => x.At).Take(3));

        Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).CountAsync(last), "CQL counts before it limits");
        last.AllowClientEvaluation();

        Assert.That(await ReadingRepo(db).CountAsync(last), Is.EqualTo(3));
        Assert.That(await ReadingRepo(db).SumAsync(x => x.Value, last), Is.EqualTo(9 + 8 + 7));
    }

    [Test]
    public async Task A_sum_is_made_in_the_type_the_selector_casts_to()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, At(1, 1.5), At(2, 2.5), At(3, 2.75));
        QueryOptions<Reading> One() => new QueryOptions<Reading>().Where(x => x.SensorId == 1);

        Assert.That(await ReadingRepo(db).SumAsync(x => (long)x.SensorId, One()), Is.EqualTo(3L));
        Assert.That(await ReadingRepo(db).SumAsync(x => (decimal)x.SensorId, One()), Is.EqualTo(3m));
        Assert.That(await ReadingRepo(db).SumAsync(x => (float)x.Value, One()), Is.EqualTo(6.75f));
        var aggregates = (IAggregateReadRepository<Reading>)ReadingRepo(db);
        Assert.That(await aggregates.MaxAsync(x => (long)x.SensorId, One()), Is.EqualTo(1L));
        Assert.That(await aggregates.MinAsync(x => (decimal)x.Value, One().AllowClientEvaluation()), Is.EqualTo(1.5m));
        Assert.That(await aggregates.MaxAsync(x => (float?)x.Value, One()), Is.EqualTo(2.75f));
        Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).SumAsync(x => (int)x.Value, One()), "C# drops the fraction of each row");
        Assert.That(await ReadingRepo(db).SumAsync(x => (int)x.Value, One().AllowClientEvaluation()), Is.EqualTo(1 + 2 + 2));

        var grouped = await ((IGroupedReadRepository<Reading>)ReadingRepo(db)).GroupByAsync(x => x.SensorId, g => new { g.Key, Sum = (int)g.Sum(x => x.Value) });
        Assert.That(grouped.Single().Sum, Is.EqualTo(6), "6.75, cast");
        Assert.That((await ReadingRepo(db).GetAllAsync(new QueryOptions<Reading>().Where(x => x.SensorId == 1 && (int)x.Value == 2).AllowClientEvaluation())).Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task A_stream_and_a_mapped_read_take_the_customization_too()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        var options = Sensor(readings => readings.OrderByDescending(x => x.At).Take(2));

        var streamed = new List<DateTime>();
        await foreach (var row in ((IStreamingReadRepository<Reading>)ReadingRepo(db)).GetStreamAsync(options))
        {
            streamed.Add(row.At);
        }

        Assert.That(streamed, Is.EqualTo(new[] { Utc(9), Utc(8) }));
        Assert.That(await ReadingRepo(db).GetMappedAsync(x => x.Value, options), Is.EqualTo(new[] { 9d, 8d }));
        Assert.ThrowsAsync<NotSupportedException>(() => ((IContinuationReadRepository<Reading>)ReadingRepo(db)).GetPageAsync(2, null, options));
    }

    [Test]
    public async Task AllAsync_over_a_clustering_key_asks_the_cluster_for_one_row_beyond_the_bound()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        QueryOptions<Reading> One() => new QueryOptions<Reading>().Where(x => x.SensorId == 1);
        using var executed = new ExecutedCql();

        Assert.That(await ReadingRepo(db).AllAsync(x => x.At >= Utc(0), One()), Is.True);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.At > Utc(0), One()), Is.False);
        Assert.That(await ReadingRepo(db).AllAsync(x => Utc(8) >= x.At, One()), Is.False);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.At >= Utc(0) && x.At <= Utc(9), One()), Is.True);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.At < Utc(5), Sensor(readings => readings.Where(x => x.Value < 5)).AllowFiltering()), Is.True);

        Assert.That(executed.Statements.Select(entry => entry.Cql).Where(cql => cql.StartsWith("SELECT", StringComparison.Ordinal)),
            Is.Not.Empty.And.All.Contains("LIMIT"), "one row at most answers each");
    }

    [Test]
    public async Task AllAsync_of_what_CQL_cannot_negate_needs_the_opt_in()
    {
        using var db = await NewSchemaAsync();
        await Seed(db, Ten);
        QueryOptions<Reading> One() => new QueryOptions<Reading>().Where(x => x.SensorId == 1);

        var refused = Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).AllAsync(x => x.Value >= 0, One()));
        Assert.That(refused!.Message, Does.Contain("x.Value >= 0").And.Contain("AllowClientEvaluation()"));
        Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).AllAsync(x => x.At >= Utc(3), One().Where(x => x.At >= Utc(3))),
            "a key takes one lower bound");
        Assert.ThrowsAsync<NotSupportedException>(() => ReadingRepo(db).AllAsync(x => x.At >= Utc(3).AddTicks(1), One()),
            "a timestamp has no room for the ticks");

        using var executed = new ExecutedCql();
        Assert.That(await ReadingRepo(db).AllAsync(x => x.Value >= 0, One().AllowClientEvaluation()), Is.True);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.Value < 9, One().AllowClientEvaluation()), Is.False);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.At >= Utc(3).AddTicks(1), Sensor(readings => readings.Where(x => x.At >= Utc(3))).AllowClientEvaluation()), Is.False);
        Assert.That(await ReadingRepo(db).AllAsync(x => x.Value > 6, Sensor(readings => readings.OrderByDescending(x => x.At).Take(3)).AllowClientEvaluation()), Is.True);

        var statement = executed.Statements.Select(entry => entry.Cql).First(cql => cql.StartsWith("SELECT", StringComparison.Ordinal));
        Assert.That(statement, Does.StartWith("SELECT value FROM").IgnoreCase, "one column, not the row");
    }
}
