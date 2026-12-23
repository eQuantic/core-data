using eQuantic.Core.Data.RelatedMembers.Suite;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>Ordering by and projecting a referenced entity's members, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerRelatedMemberTests : RelatedMemberSuite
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
