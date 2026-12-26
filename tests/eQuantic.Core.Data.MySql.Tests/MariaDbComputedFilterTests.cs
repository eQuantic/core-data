using eQuantic.Core.Data.ComputedFilters.Contract;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a filter that computes answers, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbComputedFilterTests : MySqlFamilyComputedFilterTests
{
    private readonly List<ServiceProvider> _databases = [];
    private Func<string, ServiceProvider> _open = null!;
    private string _connectionString = null!;

    [OneTimeTearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        (_connectionString, _open) = (await MariaDbSuiteServer.NewConnectionStringAsync(), text => MariaDbSuiteServer.Open(text, register));
        var database = _open(_connectionString);
        _databases.Add(database);
        return database.CreateScope;
    }

    protected override IServiceScope Reopened(MySqlDateTimeKind kind)
    {
        var database = _open(new MySqlConnectionStringBuilder(_connectionString) { DateTimeKind = kind }.ConnectionString);
        _databases.Add(database);
        return database.CreateScope();
    }
}
