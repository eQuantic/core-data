using eQuantic.Core.Data.ComputedFilters.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a filter that computes answers, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbComputedFilterTests : ComputedFilterContract
{
    private readonly List<ServiceProvider> _databases = [];

    [OneTimeTearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var database = await MariaDbSuiteServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.CreateScope;
    }
}
