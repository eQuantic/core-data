using eQuantic.Core.Data.GroupConditions.Contract;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     Which groups a condition keeps when a key or an aggregate is null, against a real MongoDB: whether the member is null
///     or the documents do not have it.
/// </summary>
[TestFixture]
public sealed class MongoGroupConditionTests : MongoIntegrationTest
{
    private readonly Dictionary<bool, MongoTestDatabase> _read = [];

    [OneTimeTearDown]
    public void DropDatabases()
    {
        foreach (var database in _read.Values)
        {
            database.Dispose();
        }
    }

    /// <summary>The database every test reads, which none writes to.</summary>
    private async Task<IServiceScope> ReadingAsync(bool absent)
    {
        if (_read.TryGetValue(absent, out var read))
        {
            return read.NewScope();
        }

        var database = _read[absent] = NewDatabase();
        using (var scope = database.NewScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>().AddRangeAsync(GroupConditionShapes.Rows());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        if (absent)
        {
            var documents = database.Database.GetCollection<BsonDocument>(nameof(Load));
            foreach (var member in new[]
                     {
                         nameof(Load.Zone), nameof(Load.Grade), nameof(Load.Priority), nameof(Load.SentAt), nameof(Load.Fragile), nameof(Load.Weight),
                         nameof(Load.Price), nameof(Load.Volume), nameof(Load.Note),
                     })
            {
                var written = await documents.UpdateManyAsync(new BsonDocument(member, BsonNull.Value), new BsonDocument("$unset", new BsonDocument(member, "")));
                Assert.That(written.ModifiedCount, Is.GreaterThan(0), $"no document held a null {member} to remove");
            }
        }

        return database.NewScope();
    }

    private static IGroupedReadRepository<Load> Loads(IServiceScope scope) =>
        (IGroupedReadRepository<Load>)scope.ServiceProvider.GetRequiredService<IAsyncRepository<Load, string>>();

    /// <summary>Every condition.</summary>
    public static IEnumerable<GroupCase> Conditions() =>
        [.. GroupConditionShapes.Aggregates(), .. GroupConditionShapes.Sums(), .. GroupConditionShapes.NeverNull(), .. GroupConditionShapes.Keys()];

    [Test]
    public async Task A_condition_keeps_the_groups_LINQ_to_Objects_keeps([ValueSource(nameof(Conditions))] GroupCase condition, [Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);

        Assert.That(await condition.DifferenceAsync(Loads(scope)), Is.Null);
    }

    [Test]
    public async Task Any_condition_keeps_the_groups_LINQ_to_Objects_keeps([Values] bool zones, [Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);

        await GroupConditionShapes.AssertDrawnAsync(Loads(scope), 300, zones);
    }

    [Test]
    public async Task A_condition_against_a_limit_that_is_null_keeps_no_group_and_its_negation_every_one([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        int? limit = null;

        var over = await Loads(scope).GroupByAsync(x => x.Route, g => new { g.Key }, g => g.Max(x => x.Weight) > limit || g.Count() <= limit);
        var others = await Loads(scope).GroupByAsync(x => x.Route, g => new { g.Key }, g => !(limit < g.Max(x => x.Weight)));

        Assert.That(over, Is.Empty);
        Assert.That(others, Has.Count.EqualTo(7));
    }

    [Test]
    public async Task A_group_projects_what_LINQ_to_Objects_does([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);

        await GroupConditionShapes.AssertProjectedAsync(Loads(scope));
    }
}
