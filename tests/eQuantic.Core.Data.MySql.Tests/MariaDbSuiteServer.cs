using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MariaDb;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     One MariaDB for the suites that take a database per test, started by the first of them. The container goes with the
///     run (Testcontainers' reaper removes it).
/// </summary>
internal static class MariaDbSuiteServer
{
    private static readonly Lazy<Task<(MariaDbContainer? Container, Exception? Error)>> Server = new(StartAsync);

    private static async Task<(MariaDbContainer?, Exception?)> StartAsync()
    {
        MariaDbContainer? container = null;
        try
        {
            container = new MariaDbBuilder().Build();
            await container.StartAsync();
            return (container, null);
        }
        catch (Exception failure)
        {
            return (container, await TestDatabase.DescribeAsync(container, failure));
        }
    }

    /// <summary>A fresh database with the given services, no migration run.</summary>
    public static async Task<ServiceProvider> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var (container, error) = await Server.Value;
        TestDatabase.EnsureStarted("MariaDB", error);

        var builder = new MySqlConnectionStringBuilder(container!.GetConnectionString()) { UserID = "root" };
        var name = "suite_" + Guid.NewGuid().ToString("N");
        await using (var connection = new MySqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {name}";
            await command.ExecuteNonQueryAsync();
        }

        builder.Database = name;
        var services = new ServiceCollection();
        services.AddMariaDbDatabase(builder.ConnectionString, _ => { });
        services.AddMySqlRepositories();
        services.AddMySqlMigrations(typeof(MariaDbSuiteServer).Assembly);
        register(services);
        return services.BuildServiceProvider();
    }
}
