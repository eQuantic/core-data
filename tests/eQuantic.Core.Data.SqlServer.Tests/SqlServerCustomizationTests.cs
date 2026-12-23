using eQuantic.Core.Data.Customizations.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>The customization contract of eQuantic/core-data#9, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerCustomizationTests : CustomizationContract
{
    private readonly List<IDisposable> _databases = [];

    protected override string LimitKeyword => "FETCH NEXT";

    [TearDown]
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
