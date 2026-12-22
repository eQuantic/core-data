using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>Proves, against a real database, that a key MySQL generates comes back, read with <c>LAST_INSERT_ID()</c>.</summary>
[TestFixture]
public sealed class MySqlGeneratedKeyTests : MySqlIntegrationTest
{
    private IDisposable? _db;

    [TearDown]
    public void DropDatabase() => _db?.Dispose();

    private async Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register)
    {
        var db = await MySqlTestServer.NewDatabaseAsync(register);
        _db = db;
        return db.NewScope;
    }

    [Test]
    public async Task A_generated_key_comes_back_into_the_row_it_numbered() =>
        await GeneratedKeyScenarios.EachRowTakesItsOwnKey(await NewDatabaseAsync(GeneratedKeyScenarios.Register));

    [Test]
    public async Task Keys_generated_at_once_are_not_mixed() =>
        await GeneratedKeyScenarios.KeysTakenAtOnceAreNotMixed(await NewDatabaseAsync(GeneratedKeyScenarios.Register));
}
