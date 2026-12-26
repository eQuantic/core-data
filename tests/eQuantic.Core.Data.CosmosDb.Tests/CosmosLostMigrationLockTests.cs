using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     A migration run that loses its lease, against the Cosmos DB emulator paused for longer than the lease lasts. Each
///     test has a database of its own: the history and the migrations' lock are the database's.
/// </summary>
[TestFixture]
public sealed class CosmosLostMigrationLockTests : CosmosIntegrationTest
{
    private Database _database = null!;
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task CreateDatabaseAsync()
    {
        var client = Resolve<CosmosClient>();
        _database = await client.CreateDatabaseAsync("lost_" + Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddSingleton(Resolve<CosmosModel>());
        services.AddSingleton(_database);
        services.AddSingleton(new NamedLockOptions { LeaseDuration = LostMigrationLockScenarios.Lease });
        services.AddCosmosRepositories();
        services.AddCosmosMigrations(source => source.Add<OutlivesItsLockMigration>());
        _provider = services.BuildServiceProvider();
    }

    [TearDown]
    public async Task DropDatabaseAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
            await _database.DeleteAsync();
        }
    }

    [Test]
    public Task A_run_that_loses_the_lock_stops_before_its_next_step() => Scenarios.TheRunStopsBeforeItsNextStep();

    [Test]
    public Task A_run_that_loses_the_lock_records_nothing() => Scenarios.TheRunRecordsNothing();

    [Test]
    public Task A_step_under_way_when_the_lock_is_lost_is_told_to_stop() => Scenarios.TheStepUnderWayIsToldToStop();

    private LostMigrationLockScenarios Scenarios => new(_provider.CreateScope, CosmosTestServer.StallAsync,
        migration => migration.For<CosmosProduct>(product => product.EnsureCollection()));
}
