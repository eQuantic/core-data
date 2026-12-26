using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.NegatedFilters.Contract;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     What a negated filter answers over the rows without a value, against a real Cassandra. CQL has no <c>NOT</c>, so the
///     negations are evaluated here, behind the read's opt-in.
/// </summary>
[TestFixture]
public sealed class CassandraNegatedFilterTests : CassandraIntegrationTest
{
    private const string Partition = "all";

    private CassandraTestDatabase? _db;

    [OneTimeTearDown]
    public void DropKeyspace() => _db?.Dispose();

    /// <summary>The keyspace the reads share, which no test writes to.</summary>
    private async Task<IServiceScope> ReadingAsync()
    {
        if (_db is not null)
        {
            return _db.NewScope();
        }

        var database = new CassandraTestDatabase(CassandraTestServer.Host, CassandraTestServer.Port, "ks_" + Guid.NewGuid().ToString("N"),
            model => model
                .Entity<Parcel>(entity => entity.PartitionKey(x => x.Category).ClusteringKey(x => x.Id).Key(x => x.Id))
                .Entity<ParcelItem>(entity => entity.PartitionKey(x => x.Category).ClusteringKey(x => x.Id).Key(x => x.Id)),
            [typeof(SchemaSetupMigration).Assembly]);
        await database.Resolve<IMigrationExecutor>().ApplyAsync(new MigrationBuilder()
            .For<Parcel>(table => table.EnsureCollection())
            .For<ParcelItem>(table => table.EnsureCollection())
            .Operations);
        using (var scope = database.NewScope())
        {
            var rows = NegatedFilterShapes.Rows(Partition);
            await Parcels(scope).AddRangeAsync(rows);
            await scope.ServiceProvider.GetRequiredService<IAsyncRepository<ParcelItem, string>>().AddRangeAsync(rows.SelectMany(row => row.Items!));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        return (_db = database).NewScope();
    }

    private static IAsyncRepository<Parcel, string> Parcels(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Parcel, string>>();

    private static QueryOptions<Parcel> Options(Expression<Func<Parcel, bool>> filter) =>
        new QueryOptions<Parcel>().Where(NegatedFilterShapes.Within(Partition, filter)).AllowFiltering().AllowClientEvaluation();

    /// <summary>Every shape Cassandra takes.</summary>
    public static IEnumerable<NegatedCase> Shapes() => [.. NegatedFilterShapes.Everywhere(), .. NegatedFilterShapes.AcrossARelation(), .. NegatedFilterShapes.AgainstAnotherMember(),
        .. NegatedFilterShapes.OverALossyCast(), .. NegatedFilterShapes.Nullables(), .. NegatedFilterShapes.ComputedPresence(),
        .. NegatedFilterShapes.ThatHoldForANull()];

    [TestCaseSource(nameof(Shapes))]
    public async Task A_negated_filter_answers_as_LINQ_to_Objects_does(NegatedCase negated)
    {
        using var scope = await ReadingAsync();
        var expected = NegatedFilterShapes.Rows(Partition).Where(negated.InMemory).ToList();

        var rows = await Parcels(scope).GetAllAsync(Options(negated.Filter));

        Assert.That(NegatedFilterShapes.Difference(negated.Text, rows.Select(row => row.Id), expected), Is.Null);
        Assert.That(await Parcels(scope).CountAsync(Options(negated.Filter)), Is.EqualTo(expected.Count));
    }

    /// <remarks>Each is negated once more: CQL refuses two lower bounds of one column, which a drawn conjunction may hold.</remarks>
    [Test]
    public async Task Any_negation_of_any_filter_answers_as_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();
        var rows = NegatedFilterShapes.Rows(Partition);
        var wrong = new List<string>();
        foreach (var negated in NegatedFilterShapes.Drawn(NegatedFilterShapes.Atoms, 150))
        {
            var found = await Parcels(scope).GetAllAsync(Options(
                Expression.Lambda<Func<Parcel, bool>>(Expression.Not(negated.Filter.Body), negated.Filter.Parameters)));
            if (NegatedFilterShapes.Difference($"!({negated.Text})", found.Select(row => row.Id), rows.Where(row => !negated.InMemory(row))) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 150 differ:\n{string.Join("\n", wrong.Take(10))}");
    }
}
