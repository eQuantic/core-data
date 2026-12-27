using eQuantic.Core.Data.MigrationTimeouts.Suite;
using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.Relational;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>How long a migration waits, on the two engines MySqlConnector speaks to.</summary>
public abstract class MySqlFamilyMigrationTimeoutTests : MigrationTimeoutSuite
{
    protected override string WithCommandTimeout(string connectionString, int seconds) =>
        // Without the reset of a connection the pool hands out: a stalled server is waited for there, before the first command.
        new MySqlConnectionStringBuilder(connectionString) { DefaultCommandTimeout = (uint)seconds, ConnectionReset = false }.ConnectionString;

    protected override string Take(string table) => $"LOCK TABLES {table} WRITE";

    // Neither engine has a table that is not committed yet: every change of the server's waits instead.
    protected override string TakeHistoryName => "FLUSH TABLES WITH READ LOCK";

    protected override string Release => "UNLOCK TABLES";

    protected override string CountIndexes(string name) =>
        $"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND index_name = '{name}'";

    protected override string SessionId => "SELECT CONNECTION_ID()";

    protected override string EndSession(string id) => $"KILL {id}";

    /// <summary>Has the server answer nothing for a while.</summary>
    protected abstract Task<IAsyncDisposable> StallAsync(TimeSpan length);

    protected override async Task<IAsyncDisposable> HoldCatalogueAsync() => LetGoAfterwards(await StallAsync(Silence));

    protected override Task<IAsyncDisposable> HoldLocksAsync() => HoldCatalogueAsync();
}

/// <summary>How long a migration waits, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlMigrationTimeoutTests : MySqlFamilyMigrationTimeoutTests
{
    protected override Task<string> NewDatabaseAsync() => MySqlTestServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMySqlDatabase(connectionString, model);

    protected override Task<IAsyncDisposable> StallAsync(TimeSpan length) => MySqlTestServer.StallAsync(length);
}

/// <summary>How long a migration waits, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbMigrationTimeoutTests : MySqlFamilyMigrationTimeoutTests
{
    protected override Task<string> NewDatabaseAsync() => MariaDbSuiteServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddMariaDbDatabase(connectionString, model);

    protected override Task<IAsyncDisposable> StallAsync(TimeSpan length) => MariaDbSuiteServer.StallAsync(length);
}
