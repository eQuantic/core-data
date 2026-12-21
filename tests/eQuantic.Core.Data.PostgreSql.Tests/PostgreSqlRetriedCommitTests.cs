using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A versioned row.</summary>
public sealed class Balance : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public int Amount { get; set; }

    [Modeling.ConcurrencyToken]
    public int Version { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     Proves, against a <c>COMMIT</c> PostgreSQL itself refuses with a transient error, that a retried commit writes against
///     the version each row still holds. A deferred constraint trigger raises the serialization failure, so the statements
///     succeed and the <c>COMMIT</c> is what fails; a sequence, which no rollback takes back, counts the attempts.
/// </summary>
[TestFixture]
public sealed class PostgreSqlRetriedCommitTests : PostgreSqlIntegrationTest
{
    private PostgreSqlTestDatabase _db = null!;

    [SetUp]
    public async Task CreateDatabase()
    {
        _db = await PostgreSqlTestServer.NewDatabaseAsync(services =>
        {
            services.AddRelationalModel(model => model.Entity<Balance>(balance => balance.Table("balances")));
            services.AddRelationalResilience(options =>
            {
                options.RetryCommits = true;
                options.MaxRetries = 2;
                options.BaseDelay = TimeSpan.FromMilliseconds(1);
            });
        });
        var builder = new MigrationBuilder();
        builder.For<Balance>(balance => balance.EnsureCollection());
        await _db.Resolve<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    /// <summary>Has the first <paramref name="attempts" /> rows checked at a <c>COMMIT</c> fail it with a serialization failure.</summary>
    private Task FailCommitsAsync(int attempts) => ExecuteAsync(
        $"""
         CREATE SEQUENCE commit_attempts;
         CREATE FUNCTION fail_commit() RETURNS trigger LANGUAGE plpgsql AS $$
         BEGIN
             IF nextval('commit_attempts') <= {attempts} THEN
                 RAISE EXCEPTION 'could not serialize access' USING ERRCODE = 'serialization_failure';
             END IF;
             RETURN NULL;
         END $$;
         CREATE CONSTRAINT TRIGGER fail_commit AFTER UPDATE ON balances
             DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION fail_commit();
         """);

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _db.Resolve<DbDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> AttemptsAsync()
    {
        await using var command = _db.Resolve<DbDataSource>().CreateCommand("SELECT last_value FROM commit_attempts");
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<(Balance First, Balance Second)> StageTwoAsync(IServiceScope scope)
    {
        var first = new Balance { Amount = 1 };
        var second = new Balance { Amount = 2 };
        var repository = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Balance, Guid>>();
        await repository.AddAsync(first);
        await repository.AddAsync(second);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        first.Amount = 10;
        second.Amount = 20;
        await repository.ModifyAsync(first);
        await repository.ModifyAsync(second);
        return (first, second);
    }

    private async Task<Balance> StoredAsync(Guid id)
    {
        using var scope = _db.NewScope();
        return (await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Balance, Guid>>().GetAsync(id))!;
    }

    [Test]
    public async Task A_commit_the_store_fails_once_is_written_by_its_retry()
    {
        using var scope = _db.NewScope();
        var (first, second) = await StageTwoAsync(scope);
        await FailCommitsAsync(attempts: 1);

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That(await AttemptsAsync(), Is.EqualTo(3), "one row failed the first COMMIT, and two passed the second");
        foreach (var (entity, amount) in new[] { (first, 10), (second, 20) })
        {
            var stored = await StoredAsync(entity.Id);
            Assert.That(stored.Amount, Is.EqualTo(amount), "the retry wrote the row");
            Assert.That(stored.Version, Is.EqualTo(1));
            Assert.That(entity.Version, Is.EqualTo(1), "the entity carries the version its row holds");
        }
    }

    [Test]
    public async Task A_commit_the_store_always_fails_reports_the_store_s_error_and_leaves_the_versions()
    {
        using var scope = _db.NewScope();
        var (first, second) = await StageTwoAsync(scope);
        await FailCommitsAsync(attempts: 100);

        Assert.That(() => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(),
            Throws.InstanceOf<PostgresException>().With.Property(nameof(PostgresException.SqlState)).EqualTo("40001"));

        Assert.That(await AttemptsAsync(), Is.EqualTo(3), "the first attempt and its two retries each reached the COMMIT");
        Assert.That(new[] { first.Version, second.Version }, Is.All.Zero, "nothing was written, so nothing moved on");
        Assert.That((await StoredAsync(first.Id)).Amount, Is.EqualTo(1));
    }
}
