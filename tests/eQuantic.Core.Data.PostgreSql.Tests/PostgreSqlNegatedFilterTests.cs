using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.NegatedFilters.Contract;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>What a negated filter answers over the rows without a value, against a real PostgreSQL.</summary>
[TestFixture]
public sealed class PostgreSqlNegatedFilterTests : NegatedFilterContract
{
    private readonly List<IDisposable> _databases = [];

    [OneTimeTearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        PostgreSqlTestServer.EnsureAvailable();
        var database = await PostgreSqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }

    /// <summary>
    ///     An upsert names its partial index by the filter's text, which PostgreSQL matches with the index's own predicate: the
    ///     index a migration creates now, and the one created before a negation answered for a null.
    /// </summary>
    [Test]
    public async Task An_upsert_finds_the_partial_index_of_a_negated_filter_in_either_form([Values] bool formerForm)
    {
        var newScope = await SeededAsync();
        Expression<Func<Parcel, bool>> filter = x => !(x.Name == "retired" && x.Kind == 9);
        using (var scope = newScope())
        {
            await Parcels(scope).DeleteManyAsync(x => true);
            if (formerForm)
            {
                await using var command = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                    "CREATE UNIQUE INDEX ux_code ON parcels (code) WHERE NOT ((name = 'retired' AND kind = 9))");
                await command.ExecuteNonQueryAsync();
            }
            else
            {
                await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(new MigrationBuilder()
                    .For<Parcel>(parcel => parcel.Index(x => x.Code, options => options.Unique().Named("ux_code").Filtered(filter))).Operations);
            }
        }

        foreach (var weight in new[] { 1, 2 })
        {
            using var scope = newScope();
            await scope.ServiceProvider.GetRequiredService<IUpsertRepository<Parcel, string>>().UpsertAsync(
                new Parcel { Id = $"new-{weight}", Code = "c", Name = "beta", Kind = 9, Weight = weight }, x => x.Code, conflictFilter: filter);
        }

        using var reading = newScope();
        Assert.That((await Parcels(reading).GetAllAsync()).Select(row => (row.Id, row.Weight)), Is.EqualTo(new[] { ("new-1", (int?)2) }));
    }

    /// <summary>A shelf whose narrow members are written by a converter.</summary>
    private sealed class Shelf : IEntity<Guid>
    {
        public Guid Id { get; set; }

        public short? Level { get; set; }

        public char Aisle { get; set; }

        public Guid GetKey() => Id;

        public void SetKey(Guid key) => Id = key;
    }

    /// <remarks>C# compares a short and a char as ints, which is what the filter's value arrives as.</remarks>
    [Test]
    public async Task A_converter_is_given_the_members_own_type_by_a_filter()
    {
        var newScope = await NewDatabaseAsync(services => services.AddRelationalModel(model => model.Entity<Shelf>(shelf => shelf
            .Converts<short?, string?>(x => x.Level, level => level is null ? null : $"L{level}", text => text is null ? null : short.Parse(text[1..]))
            .Converts(x => x.Aisle, aisle => $"aisle {aisle}", text => text[^1]))));
        using var scope = newScope();
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(new MigrationBuilder().For<Shelf>(shelf => shelf.EnsureCollection()).Operations);
        var shelves = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shelf, Guid>>();
        await shelves.AddRangeAsync([new Shelf { Id = Guid.NewGuid(), Level = 2, Aisle = 'a' }, new Shelf { Id = Guid.NewGuid(), Aisle = 'b' }]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That((await shelves.GetFilteredAsync(x => x.Level == 2)).Select(x => x.Aisle), Is.EqualTo(new[] { 'a' }));
        Assert.That((await shelves.GetFilteredAsync(x => x.Level != 2)).Select(x => x.Aisle), Is.EqualTo(new[] { 'b' }));
        Assert.That((await shelves.GetFilteredAsync(x => x.Aisle == 'b')).Select(x => x.Aisle), Is.EqualTo(new[] { 'b' }));
        Assert.That((await shelves.GetFilteredAsync(x => (x.Level ?? 7) == 7)).Select(x => x.Aisle), Is.EqualTo(new[] { 'b' }));
        Assert.That((await shelves.GetFilteredAsync(x => 2 != (x.Level ?? 7))).Select(x => x.Aisle), Is.EqualTo(new[] { 'b' }));
    }

    /// <summary>A marker of the application's own, which its translation answers null for a text that is not null.</summary>
    private static bool Second(string? text) => text is "y-2" or "beta";

    [Test]
    public async Task A_function_the_application_maps_is_negated_where_the_store_answers_null()
    {
        var newScope = await SeededAsync();
        using var scope = newScope();
        scope.ServiceProvider.GetRequiredService<SqlDialect>().Functions.Map(nameof(Second),
            (column, _) => $"(NULLIF(NULLIF({column}, 'x-1'), 'alpha') IN ('y-2', 'beta'))");

        foreach (var filter in new Expression<Func<Parcel, bool>>[]
                 {
                     x => !Second(x.Code), x => !Second(x.Name), x => !(Second(x.Code) && x.Kind == 1), x => !(Second(x.Name) && x.Kind == 1),
                 })
        {
            var rows = await Parcels(scope).GetFilteredAsync(filter);
            Assert.That(NegatedFilterShapes.Difference(filter.ToString(), rows.Select(row => row.Id), NegatedFilterShapes.Rows().Where(filter.Compile())), Is.Null);
        }
    }
}
