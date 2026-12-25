using eQuantic.Core.Data.GroupConditions.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Which groups a condition keeps when a key or an aggregate is null, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbGroupConditionTests : GroupConditionContract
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
