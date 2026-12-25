using eQuantic.Core.Data.NegatedFilters.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a negated filter answers over the rows without a value, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlNegatedFilterTests : NegatedFilterContract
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
