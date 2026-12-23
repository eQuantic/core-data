using eQuantic.Core.Data.Customizations.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>The customization contract of eQuantic/core-data#9, against a real MariaDB: the MySQL dialect's SQL, run by a server with its own limits.</summary>
[TestFixture]
public sealed class MariaDbCustomizationTests : CustomizationContract
{
    private readonly List<ServiceProvider> _databases = [];

    protected override string LimitKeyword => "LIMIT";

    protected override bool CorrelatesInsideDerivedTables => false;

    [TearDown]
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
