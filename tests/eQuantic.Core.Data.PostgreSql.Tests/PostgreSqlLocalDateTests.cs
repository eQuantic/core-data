using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.PostgreSql.Extensions;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Relational.Repository;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A row with a date the store holds as an instant.</summary>
public sealed class Departure : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTime At { get; set; }

    public DateTime? Left { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     A <c>DateTime</c> of kind <c>Local</c> is written and compared as its instant, as a UTC one is. Npgsql sends it as a
///     <c>timestamp</c> otherwise, which the server reads in the session's time zone; the session's zone here is not UTC, so
///     that a process running in UTC tells the two apart as well.
/// </summary>
[TestFixture]
public sealed class PostgreSqlLocalDateTests : PostgreSqlIntegrationTest
{
    private static readonly DateTime Noon = new(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc);

    private PostgreSqlTestDatabase _db = null!;
    private ServiceProvider _abroad = null!;

    [SetUp]
    public async Task CreateDatabase()
    {
        _db = await PostgreSqlTestServer.NewDatabaseAsync(services =>
            services.AddRelationalModel(model => model.Entity<Departure>(_ => { })));
        var builder = new MigrationBuilder();
        builder.For<Departure>(departure => departure.EnsureCollection());
        await _db.Resolve<IMigrationExecutor>().ApplyAsync(builder.Operations);

        var database = new NpgsqlConnectionStringBuilder(PostgreSqlTestServer.AdminConnectionString)
        {
            Database = new NpgsqlConnectionStringBuilder(_db.Resolve<NpgsqlDataSource>().ConnectionString).Database,
            Timezone = "Asia/Kolkata",
        };
        var services = new ServiceCollection();
        services.AddPostgreSqlDatabase(database.ConnectionString, model => model.Entity<Departure>(_ => { }));
        services.AddPostgreSqlRepositories();
        _abroad = services.BuildServiceProvider();
    }

    [TearDown]
    public void DropDatabase()
    {
        _abroad?.Dispose();
        _db?.Dispose();
    }

    private async Task<string?> StoredAsync(string column, Guid id)
    {
        await using var command = _db.Resolve<NpgsqlDataSource>()
            .CreateCommand($"SELECT ({column} AT TIME ZONE 'UTC')::text FROM departure WHERE id = '{id}'");
        return (string?)await command.ExecuteScalarAsync();
    }

    [Test]
    public async Task A_local_date_is_written_as_its_instant()
    {
        var added = new Departure { At = Noon.ToLocalTime() };
        var bulked = new Departure { At = Noon.ToLocalTime(), Left = Noon.AddHours(1).ToLocalTime() };
        await using (var scope = _abroad.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Departure, Guid>>();
            var unitOfWork = (RelationalUnitOfWork)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await repo.AddAsync(added);
            await unitOfWork.CommitAsync();
            await unitOfWork.BulkInsertAsync(new[] { bulked });

            var left = Noon.AddHours(2).ToLocalTime();
            await repo.UpdateManyAsync(x => x.Id == added.Id, x => new Departure { Left = left });
        }

        Assert.That(await StoredAsync("at", added.Id), Is.EqualTo("2026-07-04 12:00:00"), "an entity write");
        Assert.That(await StoredAsync("\"left\"", added.Id), Is.EqualTo("2026-07-04 14:00:00"), "a set-based update");
        Assert.That(await StoredAsync("at", bulked.Id), Is.EqualTo("2026-07-04 12:00:00"), "a bulk insert");
        Assert.That(await StoredAsync("\"left\"", bulked.Id), Is.EqualTo("2026-07-04 13:00:00"), "a bulk insert of a nullable date");
    }

    [Test]
    public async Task A_local_date_is_compared_as_its_instant()
    {
        await using var scope = _abroad.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Departure, Guid>>();
        var departure = new Departure { At = Noon };
        await repo.AddAsync(departure);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        var local = Noon.ToLocalTime();
        Assert.That((await repo.GetFilteredAsync(x => x.At == local)).Select(x => x.Id), Is.EqualTo(new[] { departure.Id }));
        Assert.That(await repo.GetFilteredAsync(x => x.At > local), Is.Empty);
        Assert.That(await repo.GetFilteredAsync(x => x.At < local), Is.Empty);
    }
}
