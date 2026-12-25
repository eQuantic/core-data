using eQuantic.Core.Data.GroupConditions.Contract;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     Which groups a condition keeps when an aggregate is null, against a real Cassandra. CQL has no <c>HAVING</c>, so the
///     condition is evaluated here over what the cluster computed. A key is of the primary key, which is never null.
/// </summary>
[TestFixture]
public sealed class CassandraGroupConditionTests : CassandraIntegrationTest
{
    private CassandraTestDatabase? _db;

    [OneTimeTearDown]
    public void DropKeyspace() => _db?.Dispose();

    /// <summary>The keyspace every test reads, which none writes to.</summary>
    private async Task<IServiceScope> ReadingAsync()
    {
        if (_db is not null)
        {
            return _db.NewScope();
        }

        var database = new CassandraTestDatabase(CassandraTestServer.Host, CassandraTestServer.Port, "ks_" + Guid.NewGuid().ToString("N"),
            model => model.Entity<Load>(entity => entity.PartitionKey(x => x.Route).ClusteringKey(x => x.Id).Key(x => x.Id)),
            [typeof(SchemaSetupMigration).Assembly]);
        await database.Resolve<IMigrationExecutor>().ApplyAsync(new MigrationBuilder().For<Load>(table => table.EnsureCollection()).Operations);
        using (var scope = database.NewScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>().AddRangeAsync(GroupConditionShapes.Rows());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        return (_db = database).NewScope();
    }

    private static IGroupedReadRepository<Load> Loads(IServiceScope scope) =>
        (IGroupedReadRepository<Load>)scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>();

    /// <summary>Every condition over the partition key.</summary>
    public static IEnumerable<GroupCase> Conditions() =>
        [.. GroupConditionShapes.Aggregates(), .. GroupConditionShapes.Sums(), .. GroupConditionShapes.NeverNull()];

    [TestCaseSource(nameof(Conditions))]
    public async Task A_condition_keeps_the_groups_LINQ_to_Objects_keeps(GroupCase condition)
    {
        using var scope = await ReadingAsync();

        Assert.That(await condition.DifferenceAsync(Loads(scope)), Is.Null);
    }

    [Test]
    public async Task Any_condition_keeps_the_groups_LINQ_to_Objects_keeps()
    {
        using var scope = await ReadingAsync();

        await GroupConditionShapes.AssertDrawnAsync(Loads(scope), 300, zones: false);
    }

    [Test]
    public async Task Only_an_average_of_what_may_be_null_counts_its_values()
    {
        using var scope = await ReadingAsync();
        using var executed = new ExecutedCql();

        await Loads(scope).GroupByAsync(x => x.Route, g => new { g.Key, Units = g.Average(x => x.Units), Most = g.Max(x => x.Weight) }, g => g.Count() > 0);
        await Loads(scope).GroupByAsync(x => x.Route, g => new { g.Key }, g => g.Average(x => x.Weight) > 1);

        var statements = executed.On(nameof(Load)).Select(statement => statement.Cql).ToList();
        Assert.That(statements, Has.Count.EqualTo(2));
        Assert.That(statements[0], Does.Not.Contain("COUNT(Units)").IgnoreCase);
        Assert.That(statements[1], Does.Contain("COUNT(Weight)").IgnoreCase);
    }

    [Test]
    public async Task A_group_projects_what_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();

        await GroupConditionShapes.AssertProjectedAsync(Loads(scope));
    }
}
