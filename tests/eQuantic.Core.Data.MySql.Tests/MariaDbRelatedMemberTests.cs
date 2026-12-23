using eQuantic.Core.Data.MySql.Extensions;
using eQuantic.Core.Data.RelatedMembers.Suite;
using eQuantic.Core.Data.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MariaDb;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Ordering by and projecting a referenced entity's members, against a real MariaDB (a container of its own).</summary>
[TestFixture]
public sealed class MariaDbRelatedMemberTests : RelatedMemberSuite
{
    private readonly List<ServiceProvider> _databases = [];
    private MariaDbContainer? _container;
    private Exception? _startupError;

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        try
        {
            _container = new MariaDbBuilder().Build();
            await _container.StartAsync();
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

    [TearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> OpenAsync(Action<IServiceCollection> register)
    {
        TestDatabase.EnsureStarted("MariaDB", _startupError);

        var builder = new MySqlConnectionStringBuilder(_container!.GetConnectionString()) { UserID = "root" };
        var name = "related_" + Guid.NewGuid().ToString("N");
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
        services.AddMySqlMigrations(typeof(MariaDbRelatedMemberTests).Assembly);
        register(services);
        var provider = services.BuildServiceProvider();
        _databases.Add(provider);
        return provider.CreateScope;
    }
}
