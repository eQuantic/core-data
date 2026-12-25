using eQuantic.Core.Data.RelatedMembers.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Ordering by and projecting a referenced entity's members, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlRelatedMemberTests : RelatedMemberSuite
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
