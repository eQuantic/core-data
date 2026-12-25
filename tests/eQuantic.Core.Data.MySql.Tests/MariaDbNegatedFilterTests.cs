using eQuantic.Core.Data.NegatedFilters.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a negated filter answers over the rows without a value, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbNegatedFilterTests : NegatedFilterContract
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
