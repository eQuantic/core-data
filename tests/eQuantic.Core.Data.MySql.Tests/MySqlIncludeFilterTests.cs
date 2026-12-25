using eQuantic.Core.Data.IncludeFilters.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Includes under the related entity's global filter, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlIncludeFilterTests : IncludeFilterSuite
{
    private readonly List<IDisposable> _databases = [];

    [TearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> OpenAsync(Action<IServiceCollection> register)
    {
        MySqlTestServer.EnsureAvailable();
        var database = await MySqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
