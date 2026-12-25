using eQuantic.Core.Data.IncludeFilters.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>Includes under the related entity's global filter, against a real PostgreSQL.</summary>
[TestFixture]
public sealed class PostgreSqlIncludeFilterTests : IncludeFilterSuite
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
        PostgreSqlTestServer.EnsureAvailable();
        var database = await PostgreSqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
