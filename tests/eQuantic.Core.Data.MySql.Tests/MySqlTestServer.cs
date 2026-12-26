using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.MySql.Repository;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MySql;
using eQuantic.Core.Data.Relational.Extensions;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>An order entity for the MySQL tests.</summary>
public sealed class SaleOrder : IEntity<Guid>
{
    public Guid Id { get; set; }

    public string Customer { get; set; } = "";

    public string? Status { get; set; }

    public decimal Total { get; set; }

    public int Quantity { get; set; }

    public DateTime CreatedAt { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>An identity-keyed entity: MySQL cannot read the generated key back, and the engine says so.</summary>
public sealed class Ticket : IEntity<long>
{
    public long Id { get; set; }

    public string Label { get; set; } = "";

    public long GetKey() => Id;

    public void SetKey(long key) => Id = key;
}

/// <summary>The relational mapping shared by the integration tests.</summary>
/// <summary>A run's state, stored as its labels by the annotation on the enum.</summary>
[Modeling.EnumType]
public enum RunState
{
    Queued,
    [Modeling.StoredAs("in_progress")]
    InProgress,
    Completed,

    /// <summary>A label a newer version added, which this one does not declare.</summary>
    [Modeling.UnknownLabel]
    Unrecognized,
}

/// <summary>A delivery channel, stored as its labels by the model builder's <c>Enum&lt;Channel&gt;()</c>.</summary>
public enum Channel
{
    Email,
    Sms,
}

/// <summary>A weekday, kept as a plain enum: stored as its number.</summary>
public enum Weekday
{
    Monday = 1,
    Tuesday = 2,
}

/// <summary>Enums stored as labels, JSON members, and members the store fills, beside a client key.</summary>
public sealed class RunRecord : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public RunState State { get; set; }

    public RunState? Previous { get; set; }

    public Channel Channel { get; set; }

    public Weekday Day { get; set; }

    public System.Text.Json.JsonDocument? Payload { get; set; }

    public System.Text.Json.Nodes.JsonNode? Steps { get; set; }

    public System.Text.Json.JsonElement? Meta { get; set; }

    [Modeling.StoreGenerated]
    public long Sequence { get; set; }

    [Modeling.StoreGenerated]
    public DateTime RecordedAt { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A generated key read back with the store-generated members after it (MariaDB: RETURNING).</summary>
public sealed class Receipt : IEntity<long>
{
    public long Id { get; set; }

    public string Note { get; set; } = "";

    public long Number { get; set; }

    public DateTime IssuedAt { get; set; }

    public long GetKey() => Id;

    public void SetKey(long key) => Id = key;
}

internal static class TestSchema
{
    public static void Configure(RelationalModelBuilder builder) => SchemaFidelitySchema.Configure(QueryPredicateSchema.Configure(WriteOutcomeSchema.Configure(builder)))
        .Entity<SaleOrder>(entity => entity.Table("sale_orders"))
        .Entity<Ticket>(entity => entity.Key(x => x.Id, generated: true))
        .Enum<Channel>()
        .Entity<RunRecord>(_ => { });

    /// <summary>MariaDB adds what MySQL has no room for: a generated key beside a member the store numbers too.</summary>
    public static void ConfigureMariaDb(RelationalModelBuilder builder) => Configure(builder
        .Entity<Receipt>(entity => entity
            .Key(x => x.Id, generated: true)
            .Generated(x => x.Number)
            .Generated(x => x.IssuedAt, Modeling.StoreValue.Clock)));
}

/// <summary>The schema migration the runner discovers.</summary>
[Migration("MySQL schema setup", 2026, 1, 1, 0, 0, 0)]
public sealed class SchemaSetupMigration : Data.Migration.Migration
{
    /// <inheritdoc />
    public override void Up(IMigrationBuilder migration) => migration
        .For<SaleOrder>(order => order
            .EnsureCollection()
            .Index(x => x.Customer))
        .For<Ticket>(ticket => ticket
            .EnsureCollection())
        .For<RunRecord>(run => run
            .EnsureCollection());
}

/// <summary>
///     Boots one MySQL container for the whole test run (root user, so per-test databases can be created) and
///     hands each test a fresh, isolated database wired through the provider's own DI registrations.
/// </summary>
[SetUpFixture]
public sealed class MySqlTestServer
{
    private static MySqlContainer? _container;
    private static Exception? _startupError;

    /// <summary>The admin (root) connection string.</summary>
    public static string AdminConnectionString { get; private set; } = "";

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            // local_infile lets the suite exercise the bulk-load path (MySqlBulkCopy rides LOAD DATA LOCAL INFILE).
            _container = new MySqlBuilder().WithUsername("root").WithCommand("--local-infile=1").Build();
            await _container.StartAsync();
            AdminConnectionString = _container.GetConnectionString();
        }
        catch (Exception ex)
        {
            _startupError = await TestDatabase.DescribeAsync(_container, ex);
        }
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Skips the calling test when the container could not start (Docker unavailable).</summary>
    public static void EnsureAvailable()
    {
        TestDatabase.EnsureStarted("MySQL", _startupError);
    }

    /// <summary>Has the server answer nothing for a while (<see cref="ServerStall" />).</summary>
    /// <param name="length">How long.</param>
    public static Task<IAsyncDisposable> StallAsync(TimeSpan length) => ServerStall.BeginAsync(_container!, length);

    /// <summary>Creates a fresh, isolated database with the test model registered.</summary>
    public static async Task<MySqlTestDatabase> NewDatabaseAsync(Action<IServiceCollection>? configure = null) =>
        new(new MySqlConnectionStringBuilder(await NewConnectionStringAsync()) { AllowLoadLocalInfile = true }.ConnectionString, configure);

    /// <summary>A fresh database, as the string that opens it.</summary>
    public static async Task<string> NewConnectionStringAsync()
    {
        EnsureAvailable();
        var name = "db_" + Guid.NewGuid().ToString("N");
        await using var connection = new MySqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE {name}";
        await command.ExecuteNonQueryAsync();
        return new MySqlConnectionStringBuilder(AdminConnectionString) { Database = name }.ConnectionString;
    }
}

/// <summary>Base class that skips a test when the container is unavailable, with shared helpers.</summary>
public abstract class MySqlIntegrationTest
{
    [SetUp]
    public void RequireDocker() => MySqlTestServer.EnsureAvailable();

    /// <summary>A fresh database with the schema migration already applied — ready for repository work.</summary>
    protected static async Task<MySqlTestDatabase> NewSchemaAsync(Action<IServiceCollection>? configure = null)
    {
        var db = await MySqlTestServer.NewDatabaseAsync(configure);
        await db.Resolve<IMigrationRunner>().RunAsync();
        return db;
    }

    protected static IAsyncRepository<SaleOrder, Guid> OrderRepo(MySqlTestDatabase db) =>
        db.Resolve<IAsyncRepository<SaleOrder, Guid>>();

    protected static MySqlDefaultUnitOfWork Uow(MySqlTestDatabase db) =>
        db.Resolve<MySqlDefaultUnitOfWork>();

    /// <summary>Stages the orders and flushes them through the unit of work.</summary>
    protected static async Task Seed(MySqlTestDatabase db, params SaleOrder[] orders)
    {
        var repo = OrderRepo(db);
        foreach (var order in orders)
        {
            await repo.AddAsync(order);
        }

        await Uow(db).CommitAsync();
    }
}

/// <summary>A single test's database, with the provider's services registered and a resolution scope open.</summary>
public sealed class MySqlTestDatabase : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    /// <summary>What it was opened with.</summary>
    public string ConnectionString { get; }

    public MySqlTestDatabase(string connectionString, Action<IServiceCollection>? configure)
    {
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        // A module's own mappings, contributed before the database: the appointments' table composes into its model.
        services.AddRelationalModel(model => MomentSchema.Configure(model));
        services.AddRelationalModel(model => JsonTextSchema.Configure(model));
        services.AddRelationalModel(model => ScalarListSchema.Configure(model));
        services.AddRelationalModel(model => RowClaimSchema.Configure(model));
        services.AddMySqlDatabase(connectionString, model => TestSchema.Configure(ReadShapesSchema.Configure(model)));
        services.AddMySqlRepositories();
        services.AddMySqlMigrations(typeof(TestSchema).Assembly);
        configure?.Invoke(services);

        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
    }

    public T Resolve<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    /// <summary>A scope of its own — its own unit of work — over the same database.</summary>
    public IServiceScope NewScope() => _provider.CreateScope();

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }
}
