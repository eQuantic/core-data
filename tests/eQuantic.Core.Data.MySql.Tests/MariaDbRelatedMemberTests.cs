using eQuantic.Core.Data.RelatedMembers.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Ordering by and projecting a referenced entity's members, against a real MariaDB.</summary>
[TestFixture]
public sealed class MariaDbRelatedMemberTests : RelatedMemberSuite
{
    private readonly List<ServiceProvider> _databases = [];

    [TearDown]
    public void DropDatabases()
    {
        _databases.ForEach(database => database.Dispose());
        _databases.Clear();
    }

    protected override async Task<Func<IServiceScope>> OpenAsync(Action<IServiceCollection> register)
    {
        var database = await MariaDbSuiteServer.NewDatabaseAsync(register);
        _databases.Add(database);
        return database.CreateScope;
    }
}
