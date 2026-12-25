using eQuantic.Core.Data.IncludeFilters.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>Includes under the related entity's global filter, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerIncludeFilterTests : IncludeFilterSuite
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
        SqlServerTestServer.EnsureAvailable();
        var database = await SqlServerTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
