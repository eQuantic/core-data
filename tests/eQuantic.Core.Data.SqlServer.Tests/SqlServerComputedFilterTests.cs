using eQuantic.Core.Data.ComputedFilters.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>What a filter that computes answers, against a real SQL Server.</summary>
[TestFixture]
public sealed class SqlServerComputedFilterTests : ComputedFilterContract
{
    private readonly List<IDisposable> _databases = [];

    /// <summary>SQL Server has no such operator between floating numbers.</summary>
    protected override IReadOnlySet<string> Refused { get; } = new HashSet<string> { "a remainder of doubles", "a remainder of floating numbers" };

    [OneTimeTearDown]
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
