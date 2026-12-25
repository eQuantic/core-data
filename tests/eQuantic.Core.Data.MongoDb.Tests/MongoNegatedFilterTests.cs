using eQuantic.Core.Data.NegatedFilters.Contract;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     What a negated filter answers over the documents without a value, against a real MongoDB: whether the member is null
///     or the document does not have it.
/// </summary>
[TestFixture]
public sealed class MongoNegatedFilterTests : MongoIntegrationTest
{
    private readonly List<MongoTestDatabase> _databases = [];
    private readonly Dictionary<bool, MongoTestDatabase> _read = [];

    [OneTimeTearDown]
    public void DropDatabases() => _databases.ForEach(database => database.Dispose());

    private async Task<MongoTestDatabase> SeededAsync(bool absent)
    {
        var database = NewDatabase();
        _databases.Add(database);
        using var scope = database.NewScope();
        var rows = NegatedFilterShapes.Rows();
        await Parcels(scope).AddRangeAsync(rows);
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<ParcelItem, string>>().AddRangeAsync(rows.SelectMany(row => row.Items!));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        if (absent)
        {
            await RemoveNullsAsync(database.Database.GetCollection<BsonDocument>(nameof(Parcel)), nameof(Parcel.Name), nameof(Parcel.Weight), nameof(Parcel.Grade),
                nameof(Parcel.Fragile), nameof(Parcel.Alias));
            await RemoveNullsAsync(database.Database.GetCollection<BsonDocument>(nameof(ParcelItem)), nameof(ParcelItem.Label));
        }

        return database;
    }

    private static async Task RemoveNullsAsync(IMongoCollection<BsonDocument> documents, params string[] members)
    {
        foreach (var member in members)
        {
            var written = await documents.UpdateManyAsync(new BsonDocument(member, BsonNull.Value), new BsonDocument("$unset", new BsonDocument(member, "")));
            Assert.That(written.ModifiedCount, Is.GreaterThan(0), $"no document held a null {member} to remove");
        }
    }

    /// <summary>The database the reads share, which no test writes to.</summary>
    private async Task<IServiceScope> ReadingAsync(bool absent) =>
        (_read.TryGetValue(absent, out var database) ? database : _read[absent] = await SeededAsync(absent)).NewScope();

    private static IAsyncRepository<Parcel, string> Parcels(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Parcel, string>>();

    /// <summary>Every shape MongoDB takes.</summary>
    public static IEnumerable<NegatedCase> Shapes() => [.. NegatedFilterShapes.Everywhere(), .. NegatedFilterShapes.AcrossARelation(), .. NegatedFilterShapes.OutsideSql(), .. NegatedFilterShapes.Nullables()];

    [Test]
    public async Task A_negated_filter_answers_as_LINQ_to_Objects_does([ValueSource(nameof(Shapes))] NegatedCase negated, [Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var expected = NegatedFilterShapes.Rows().Where(negated.InMemory).ToList();

        var rows = await Parcels(scope).GetFilteredAsync(negated.Filter);

        Assert.That(NegatedFilterShapes.Difference(negated.Text, rows.Select(row => row.Id), expected), Is.Null);
        Assert.That(await Parcels(scope).CountAsync(new QueryOptions<Parcel>().Where(negated.Filter)), Is.EqualTo(expected.Count));
    }

    /// <remarks>Over a null alone: the driver holds a member the document does not have unequal to null.</remarks>
    [Test]
    public async Task A_filter_computed_from_HasValue_answers_over_a_null([ValueSource(typeof(NegatedFilterShapes), nameof(NegatedFilterShapes.ComputedPresence))] NegatedCase computed)
    {
        using var scope = await ReadingAsync(absent: false);

        var rows = await Parcels(scope).GetFilteredAsync(computed.Filter);

        Assert.That(NegatedFilterShapes.Difference(computed.Text, rows.Select(row => row.Id), NegatedFilterShapes.Rows().Where(computed.InMemory)), Is.Null);
    }

    /// <remarks>The labels' text orders High, Low, Mid, and has no arithmetic: a default does not turn it into the enum's value.</remarks>
    [Test]
    public async Task An_aggregate_of_an_enum_with_a_default_compares_its_values([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var aggregates = (IAggregateReadRepository<Parcel>)Parcels(scope);

        Assert.That(await aggregates.MinAsync(x => x.Grade ?? ParcelGrade.High), Is.EqualTo(ParcelGrade.Low));
        Assert.That(await aggregates.MaxAsync(x => x.Grade ?? ParcelGrade.Mid), Is.EqualTo(ParcelGrade.High));
        Assert.That(await aggregates.MaxAsync(x => (int)(x.Grade ?? ParcelGrade.Mid)), Is.EqualTo((int)ParcelGrade.High));
        if (!absent)
        {
            // The driver holds a member the document does not have unequal to null, and reads its value.
            Assert.That(await aggregates.MinAsync(x => x.Grade.HasValue ? x.Grade.Value : ParcelGrade.High), Is.EqualTo(ParcelGrade.Low));
        }

        Assert.ThrowsAsync<NotSupportedException>(() => Parcels(scope).SumAsync(x => (int)(x.Grade ?? ParcelGrade.Low)));
        Assert.ThrowsAsync<NotSupportedException>(() => aggregates.AverageAsync(x => (int)(x.Grade ?? ParcelGrade.Low)));
    }

    [Test]
    public async Task Any_negation_of_any_filter_answers_as_LINQ_to_Objects_does([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var rows = NegatedFilterShapes.Rows();
        var wrong = new List<string>();
        foreach (var negated in NegatedFilterShapes.Drawn(NegatedFilterShapes.DocumentAtoms, 300))
        {
            var found = await Parcels(scope).GetFilteredAsync(negated.Filter);
            if (NegatedFilterShapes.Difference(negated.Text, found.Select(row => row.Id), rows.Where(negated.InMemory)) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 300 differ:\n{string.Join("\n", wrong.Take(10))}");
    }

    /// <summary>A few of the shapes the reads test: a write by a filter renders it the same way.</summary>
    public static IEnumerable<NegatedCase> Written() => Shapes().Where(shape => shape.Text
        is "!(a && b)" or "!(a || b)" or "!list.Contains(member)" or "!member.StartsWith(v)" or "!(member > v && b)" or "x.Items.All(a && b)");

    [TestCaseSource(nameof(Written))]
    public async Task A_write_by_a_negated_filter_reaches_the_rows_CSharp_answers(NegatedCase negated)
    {
        var database = await SeededAsync(absent: false);
        var expected = NegatedFilterShapes.Rows().Where(negated.InMemory).ToList();
        using (var scope = database.NewScope())
        {
            Assert.That(await Parcels(scope).UpdateManyAsync(negated.Filter, x => new Parcel { Marked = true }), Is.EqualTo(expected.Count));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using (var scope = database.NewScope())
        {
            var marked = await Parcels(scope).GetFilteredAsync(x => x.Marked);
            Assert.That(NegatedFilterShapes.Difference(negated.Text, marked.Select(row => row.Id), expected), Is.Null);
            Assert.That(await Parcels(scope).DeleteManyAsync(negated.Filter), Is.EqualTo(expected.Count));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using var reading = database.NewScope();
        var left = await Parcels(reading).GetAllAsync();
        Assert.That(NegatedFilterShapes.Difference($"what {negated.Text} left", left.Select(row => row.Id),
            NegatedFilterShapes.Rows().Where(row => !negated.InMemory(row))), Is.Null);
    }
}
