using eQuantic.Core.Data.Cassandra.Repository;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     An include loads the related rows a read of their entity would return, against a real Cassandra: the global filter
///     goes in the related table's own query where CQL can say it, and asks for the read's opt-ins where it cannot, as a read
///     of that entity does.
/// </summary>
[TestFixture]
public sealed class CassandraIncludeFilterTests : CassandraIntegrationTest
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly ShapeRunner Ana = new() { Name = "ana" };
    private static readonly ShapeRunner Bia = new() { Name = "bia" };
    private static readonly ShapeRun Build = new() { Name = "build" };
    private static readonly ShapeRun Deploy = new() { Name = "deploy" };

    // The secret step is the newest of its run: a limit that counted it would answer one step short.
    private static readonly ShapeStep[] Steps =
    [
        Step(Build, "shown", 1, Ana), Step(Build, "shown", 2, Bia), Step(Build, "shown", 3, Ana), Step(Build, "secret", 4, Ana),
        Step(Deploy, "secret", 5, Bia),
    ];

    private CassandraTestDatabase _db = null!;

    [TearDown]
    public void CloseKeyspace() => (_db as IDisposable)?.Dispose();

    private static ShapeStep Step(ShapeRun run, string status, int minute, ShapeRunner runner) =>
        new() { ShapeRunId = run.Id, Status = status, StartedAt = T0.AddMinutes(minute), RunnerId = runner.Id };

    private async Task SeedAsync(QueryFilters filters)
    {
        _db = new CassandraTestDatabase(CassandraTestServer.Host, CassandraTestServer.Port, "ks_" + Guid.NewGuid().ToString("N"),
            model =>
            {
                TestSchema.Configure(model);
                ReadShapesModel.Configure(model);
            },
            [typeof(SchemaSetupMigration).Assembly], services => services.AddSingleton(filters));
        await _db.Resolve<IMigrationRunner>().RunAsync();
        await _db.Resolve<IMigrationExecutor>().ApplyAsync(ReadShapesModel.Tables);
        await AddAsync(Build, Deploy);
        await AddAsync(Ana, Bia);
        await AddAsync(Steps);
        await AddAsync(new ShapeLog { ShapeStepId = Steps[0].Id, Text = "kept" }, new ShapeLog { ShapeStepId = Steps[0].Id, Text = "noise" });
        await _db.Resolve<CassandraDefaultUnitOfWork>().CommitAsync();
    }

    private async Task AddAsync<TEntity>(params TEntity[] entities) where TEntity : class, IEntity<Guid>
    {
        foreach (var entity in entities)
        {
            await _db.Resolve<IAsyncRepository<TEntity, Guid>>().AddAsync(entity);
        }
    }

    private static QueryOptions<ShapeRun> Runs
    {
        get
        {
            var ids = new List<Guid> { Build.Id, Deploy.Id };
            return new QueryOptions<ShapeRun>().Where(run => ids.Contains(run.Id));
        }
    }

    private async Task<Dictionary<string, ShapeRun>> ReadAsync(QueryOptions<ShapeRun> options) =>
        (await _db.Resolve<IAsyncRepository<ShapeRun, Guid>>().GetAllAsync(options)).ToDictionary(run => run.Name);

    private static IEnumerable<int> Minutes(ShapeRun run) => run.Steps!.Select(step => (int)(step.StartedAt - T0).TotalMinutes);

    [Test]
    public async Task A_collection_is_filtered_on_the_cluster_where_CQL_can_say_the_filter()
    {
        await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Status == "shown"));

        Assert.That(async () => await ReadAsync(Runs.Include(run => run.Steps)),
            Throws.InstanceOf<NotSupportedException>().With.Message.Contains("AllowFiltering"),
            "the filter reads a regular column, which a read of the steps opts into too");

        using var executed = new ExecutedCql();
        var runs = await ReadAsync(Runs.Include(run => run.Steps).AllowFiltering());
        Assert.That(Minutes(runs["build"]), Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(runs["deploy"].Steps, Is.Empty, "a run whose every step is hidden is still read");
        Assert.That(executed.On("shapestep").Single(statement => statement.IsRead).Cql, Does.Contain("Status").IgnoreCase);

        var all = await ReadAsync(Runs.Include(run => run.Steps).IgnoringQueryFilters());
        Assert.That(Minutes(all["build"]), Is.EquivalentTo(new[] { 1, 2, 3, 4 }), "with no filter, the read needs no opt-in");
        Assert.That(Minutes(all["deploy"]), Is.EqualTo(new[] { 5 }));
    }

    /// <summary>A customization is lowered into a read of its own, which must carry the read's word on the global filters.</summary>
    [Test]
    public async Task An_include_of_a_customized_read_is_filtered_unless_the_read_ignores_the_filters()
    {
        await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Status == "shown"));
        QueryOptions<ShapeRun> Customized(Func<IQueryable<ShapeRun>, IQueryable<ShapeRun>> after) =>
            Runs.Include(run => run.Steps).AllowFiltering().AllowClientEvaluation().WithAfterCustomization(after);
        var repository = (IContinuationReadRepository<ShapeRun>)_db.Resolve<IAsyncRepository<ShapeRun, Guid>>();

        foreach (var after in new Func<IQueryable<ShapeRun>, IQueryable<ShapeRun>>[] { runs => runs.Take(5), runs => runs.Where(run => run.Name.Length > 1) })
        {
            var filtered = await ReadAsync(Customized(after));
            Assert.That(Minutes(filtered["build"]), Is.EquivalentTo(new[] { 1, 2, 3 }));
            Assert.That(filtered["deploy"].Steps, Is.Empty);

            var all = await ReadAsync(Customized(after).IgnoringQueryFilters());
            Assert.That(Minutes(all["build"]), Is.EquivalentTo(new[] { 1, 2, 3, 4 }));
            Assert.That(Minutes(all["deploy"]), Is.EqualTo(new[] { 5 }));
        }

        var page = await repository.GetPageAsync(5, options: Customized(runs => runs.Where(run => run.Name == "build")));
        var whole = await repository.GetPageAsync(5, options: Customized(runs => runs.Where(run => run.Name == "build")).IgnoringQueryFilters());
        Assert.That(Minutes(page.Items.Single()), Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(Minutes(whole.Items.Single()), Is.EquivalentTo(new[] { 1, 2, 3, 4 }));
    }

    [Test]
    public async Task A_filter_CQL_cannot_say_asks_for_client_evaluation()
    {
        await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Status != "secret"));

        Assert.That(async () => await ReadAsync(Runs.Include(run => run.Steps)),
            Throws.InstanceOf<NotSupportedException>().With.Message.Contains("AllowClientEvaluation"), "never a step the filter would hide");

        var runs = await ReadAsync(Runs.Include(run => run.Steps).AllowClientEvaluation());
        Assert.That(Minutes(runs["build"]), Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(runs["deploy"].Steps, Is.Empty);
    }

    [TestCase(true, TestName = "A_shape_counts_its_limit_over_the_rows_the_cluster_filters")]
    [TestCase(false, TestName = "A_shape_counts_its_limit_over_the_rows_filtered_client_side")]
    public async Task A_shape_counts_its_limit_over_the_rows_the_filter_lets_through(bool pushed)
    {
        await SeedAsync(pushed
            ? new QueryFilters().For<ShapeStep>(step => step.Status == "shown")
            : new QueryFilters().For<ShapeStep>(step => step.Status != "secret"));

        // Ordered as the steps are clustered: the limit runs on the cluster, unless rows are left to filter after it.
        var newest = await ReadAsync(Runs.AllowFiltering().AllowClientEvaluation()
            .Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));
        var all = await ReadAsync(Runs.IgnoringQueryFilters()
            .Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));

        Assert.That(Minutes(newest["build"]), Is.EqualTo(new[] { 3, 2 }), "the hidden step takes no place in the limit");
        Assert.That(newest["deploy"].Steps, Is.Empty);
        Assert.That(Minutes(all["build"]), Is.EqualTo(new[] { 4, 3 }));
    }

    [Test]
    public async Task A_reference_to_a_hidden_row_stays_null_at_the_end_of_a_nested_path()
    {
        await SeedAsync(new QueryFilters()
            .For<ShapeStep>(step => step.Status != "secret")
            .For<ShapeRunner>(runner => runner.Name != "bia"));

        var runs = await ReadAsync(Runs.Include("Steps.Runner").AllowClientEvaluation());
        var all = await ReadAsync(Runs.Include("Steps.Runner").IgnoringQueryFilters());

        Assert.That(runs["build"].Steps!.OrderBy(step => step.StartedAt).Select(step => step.Runner?.Name), Is.EqualTo(new[] { "ana", null, "ana" }));
        Assert.That(runs["deploy"].Steps, Is.Empty);
        Assert.That(all["build"].Steps!.OrderBy(step => step.StartedAt).Select(step => step.Runner?.Name),
            Is.EqualTo(new[] { "ana", "bia", "ana", "ana" }));
        Assert.That(all["deploy"].Steps!.Select(step => step.Runner?.Name), Is.EqualTo(new[] { "bia" }));
    }

    [Test]
    public async Task A_nested_collection_is_filtered()
    {
        await SeedAsync(new QueryFilters().For<ShapeLog>(log => log.Text != "noise"));

        var runs = await ReadAsync(Runs.Include("Steps.Logs").AllowClientEvaluation());

        Assert.That(runs["build"].Steps!.SelectMany(step => step.Logs!).Select(log => log.Text), Is.EqualTo(new[] { "kept" }));
    }

    /// <summary>
    ///     A tenant that includes its rows by the column their global filter tests: CQL restricts a column once, and the
    ///     include has the parents' keys on it already.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_global_filter_on_the_foreign_key_itself_filters_an_include(bool several)
    {
        var tenant = Build.Id;
        var tenants = new List<Guid> { tenant, Guid.NewGuid() };
        await SeedAsync(several
            ? new QueryFilters().For<ShapeStep>(step => tenants.Contains(step.ShapeRunId))
            : new QueryFilters().For<ShapeStep>(step => step.ShapeRunId == tenant));

        var runs = await ReadAsync(Runs.Include(run => run.Steps));
        var none = await ReadAsync(new QueryOptions<ShapeRun>().Where(run => run.Id == Deploy.Id).Include(run => run.Steps));

        Assert.That(Minutes(runs["build"]), Is.EquivalentTo(new[] { 1, 2, 3, 4 }), "it names the partition, so it needs no opt-in");
        Assert.That(runs["deploy"].Steps, Is.Empty);
        Assert.That(none["deploy"].Steps, Is.Empty, "no key is left to read");
    }

    [Test]
    public async Task A_global_filter_that_crosses_a_relation_filters_an_include()
    {
        await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Runner!.Name == "ana"));

        var runs = await ReadAsync(Runs.Include(run => run.Steps).AllowFiltering().AllowClientEvaluation());

        Assert.That(Minutes(runs["build"]), Is.EquivalentTo(new[] { 1, 3, 4 }));
        Assert.That(runs["deploy"].Steps, Is.Empty);
    }
}
