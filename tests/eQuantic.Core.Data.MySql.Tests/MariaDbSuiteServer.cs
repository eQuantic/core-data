using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MariaDb;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     The project's one MariaDB, started by the first fixture that asks for it: beside the MySQL one, a server per fixture is
///     load the CI runners do not have. The container goes with the run (Testcontainers' reaper removes it).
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

    /// <summary>The server, or what stopped it from starting.</summary>
    public static Task<(MariaDbContainer? Container, Exception? Error)> ServerAsync() => Server.Value;

    /// <summary>Has the server answer nothing for a while (<see cref="ServerStall" />).</summary>
    /// <param name="length">How long.</param>
    public static async Task<IAsyncDisposable> StallAsync(TimeSpan length) => await ServerStall.BeginAsync((await Server.Value).Container!, length);

    /// <summary>A fresh database with the given services, no migration run.</summary>
    public static async Task<ServiceProvider> NewDatabaseAsync(Action<IServiceCollection> register) => Open(await NewConnectionStringAsync(), register);

    /// <summary>A fresh database, as the string that opens it.</summary>
    public static async Task<string> NewConnectionStringAsync()
    {
        var (container, error) = await Server.Value;
        TestDatabase.EnsureStarted("MariaDB", error);

        var builder = new MySqlConnectionStringBuilder(container!.GetConnectionString())
        {
            UserID = "root",
            // Each test's database has a pool of its own, on a server that takes 151 connections: an idle one is let go.
            ConnectionIdleTimeout = 10,
        };
        var name = "suite_" + Guid.NewGuid().ToString("N");
        await using (var connection = new MySqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {name}";
            await command.ExecuteNonQueryAsync();
        }

        builder.Database = name;
        return builder.ConnectionString;
    }

    /// <summary>The given services over a database there is.</summary>
    public static ServiceProvider Open(string connectionString, Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        services.AddMariaDbDatabase(connectionString, _ => { });
        services.AddMySqlRepositories();
        services.AddMySqlMigrations(typeof(MariaDbSuiteServer).Assembly);
        register(services);
        return services.BuildServiceProvider();
    }
}
