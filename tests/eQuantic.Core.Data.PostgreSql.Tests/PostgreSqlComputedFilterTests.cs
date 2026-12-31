using System.Linq.Expressions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>
///     What a filter that computes answers, against a real PostgreSQL whose sessions are not in UTC: the parts of a date are
///     read in UTC all the same.
/// </summary>
[TestFixture]
public sealed class PostgreSqlComputedFilterTests : ComputedFilterContract
{
    private readonly List<IDisposable> _databases = [];

    protected override bool SortsNullsLast => true;

    /// <summary>PostgreSQL orders every text by its database's collation, and is asked for that order over the keys alone.</summary>
    protected override async Task<IComparer<string>> TextOrderAsync(IServiceScope scope, IReadOnlyCollection<string> texts)
    {
        await using var command = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT text FROM unnest($1::text[]) AS text ORDER BY text");
        command.Parameters.Add(new NpgsqlParameter { Value = texts.ToArray() });
        var ranks = new Dictionary<string, int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ranks.Add(reader.GetString(0), ranks.Count);
        }

        return Comparer<string>.Create((left, right) => ranks[left].CompareTo(ranks[right]));
    }

    /// <summary>PostgreSQL has no such operator between floating numbers.</summary>
    protected override IReadOnlySet<string> Refused { get; } = new HashSet<string> { "a remainder of doubles", "a remainder of floating numbers" };

    [Test]
    public async Task The_sessions_of_these_tests_are_not_in_UTC()
    {
        using var scope = await ReadingAsync();

        await using var command = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand("SHOW TimeZone");

        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo("America/Sao_Paulo"));
    }

    /// <summary>An index created when a float was written in its predicate as a decimal is still written so.</summary>
    [Test]
    public async Task An_upsert_finds_the_partial_index_of_a_filter_over_a_float_in_either_form([Values] bool formerForm)
    {
        var newScope = await SeededAsync();
        Expression<Func<Shipment, bool>> filter = x => !(x.Keel > 0.1f) && x.Draft == 0.7f;
        using (var scope = newScope())
        {
            await Shipments(scope).DeleteManyAsync(x => true);
            if (formerForm)
            {
                await using var command = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                    "CREATE UNIQUE INDEX ux_light ON shipments (code) WHERE ((keel <= 0.1 OR keel IS NULL) AND draft = 0.7)");
                await command.ExecuteNonQueryAsync();
            }
            else
            {
                await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(new MigrationBuilder()
                    .For<Shipment>(shipment => shipment.Index(x => x.Code, options => options.Unique().Named("ux_light").Filtered(filter))).Operations);
            }
        }

        foreach (var quantity in new[] { 1, 2 })
        {
            using var scope = newScope();
            var row = ComputedFilterShapes.Rows()[0];
            (row.Id, row.Code, row.Keel, row.Draft, row.Quantity) = ($"light{quantity}", "light", 0.1f, 0.7f, quantity);
            await scope.ServiceProvider.GetRequiredService<IUpsertRepository<Shipment, string>>().UpsertAsync(row, x => x.Code, conflictFilter: filter);
        }

        // A number past any is written in quotes, in either form.
        using (var scope = newScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(new MigrationBuilder()
                .For<Shipment>(shipment => shipment.Index(x => x.Name, options => options.Unique().Named("ux_finite").Filtered(x => x.Keel < float.PositiveInfinity))
                    // The predicate of an index has to fit a page.
                    .Index(x => x.Quantity, options => options.Named("ix_chain").Filtered(x => ((((((float)x.Weight * 0.7f) + 1f) * 1.3f) - 0.5f) * 1.1f) + 1f < 1000f))).Operations);
            var row = ComputedFilterShapes.Rows()[0];
            (row.Id, row.Code, row.Name, row.Keel) = ("finite", "finite", "finite", 0.1f);
            await scope.ServiceProvider.GetRequiredService<IUpsertRepository<Shipment, string>>().UpsertAsync(row, x => x.Name!, conflictFilter: x => x.Keel < float.PositiveInfinity);
        }

        // An index in the former form holds no such row, since 0.7f is not 0.7: each upsert inserts one, as it did.
        using var reading = newScope();
        Assert.That((await Shipments(reading).GetFilteredAsync(x => x.Code == "light")).Select(row => (row.Id, row.Quantity)).Order(),
            Is.EqualTo(formerForm ? new[] { ("light1", 1), ("light2", 2) } : [("light1", 2)]));
    }

    [OneTimeTearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        PostgreSqlTestServer.EnsureAvailable();
        var database = await PostgreSqlTestServer.NewDatabaseAsync(register, "America/Sao_Paulo");
        _databases.Add(database);
        return database.NewScope;
    }

    /// <summary>The day of a local date late in the evening is the next one in UTC, west of it.</summary>
    [Test]
    public async Task A_function_the_application_translates_reads_its_own_date_off_its_clock()
    {
        using var scope = (await SeededAsync())();
        scope.ServiceProvider.GetRequiredService<SqlDialect>().Functions.Map(nameof(Db.Day), (date, _) => $"EXTRACT(DAY FROM {date})");
        var value = new DateTime(2026, 3, 8, 23, 30, 0, DateTimeKind.Local);

        var found = await Shipments(scope).GetFilteredAsync(x => Db.Day(x.ReturnedAt ?? value) == 8);

        Assert.That(found.Select(row => row.Id), Is.EquivalentTo(InMemory().Where(row => (row.ReturnedAt ?? value).Day == 8).Select(row => row.Id)));
    }
}
