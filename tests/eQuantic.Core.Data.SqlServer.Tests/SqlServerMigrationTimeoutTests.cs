using eQuantic.Core.Data.MigrationTimeouts.Suite;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.SqlServer.Extensions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>How long a migration waits, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerMigrationTimeoutTests : MigrationTimeoutSuite
{
    protected override Task<string> NewDatabaseAsync() => SqlServerTestServer.NewConnectionStringAsync();

    protected override void AddDatabase(IServiceCollection services, string connectionString, Action<RelationalModelBuilder> model) =>
        services.AddSqlServerDatabase(connectionString, model);

    protected override string WithCommandTimeout(string connectionString, int seconds) =>
        new SqlConnectionStringBuilder(connectionString) { CommandTimeout = seconds }.ConnectionString;

    protected override string Take(string table) => $"BEGIN TRANSACTION; SELECT COUNT(*) FROM {table} WITH (TABLOCKX, HOLDLOCK)";

    protected override string TakeHistoryName => "BEGIN TRANSACTION; CREATE TABLE _migrations (id int)";

    protected override string Release => "ROLLBACK";

    protected override string CountIndexes(string name) => $"SELECT COUNT(*) FROM sys.indexes WHERE name = '{name}'";

    protected override string SessionId => "SELECT @@SPID";

    protected override string EndSession(string id) => $"KILL {id}";

    protected override async Task<IAsyncDisposable> HoldCatalogueAsync() => LetGoAfterwards(await SqlServerTestServer.StallAsync(Silence));

    protected override Task<IAsyncDisposable> HoldLocksAsync() => HoldCatalogueAsync();
}
