using eQuantic.Core.Data.GroupConditions.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Which groups a condition keeps when a key or an aggregate is null, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlGroupConditionTests : GroupConditionContract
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
        MySqlTestServer.EnsureAvailable();
        var database = await MySqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
