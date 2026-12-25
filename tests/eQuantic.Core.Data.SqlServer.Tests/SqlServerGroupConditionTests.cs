using eQuantic.Core.Data.GroupConditions.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>Which groups a condition keeps when a key or an aggregate is null, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerGroupConditionTests : GroupConditionContract
{
    private readonly List<IDisposable> _databases = [];

    [OneTimeTearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        SqlServerTestServer.EnsureAvailable();
        var database = await SqlServerTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
