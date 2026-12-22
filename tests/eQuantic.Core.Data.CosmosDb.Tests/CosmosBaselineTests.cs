using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.CosmosDb.Migration;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>What a baseline that changes data would touch.</summary>
public sealed class BaselineProbe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";
}

/// <summary>
///     A baseline that changes data. Its steps are declared only while a test arms it: the assembly scan of every test
///     database finds it too, and records it empty.
/// </summary>
[Migration("Baseline that changes data", 2026, 12, 16, 0, 0, 5, Baseline = true)]
public sealed class DataChangingBaseline : Data.Migration.Migration
{
    internal static readonly AsyncLocal<bool> Armed = new();

    public override void Up(IMigrationBuilder migration)
    {
        if (!Armed.Value)
        {
            return;
        }

        migration.For<BaselineProbe>(probe => probe.EnsureCollection()
            .Update(x => x.Name == "", set => set.Set(x => x.Name, "unnamed")));
    }
}

/// <summary>
///     A migration slow enough for a runner started alongside to read the history meanwhile. Its step is declared only while
///     a test arms it, and counts its runs.
/// </summary>
[Migration("Race", 2026, 12, 16, 0, 0, 6)]
public sealed class RaceMigration : Data.Migration.Migration
{
    internal static readonly AsyncLocal<int[]?> Runs = new();

    public override void Up(IMigrationBuilder migration)
    {
        if (Runs.Value is not { } runs)
        {
            return;
        }

        migration.Run(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref runs[0]);
            await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
        });
    }
}

/// <summary>A baseline holds only ensures, on this engine too: one that changes data is refused before it runs.</summary>
[TestFixture]
public sealed class CosmosBaselineTests : CosmosIntegrationTest
{
    [Test]
    public async Task Two_runners_started_together_apply_each_migration_once()
    {
        var runs = new int[1];
        RaceMigration.Runs.Value = runs;
        // A history of the test's own: the assembly's other migrations, and other tests' runs, stay out of it.
        var history = "race_" + Guid.NewGuid().ToString("N");
        using var first = CosmosTestServer.Provider.CreateScope();
        using var second = CosmosTestServer.Provider.CreateScope();

        CosmosMigrationRunner Runner(IServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<IMigrationExecutor>(),
            new CosmosMigrationHistory(scope.ServiceProvider.GetRequiredService<Microsoft.Azure.Cosmos.Database>(), history), [], new MigrationSource().Add(new RaceMigration()),
            scope.ServiceProvider.GetRequiredService<ILockingUnitOfWork>());

        var results = await Task.WhenAll(Runner(first).RunAsync(), Runner(second).RunAsync());

        Assert.That(results, Is.EquivalentTo(new[] { 1, 0 }), "one runner applies it, the other finds nothing pending");
        Assert.That(runs[0], Is.EqualTo(1), "the migration's step ran once");
    }

    [Test]
    public async Task A_database_without_a_history_has_no_applied_migration()
    {
        var name = "never_" + Guid.NewGuid().ToString("N");
        var database = Resolve<Microsoft.Azure.Cosmos.Database>();

        Assert.That(await new CosmosMigrationHistory(database, name).GetAppliedIdsAsync(), Is.Empty);
        Assert.That(async () => await database.GetContainer(name).ReadContainerAsync(),
            Throws.InstanceOf<Microsoft.Azure.Cosmos.CosmosException>(), "reading it created nothing");
    }

    [Test]
    public void A_baseline_that_changes_data_is_refused()
    {
        DataChangingBaseline.Armed.Value = true;
        var runner = new CosmosMigrationRunner(Resolve<IMigrationExecutor>(), Resolve<IMigrationHistory>(), [],
            new MigrationSource().Add(new DataChangingBaseline()));

        Assert.That(() => runner.RunAsync(), Throws.InvalidOperationException.With.Message.Contain("holds Update"));
    }
}
