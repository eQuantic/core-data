using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.ComputedFilters.Contract;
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

    /// <summary>PostgreSQL has no such operator between floating numbers.</summary>
    protected override IReadOnlySet<string> Refused { get; } = new HashSet<string> { "a remainder of doubles", "a remainder of floating numbers" };

    [Test]
    public async Task The_sessions_of_these_tests_are_not_in_UTC()
    {
        using var scope = await ReadingAsync();

        await using var command = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().CreateCommand("SHOW TimeZone");

        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo("America/Sao_Paulo"));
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
