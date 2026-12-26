using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>What a filter that computes answers, whichever of the two the server is.</summary>
public abstract class MySqlFamilyComputedFilterTests : ComputedFilterContract
{
    /// <summary>The largest float stands for one past it in a long computation, which is written once.</summary>
    protected override bool KeepsInfinity => false;

    /// <summary>The database opened last, again, with the connection saying what its dates are.</summary>
    protected abstract IServiceScope Reopened(MySqlDateTimeKind kind);

    /// <summary>The server has no infinity, and fails a statement that casts a number past the largest float to one.</summary>
    [Test]
    public async Task A_float_past_the_largest_fails_no_statement()
    {
        using var scope = (await SeededAsync())();
        foreach (var draft in new[] { 3e38f, 3.1e38f, -3e38f })
        {
            var row = ComputedFilterShapes.Rows()[0];
            (row.Id, row.Code, row.Draft) = ($"huge{draft}", "huge", draft);
            await Shipments(scope).AddAsync(row);
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That((await Shipments(scope).GetFilteredAsync(x => x.Code == "huge" && x.Draft * 2f > 5f)).Select(row => row.Draft), Is.EquivalentTo(new[] { 3e38f, 3.1e38f }));
        Assert.That((await Shipments(scope).GetFilteredAsync(x => x.Code == "huge" && x.Draft * 2f < -5f)).Select(row => row.Draft), Is.EqualTo(new[] { -3e38f }));
        Assert.That(await Shipments(scope).GetFilteredAsync(x => x.Code == "huge" && x.Draft > 0f && (x.Draft * 2f <= float.MaxValue || x.Draft * 2f == float.MaxValue)), Is.Empty, "infinity is past the largest one");
        Assert.That(await ((IAggregateReadRepository<Shipment>)Shipments(scope)).MaxAsync(x => x.Draft * 2f, new QueryOptions<Shipment>().Where(x => x.Code == "huge")), Is.EqualTo(float.PositiveInfinity));
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.Draft * 2f == x.Draft * 3f, x => x.Draft * 2f / 4f == float.PositiveInfinity, x => new[] { 2.5f, float.PositiveInfinity }.Contains(x.Draft * 2f), x => !new[] { 2.5f, float.NegativeInfinity }.Contains(x.Draft * 2f),
                     x => x.Draft < float.PositiveInfinity, x => (((((x.Draft * 2f + 1f) * 2f + 1f) * 2f + 1f) * 2f + 1f) * 2f + 1f) * 2f > 5f,
                 })
        {
            Assert.That((await Shipments(scope).GetFilteredAsync(filter)).Where(row => row.Code == "huge" && row.Draft > 0f).Select(row => row.Draft), Is.EquivalentTo(new[] { 3e38f, 3.1e38f }), filter.ToString());
        }

        Assert.That((await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().WithBeforeCustomization(rows => rows.Where(row => row.Code == "huge" && rows.Max(other => other.Draft) < float.PositiveInfinity)))).Count(), Is.EqualTo(3));

        // As many as it takes to be written once.
        Assert.That(await Shipments(scope).GetFilteredAsync(x => x.Code == "huge" && x.Draft > 0f && x.Draft * 2f * 2f * 2f * 2f * 2f <= float.MaxValue), Is.Empty);
        Assert.That(new MySqlDialect().BindValue(float.PositiveInfinity), Is.EqualTo(double.PositiveInfinity), "what a row is written with is what it has, which the server refuses");

        // The largest float as it is usually written is a little more than it, and is it still.
        var largest = ComputedFilterShapes.Rows()[0];
        (largest.Id, largest.Weight) = ("largest", 3.4028235E38);
        await Shipments(scope).AddAsync(largest);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.That((await Shipments(scope).GetFilteredAsync(x => (float)x.Weight == float.MaxValue)).Select(row => row.Id), Is.EqualTo(new[] { "largest" }));
        Assert.That(await Shipments(scope).SumAsync(x => x.Draft, new QueryOptions<Shipment>().Where(x => x.Code == "huge" && x.Draft > 0f)), Is.EqualTo(float.PositiveInfinity));
    }

    /// <summary>
    ///     A connection that says its dates are the machine's own refuses one in UTC, and one that says they are in UTC refuses the
    ///     machine's own. The dates the engine makes, of what the application wrote, are neither: they are clocks.
    /// </summary>
    [Test]
    public async Task A_date_the_engine_makes_goes_to_a_connection_of_any_kind([Values(MySqlDateTimeKind.Local, MySqlDateTimeKind.Utc)] MySqlDateTimeKind connection)
    {
        var value = new DateTime(2026, 3, 8, 1, 30, 0, connection == MySqlDateTimeKind.Local ? DateTimeKind.Local : DateTimeKind.Utc);
        var (day, days) = (value.Date, new[] { value.Date, value.Date.AddDays(1) });
        using var usual = (await SeededAsync(declare: shipment => shipment.DateStorage(x => x.ShippedAt, withoutZone: true, precision: 3)))();
        using var scope = Reopened(connection);
        var other = DateTime.SpecifyKind(value, connection == MySqlDateTimeKind.Local ? DateTimeKind.Utc : DateTimeKind.Local);
        var (otherDay, otherDays) = (other.Date, new[] { other.Date, other.Date.AddDays(1) });
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.PlacedAt.Year == 2026, x => x.PlacedAt.Date == day, x => !(x.PlacedAt.Date > day), x => days.Contains(x.PlacedAt.Date), x => x.PlacedAt.AddDays(1) > value,
                     x => (x.ReturnedAt ?? value).Hour == 1, x => (x.ReturnedAt ?? value).Date == day, x => x.PlacedAt.AddHours(x.Quantity).Date >= day,
                     x => x.PlacedAt.AddHours(x.Quantity) >= value, x => days.Contains(x.PlacedAt.AddHours(x.Quantity).Date),
                     // A day has a clock alone, and a declared date a moment: each is what it is whatever the kind.
                     x => x.PlacedAt.Date < other, x => x.PlacedAt.AddHours(x.Quantity).Date >= otherDay, x => otherDays.Contains(x.PlacedAt.AddHours(x.Quantity).Date),
                     x => (x.ReturnedAt ?? other).Hour == 1, x => x.ShippedAt >= other, x => x.ShippedAt!.Value.AddHours(x.Quantity) >= other,
                     x => x.ShippedAt!.Value.AddHours(x.Quantity) >= value, x => (x.ShippedAt ?? value) >= other,
                     x => (x.Quantity > 5 ? otherDay : x.PlacedAt.Date) == otherDay, x => otherDays.Contains(x.Quantity > 5 ? otherDay : x.PlacedAt.Date),
                     // What is only looked at for a null has no clock at all.
                     x => (x.Quantity > 5 ? x.ReturnedAt : other) != null, x => (x.Quantity > 5 ? x.ReturnedAt : other) == null,
                 })
        {
            var expected = (await Shipments(usual).GetFilteredAsync(filter)).Select(row => row.Id).ToList();
            Assert.That(expected, Has.Count.InRange(1, InMemory().Count - 1), $"{filter}: what no row, or every row, passes proves nothing");
            Assert.That((await Shipments(scope).GetFilteredAsync(filter)).Select(row => row.Id), Is.EquivalentTo(expected), filter.ToString());
        }

        // The application's own are held to what the connection says, computed with or not: another zone's clock finds other rows.
        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.PlacedAt > other, x => x.PlacedAt.AddDays(1) > other, x => x.PlacedAt.AddHours(x.Quantity) >= other, x => (x.ReturnedAt ?? other) > x.PlacedAt,
                 })
        {
            Assert.That(Assert.CatchAsync(() => Shipments(scope).GetFilteredAsync(filter), filter.ToString())!.Message, Does.Contain("DateTimeKind"), filter.ToString());
        }
    }
}

/// <summary>What a filter that computes answers, against a real MySQL.</summary>
[TestFixture]
public sealed class MySqlComputedFilterTests : MySqlFamilyComputedFilterTests
{
    private readonly List<IDisposable> _databases = [];
    private Func<string, MySqlTestDatabase> _open = null!;
    private string _connectionString = null!;

    [OneTimeTearDown]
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
        (_connectionString, _open) = (database.ConnectionString, text => new MySqlTestDatabase(text, register));
        return database.NewScope;
    }

    protected override IServiceScope Reopened(MySqlDateTimeKind kind)
    {
        var database = _open(new MySqlConnectionStringBuilder(_connectionString) { DateTimeKind = kind }.ConnectionString);
        _databases.Add(database);
        return database.NewScope();
    }
}
