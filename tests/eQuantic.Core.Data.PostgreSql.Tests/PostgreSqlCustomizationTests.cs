using eQuantic.Core.Data.Customizations.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>The customization contract of eQuantic/core-data#9, against a real PostgreSQL.</summary>
[TestFixture]
public sealed class PostgreSqlCustomizationTests : CustomizationContract
{
    private readonly List<IDisposable> _databases = [];

    protected override string LimitKeyword => "LIMIT";

    [TearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        PostgreSqlTestServer.EnsureAvailable();
        var database = await PostgreSqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
