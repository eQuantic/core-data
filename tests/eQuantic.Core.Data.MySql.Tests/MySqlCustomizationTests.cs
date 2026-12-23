using eQuantic.Core.Data.Customizations.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>The customization contract of eQuantic/core-data#9, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlCustomizationTests : CustomizationContract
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
        MySqlTestServer.EnsureAvailable();
        var database = await MySqlTestServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.NewScope;
    }
}
