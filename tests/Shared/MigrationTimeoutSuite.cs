using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Relational.Migration;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MigrationTimeouts.Suite;

/// <summary>A row of the table the steps of these tests wait for.</summary>
public sealed class Cargo : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string? Note { get; set; }

    public int Weight { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The same table before the weight joined the model.</summary>
public sealed class CargoBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string? Note { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The table a migration of these tests creates before the step that waits.</summary>
public sealed class Deck : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     A migration whose steps a test states. The assembly scan of every other test database finds it too, builds it with
///     no steps and records it empty.
/// </summary>
/// <param name="steps">The steps, or none.</param>
[Migration("Stated by a test", 2026, 12, 26, 12, 0, 0)]
public sealed class StatedMigration(Action<IMigrationBuilder>? steps) : Data.Migration.Migration
{
    public StatedMigration()
        : this(null)
    {
    }

    public override void Up(IMigrationBuilder migration) => steps?.Invoke(migration);
}

/// <summary>Something a session of the server keeps the others from, until it is disposed.</summary>
/// <param name="connection">The session's own connection.</param>
/// <param name="release">The statement that lets go.</param>
public sealed class Held(DbConnection connection, string release) : IAsyncDisposable
{
    private Task? _released;
    private bool _closed;

    /// <summary>Lets go after <paramref name="length" />, without waiting for it here.</summary>
    /// <param name="length">How long it is held from now.</param>
    public Held For(TimeSpan length)
    {
        _released = Task.Run(async () =>
        {
            await Task.Delay(length);
            await ReleaseAsync();
        });
        return this;
    }

    private async Task ReleaseAsync()
    {
        await using var command = connection.CreateCommand();
        command.CommandText = release;
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await (_released ??= ReleaseAsync());
        if (!_closed)
        {
            _closed = true;
            await connection.DisposeAsync();
        }
    }
}

/// <summary>A database of the engine under test, and what these tests do to it.</summary>
public abstract class MigrationDatabaseSuite
{
    private readonly List<ServiceProvider> _providers = [];
    private readonly ConcurrentBag<IAsyncDisposable> _held = [];

    /// <summary>How long a client that will not wait waits.</summary>
    protected const int Impatience = 1;

    /// <summary>How long what a step needs is held.</summary>
    protected static readonly TimeSpan Late = TimeSpan.FromSeconds(2.5);

    /// <summary>The test's own database, opened by a client that waits a minute.</summary>
    protected string Database { get; private set; } = "";

    /// <summary>Creates a database, and answers the string that opens it.</summary>
    protected abstract Task<string> NewDatabaseAsync();

    /// <summary>Registers the engine's database.</summary>
    protected abstract void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model);

    /// <summary>The same connection string with another command timeout, in seconds.</summary>
    protected abstract string WithCommandTimeout(string connectionString, int seconds);

    /// <summary>The entities of the tests.</summary>
    protected abstract void Model(RelationalModelBuilder model);

    [SetUp]
    public async Task CreateDatabaseAsync() => Database = WithCommandTimeout(await NewDatabaseAsync(), 60);

    /// <summary>What a failed test left held is let go here: some of it would stop the whole server, and every test after it.</summary>
    [TearDown]
    public async Task CloseDatabaseAsync()
    {
        while (_held.TryTake(out var held))
        {
            await held.DisposeAsync();
        }

        _providers.ForEach(provider => provider.Dispose());
        _providers.Clear();
    }

    /// <summary>An application over the database.</summary>
    protected ServiceProvider Open(string connectionString, Action<IMigrationBuilder>? steps = null, RelationalMigrationOptions? options = null)
    {
        var services = new ServiceCollection();
        AddDatabase(services, connectionString, Model);
        services.AddRelationalMigrations(source => source.Add(new StatedMigration(steps)));
        if (options is not null)
        {
            services.AddSingleton(options);
        }

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    protected static async Task<int> RunAsync(ServiceProvider application, CancellationToken cancellationToken = default)
    {
        using var scope = application.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMigrationRunner>().RunAsync(cancellationToken);
    }

    /// <summary>Applies steps as another tool would: outside the runner and its history.</summary>
    protected async Task PrepareAsync(Action<IMigrationBuilder> steps)
    {
        var builder = new MigrationBuilder();
        steps(builder);
        using var scope = Open(Database).CreateScope();
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    protected async Task<bool> RecordedAsync()
    {
        using var scope = Open(Database).CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMigrationHistory>().GetAppliedIdsAsync()).Count > 0;
    }

    protected Task<DbConnection> ConnectAsync() => ConnectAsync(Open(Database));

    private static async Task<DbConnection> ConnectAsync(ServiceProvider application) =>
        await application.GetRequiredService<DbDataSource>().OpenConnectionAsync();

    protected async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = await ConnectAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    protected async Task<bool> AnyAsync(string countSql) => Convert.ToInt64(await ScalarAsync(countSql)) > 0;

    /// <summary>Has a session of its own take something, with statements that leave it taken.</summary>
    protected async Task<Held> HoldAsync(string take, string release)
    {
        var connection = await ConnectAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = take;
        await command.ExecuteNonQueryAsync();
        return LetGoAfterwards(new Held(connection, release));
    }

    /// <summary>Has the end of the test wait for something to be let go, whatever the test does with it.</summary>
    protected T LetGoAfterwards<T>(T held)
        where T : IAsyncDisposable
    {
        _held.Add(held);
        return held;
    }
}

/// <summary>
///     How long a migration waits for its commands, against a real server: longer than the application waits for a query, as
///     long as the application says for migrations, and never less than its connection string says. The same on every
///     relational engine.
/// </summary>
public abstract class MigrationTimeoutSuite : MigrationDatabaseSuite
{
    /// <summary>What keeps every other session from the table until <see cref="Release" />.</summary>
    protected abstract string Take(string table);

    /// <summary>What keeps the history's table from being created until <see cref="Release" />.</summary>
    protected abstract string TakeHistoryName { get; }

    /// <summary>What lets go of what a session took.</summary>
    protected abstract string Release { get; }

    /// <summary>The number of indexes of that name in the database.</summary>
    protected abstract string CountIndexes(string name);

    /// <summary>The query that answers a session's own id.</summary>
    protected abstract string SessionId { get; }

    /// <summary>The statement that ends another session.</summary>
    protected abstract string EndSession(string id);

    /// <summary>Keeps the server from answering what a session asks of its catalogue, for longer than the connection string allows.</summary>
    protected abstract Task<IAsyncDisposable> HoldCatalogueAsync();

    /// <summary>Keeps the server from answering a session that asks for the run's lock, for longer than the connection string allows.</summary>
    protected abstract Task<IAsyncDisposable> HoldLocksAsync();

    protected override void Model(RelationalModelBuilder model) => model
        .Entity<Cargo>(cargo => cargo.Table("cargo"))
        .Entity<CargoBefore>(cargo => cargo.Table("cargo"))
        .Entity<Deck>(deck => deck.Table("decks"));

    /// <summary>
    ///     How long a server that is stalled answers nothing: longer than a command's second and what MySQL's driver then gives
    ///     the server to say it was cancelled, which is 2 more. A stall that ends before is not noticed.
    /// </summary>
    protected static readonly TimeSpan Silence = TimeSpan.FromSeconds(5);

    private string Impatient => WithCommandTimeout(Database, Impatience);

    private Task CreateCargoAsync() => PrepareAsync(migration => migration.For<Cargo>(cargo => cargo.EnsureCollection()));

    /// <summary>Two steps, the second of which needs the table for itself.</summary>
    private static void DeckThenIndex(IMigrationBuilder migration) => migration
        .For<Deck>(deck => deck.EnsureCollection())
        .For<Cargo>(cargo => cargo.Index(x => x.Weight));

    private async Task AssertAppliedAsync(string index = "ix_cargo_weight")
    {
        Assert.That(await RecordedAsync(), Is.True, "the migration is recorded");
        Assert.That(await AnyAsync(CountIndexes(index)), Is.True, "its step was made");
    }

    [Test]
    public async Task A_step_waits_longer_than_the_connection_string_says()
    {
        await CreateCargoAsync();
        await using var held = (await HoldAsync(Take("cargo"), Release)).For(Late);

        Assert.That(await RunAsync(Open(Impatient, DeckThenIndex)), Is.EqualTo(1));

        await AssertAppliedAsync();
    }

    [Test]
    public async Task A_command_a_run_step_makes_waits_as_long()
    {
        await CreateCargoAsync();
        await using var held = (await HoldAsync(Take("cargo"), Release)).For(Late);

        await RunAsync(Open(Impatient, migration => migration.Run(async (context, cancellationToken) =>
        {
            await using var command = context.AsRelational().CreateCommand("CREATE INDEX ix_by_hand ON cargo (weight)");
            await command.ExecuteNonQueryAsync(cancellationToken);
        })));

        await AssertAppliedAsync("ix_by_hand");
    }

    [Test]
    public async Task The_history_waits_as_long_to_be_created()
    {
        await CreateCargoAsync();
        await using var held = (await HoldAsync(TakeHistoryName, Release)).For(Late);

        Assert.That(await RunAsync(Open(Impatient, DeckThenIndex)), Is.EqualTo(1));

        await held.DisposeAsync();
        await AssertAppliedAsync();
    }

    [Test]
    public async Task The_history_waits_as_long_to_be_read_and_written()
    {
        await CreateCargoAsync();
        using (var scope = Open(Database).CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMigrationHistory>().EnsureCreatedAsync();
        }

        Held? again = null;
        await using (var held = (await HoldAsync(Take("_migrations"), Release)).For(Late))
        {
            Assert.That(await RunAsync(Open(Impatient, migration =>
            {
                DeckThenIndex(migration);
                // The last step: what comes after it is the record.
                migration.Run(async (_, _) => again = (await HoldAsync(Take("_migrations"), Release)).For(Late));
            })), Is.EqualTo(1));
        }

        await again!.DisposeAsync();
        await AssertAppliedAsync();
    }

    [Test]
    public async Task The_catalogue_a_step_reads_is_waited_for_as_long()
    {
        await PrepareAsync(migration => migration.For<CargoBefore>(cargo => cargo.EnsureCollection()));
        IAsyncDisposable? held = null;

        await RunAsync(Open(Impatient, migration => migration
            .Run(async (_, _) => held = await HoldCatalogueAsync())
            .For<Cargo>(cargo => cargo.AddField(x => x.Weight))));

        await held!.DisposeAsync();
        Assert.That(await RecordedAsync(), Is.True);
        Assert.That(await ScalarAsync("SELECT COUNT(weight) FROM cargo"), Is.EqualTo(0), "the column is there");
    }

    [Test]
    public async Task The_runs_lock_is_asked_for_as_long()
    {
        await CreateCargoAsync();
        var application = Open(Impatient, DeckThenIndex);
        // Leaves a connection in the pool, so the first thing the run sends is the question.
        await using (await application.GetRequiredService<DbDataSource>().OpenConnectionAsync())
        {
        }

        await using (await HoldLocksAsync())
        {
            Assert.That(await RunAsync(application), Is.EqualTo(1));
        }

        await AssertAppliedAsync();
    }

    [Test]
    public async Task The_applications_own_timeout_stands_and_the_migration_runs_again()
    {
        await CreateCargoAsync();
        var application = Open(Database, DeckThenIndex, new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromSeconds(Impatience) });
        await using (await HoldAsync(Take("cargo"), Release))
        {
            var clock = Stopwatch.StartNew();
            Assert.That(() => RunAsync(application), Throws.InstanceOf<DbException>());
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "far sooner than the minute the connection string allows");
        }

        Assert.That(await RecordedAsync(), Is.False);

        Assert.That(await RunAsync(application), Is.EqualTo(1));
        await AssertAppliedAsync();
    }

    [TestCase(1, null, 600, TestName = "A connection string that says less gives way to the default")]
    [TestCase(1200, null, 1200, TestName = "A connection string that says more stands")]
    [TestCase(0, null, 0, TestName = "A connection string that says no limit stands")]
    [TestCase(1200, 45d, 45, TestName = "An option that says less stands")]
    [TestCase(0, 45d, 45, TestName = "An option stands over no limit")]
    [TestCase(30, 1.5d, 2, TestName = "Part of a second counts as a whole one")]
    [TestCase(30, -0.001d, 0, TestName = "An option can say no limit")]
    [TestCase(30, 2147483d, 2147483, TestName = "The longest option is one the driver takes")]
    public async Task What_a_command_of_a_migration_waits(int connectionString, double? option, int expected)
    {
        int? given = null;
        await RunAsync(Open(WithCommandTimeout(Database, connectionString), migration => migration.Run(async (context, cancellationToken) =>
        {
            await using var command = context.AsRelational().CreateCommand("SELECT 1");
            given = command.CommandTimeout;
            await command.ExecuteScalarAsync(cancellationToken);
        }), option is { } seconds ? new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromSeconds(seconds) } : null));

        Assert.That(given, Is.EqualTo(expected));
    }

    [Test]
    public async Task The_wait_for_another_runner_outlasts_the_timeout()
    {
        await CreateCargoAsync();
        var options = new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromSeconds(Impatience) };
        var started = new TaskCompletionSource();
        var first = RunAsync(Open(Database, migration =>
        {
            migration.Run(async (_, cancellationToken) =>
            {
                started.SetResult();
                await Task.Delay(Late, cancellationToken);
            });
            DeckThenIndex(migration);
        }, options));
        await started.Task;

        Assert.That(await RunAsync(Open(Database, DeckThenIndex, options)), Is.Zero, "the other runner applied it");
        Assert.That(await first, Is.EqualTo(1));
    }

    [Test]
    public async Task A_run_whose_connection_is_lost_says_what_happened()
    {
        await CreateCargoAsync();

        Assert.That(() => RunAsync(Open(Database, migration =>
        {
            migration.Run(async (context, cancellationToken) =>
            {
                await using var command = context.AsRelational().CreateCommand(SessionId);
                await ScalarAsync(EndSession(Convert.ToString(await command.ExecuteScalarAsync(cancellationToken))!));
            });
            DeckThenIndex(migration);
        })), Throws.InstanceOf<DbException>());

        Assert.That(await RecordedAsync(), Is.False);
    }
}
