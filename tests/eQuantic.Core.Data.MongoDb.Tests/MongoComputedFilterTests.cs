using eQuantic.Core.Data.Repository.Read;
using System.Linq.Expressions;
using eQuantic.Core.Data.ComputedFilters.Contract;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     A filter that computes runs in MongoDB, and answers as C# does, whether a member without a value is null in the
///     document or not in it.
/// </summary>
[TestFixture]
public sealed partial class MongoComputedFilterTests : MongoIntegrationTest
{
    private readonly List<MongoTestDatabase> _databases = [];
    private readonly Dictionary<bool, MongoTestDatabase> _read = [];

    [OneTimeTearDown]
    public void DropDatabases() => _databases.ForEach(database => database.Dispose());

    private async Task<MongoTestDatabase> SeededAsync(bool absent, Action<IServiceCollection>? configure = null)
    {
        var database = NewDatabase(configure ?? (_ => { }));
        _databases.Add(database);
        using var scope = database.NewScope();
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Carrier, string>>().AddRangeAsync(ComputedFilterShapes.Carriers());
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<Leg, string>>().AddRangeAsync(ComputedFilterShapes.Legs());
        await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Rows());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        if (absent)
        {
            var documents = database.Database.GetCollection<BsonDocument>(nameof(Shipment));
            foreach (var member in new[]
                     {
                         nameof(Shipment.Name), nameof(Shipment.Discount), nameof(Shipment.Volume), nameof(Shipment.Packs), nameof(Shipment.ShippedAt),
                         nameof(Shipment.ReturnedAt), nameof(Shipment.Fragile), nameof(Shipment.CarrierId), nameof(Shipment.Note),
                     })
            {
                var written = await documents.UpdateManyAsync(new BsonDocument(member, BsonNull.Value), new BsonDocument("$unset", new BsonDocument(member, "")));
                Assert.That(written.ModifiedCount, Is.GreaterThan(0), $"no document held a null {member} to remove");
            }
        }

        return database;
    }

    /// <summary>The database the reads share, which no test writes to.</summary>
    private async Task<IServiceScope> ReadingAsync(bool absent) =>
        (_read.TryGetValue(absent, out var database) ? database : _read[absent] = await SeededAsync(absent)).NewScope();

    private static IAsyncRepository<Shipment, string> Shipments(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shipment, string>>();

    private static bool AgainstValues(ComputedCase shape) => shape.Text == "a reference's member computed" || shape.Text.StartsWith("guarded", StringComparison.Ordinal);

    /// <summary>Every shape MongoDB takes: a relation is read by its keys first, so its documents are tested against values only.</summary>
    public static IEnumerable<ComputedCase> Shapes() =>
    [
        .. ComputedFilterShapes.Numbers(), .. ComputedFilterShapes.Mathematics(), .. ComputedFilterShapes.Texts(), .. ComputedFilterShapes.Dated(),
        .. ComputedFilterShapes.AcrossAReference().Where(AgainstValues),
    ];

    [Test]
    public async Task A_double_no_float_has_is_compared_as_the_float_C_sharp_casts_it_to()
    {
        using var scope = (await SeededAsync(absent: false)).NewScope();
        await Shipments(scope).AddRangeAsync(ComputedFilterShapes.Extremes());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.Multiple(async () =>
        {
            foreach (var filter in ComputedFilterShapes.AskedOfExtremes())
            {
                var found = (await Shipments(scope).GetFilteredAsync(filter)).Where(row => row.Code == "extreme").Select(row => row.Id);
                Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found, ComputedFilterShapes.Extremes().Where(filter.Compile())), Is.Null);
            }
        });
    }

    /// <summary>What is no number is unequal to any, and a list of nothing reads no document.</summary>
    [Test]
    public async Task A_double_that_is_no_number_is_unequal_to_any_float()
    {
        using var scope = (await SeededAsync(absent: false)).NewScope();
        var row = ComputedFilterShapes.Rows()[0];
        (row.Id, row.Code, row.Weight, row.Volume) = ("none", "none", double.NaN, double.NaN);
        await Shipments(scope).AddAsync(row);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That((await Shipments(scope).GetFilteredAsync(x => x.Code == "none" && (float)x.Weight != 2.9f && (float?)x.Volume != 2.9)).Count(), Is.EqualTo(1));
        Assert.That(await Shipments(scope).GetFilteredAsync(x => x.Code == "none" && ((float)x.Weight == 2.9f || (float)x.Weight > 2.9f || (float)x.Weight <= 2.9f)), Is.Empty);

        decimal[] none = [];
        var plan = ((IExplainableRepository<Shipment>)Shipments(scope)).Explain(new QueryOptions<Shipment>().Where(x => none.Contains(x.Total)));
        Assert.That(plan.Statement, Does.Contain("$in").And.Not.Contain("$expr"));
    }

    [Test]
    public async Task A_float_at_either_end_of_what_one_holds_is_computed_as_CSharp_does()
    {
        using var scope = (await SeededAsync(absent: false)).NewScope();
        var ends = new[] { float.PositiveInfinity, float.NegativeInfinity, 3e38f, -3e38f, float.MaxValue, float.Epsilon, 3 * float.Epsilon, 1e-40f, 0f, 2f }.Select(draft =>
        {
            var row = ComputedFilterShapes.Rows()[0];
            (row.Id, row.Code, row.Draft) = ($"end{draft:R}", "end", draft);
            return row;
        }).ToList();
        await Shipments(scope).AddRangeAsync(ends);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        foreach (var filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.Code == "end" && x.Draft * 2f > 5f, x => x.Code == "end" && x.Draft * 2f == float.PositiveInfinity, x => x.Code == "end" && x.Draft * 2f == float.NegativeInfinity,
                     x => x.Code == "end" && x.Draft / 2f == float.Epsilon * 2, x => x.Code == "end" && x.Draft * 0.7f == 1e-40f * 0.7f, x => x.Code == "end" && x.Draft / 3f == 0f,
                 })
        {
            var expected = ends.Where(filter.Compile()).Select(row => row.Id).ToList();
            Assert.That(expected, Has.Count.InRange(1, ends.Count - 1), $"{filter}: what no row, or every row, passes proves nothing");
            Assert.That((await Shipments(scope).GetFilteredAsync(filter)).Select(row => row.Id), Is.EquivalentTo(expected), filter.ToString());
        }
    }

    [Test]
    public async Task A_computed_filter_answers_as_LINQ_to_Objects_does([ValueSource(nameof(Shapes))] ComputedCase computed, [Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var rows = ComputedFilterShapes.Related();
        foreach (var filter in new[] { computed, computed.Negated() })
        {
            var found = await Shipments(scope).GetFilteredAsync(filter.Filter);
            Assert.That(ComputedFilterShapes.Difference(filter.Text, found.Select(row => row.Id), rows.Where(filter.InMemory)), Is.Null);
        }
    }

    [Test]
    public async Task A_date_beside_a_computed_one_is_what_it_is_beside_the_member_itself([Values] DateTimeKind kind, [Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        foreach (var (text, computed, plain) in ComputedFilterShapes.BesideAValue(kind))
        {
            var expected = (await Shipments(scope).GetFilteredAsync(plain)).ToList();
            Assert.That(expected, Has.Count.InRange(1, ComputedFilterShapes.Rows().Count - 1), $"{text}: what no row, or every row, passes proves nothing");
            Assert.That(ComputedFilterShapes.Difference(text, (await Shipments(scope).GetFilteredAsync(computed)).Select(row => row.Id), expected), Is.Null);
        }
    }

    /// <summary>What a member keeps of a date is no rule for a value beside a date computed from it: that one keeps what it is given.</summary>
    [Test]
    public async Task A_value_beside_what_is_computed_from_a_date_kept_in_part_is_neither_rounded_nor_refused([Values] DateTimeKind kind)
    {
        using var database = NewDatabase(_ => { });
        using var scope = database.NewScope();
        var shifts = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Shift, string>>();
        var noon = new DateTime(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);
        await shifts.AddRangeAsync([new Shift { Id = "a", Day = noon.Date, StartsAt = noon, Hours = 8 }, new Shift { Id = "b", Day = noon.Date.AddDays(1), StartsAt = noon.AddSeconds(1), Hours = 9 }]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        // The moment of a start, half a second later; and a time of a day, which a member that keeps days alone reads by its clock.
        var half = kind == DateTimeKind.Local ? noon.AddMilliseconds(500).ToLocalTime() : DateTime.SpecifyKind(noon.AddMilliseconds(500), kind);
        var eight = new DateTime(2026, 7, 6, 8, 0, 0, kind);
        DateTime[] halves = [half], times = [eight];

        foreach (var (filter, expected) in new (Expression<Func<Shift, bool>>, string[])[]
                 {
                     (x => x.StartsAt.AddMilliseconds(500) >= half, ["a", "b"]), (x => x.StartsAt.AddMilliseconds(500) > half, ["b"]),
                     (x => x.StartsAt.AddMilliseconds(500) == half, ["a"]), (x => x.StartsAt.AddMilliseconds(200) >= half, ["b"]),
                     (x => x.StartsAt.AddSeconds(x.Hours - x.Hours + 0.5) == half, ["a"]), (x => halves.Contains(x.StartsAt.AddSeconds(x.Hours - x.Hours + 0.5)), ["a"]),
                     (x => x.StartsAt.Year == 2026, ["a", "b"]),
                     (x => x.Day.AddHours(8) <= eight, ["a"]), (x => x.Day.AddHours(5) > eight, ["b"]), (x => x.Day.AddHours(x.Hours) == eight, ["a"]),
                     (x => times.Contains(x.Day.AddHours(x.Hours)), ["a"]),
                 })
        {
            Assert.That((await shifts.GetFilteredAsync(filter)).Select(shift => shift.Id).Order(), Is.EqualTo(expected), filter.ToString());
        }
    }

    /// <summary>A date of no kind is in UTC beside a declared member and the machine's own beside any other, and one beside a day is its clock.</summary>
    [Test]
    public async Task A_value_is_what_it_is_beside_the_member_it_is_compared_with([Values] DateTimeKind kind)
    {
        using var database = NewDatabase(_ => { });
        using var scope = database.NewScope();
        var sendings = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sending, string>>();
        var noon = new DateTime(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);
        Sending[] rows =
        [
            .. Enumerable.Range(-14, 29).Select(hours => new Sending { Id = $"placed {hours}", PlacedAt = noon.AddHours(hours) }),
            .. Enumerable.Range(-14, 29).Select(hours => new Sending { Id = $"sent {hours}", PlacedAt = noon, SentAt = noon.AddHours(hours) }),
            .. Enumerable.Range(-14, 29).Select(hours => new Sending { Id = $"noted {hours}", PlacedAt = noon.AddDays(9), Noted = noon.AddHours(hours) }),
            new Sending { Id = "noted before", PlacedAt = noon.AddDays(9), Noted = noon.AddSeconds(-1) },
            .. Enumerable.Range(-14, 29).Select(hours => new Sending { Id = $"heard {hours}", PlacedAt = noon.AddDays(9), Heard = noon.AddHours(hours) }),
            .. Enumerable.Range(-2, 5).Select(days => new Sending { Id = $"kept {days}", PlacedAt = noon.AddDays(9), Kept = noon.Date.AddDays(days) }),
            .. Enumerable.Range(-2, 5).Select(days => new Sending { Id = $"day {days}", PlacedAt = noon.AddHours(1), Day = noon.Date.AddDays(days) }),
        ];
        await sendings.AddRangeAsync(rows);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var (value, today) = (DateTime.SpecifyKind(noon, kind), DateTime.SpecifyKind(noon.Date, kind));
        var (declared, plain) = (kind == DateTimeKind.Local ? value.ToUniversalTime() : noon, value.ToUniversalTime());
        var heard = kind == DateTimeKind.Utc ? noon : noon.AddHours(-5.5);
        DateTime[] values = [value];

        foreach (var (filter, expected) in new (Expression<Func<Sending, bool>>, Func<Sending, bool>)[]
                 {
                     (x => (x.SentAt ?? value) > x.PlacedAt, x => (x.SentAt ?? plain) > x.PlacedAt),
                     (x => x.PlacedAt < (x.SentAt ?? value), x => (x.SentAt ?? plain) > x.PlacedAt),
                     (x => values.Contains(x.SentAt ?? value), x => (x.SentAt ?? declared) == declared),
                     (x => (x.SentAt ?? value).AddHours(x.Hours) >= value, x => (x.SentAt ?? declared) >= declared),
                     (x => (x.SentAt ?? x.PlacedAt) >= value, x => x.SentAt == null ? x.PlacedAt >= plain : x.SentAt >= declared),
                     (x => values.Contains(x.SentAt ?? x.PlacedAt), x => x.SentAt == null ? x.PlacedAt == plain : x.SentAt == declared),
                     (x => (x.Hours == 0 ? x.PlacedAt : x.SentAt) >= value, x => x.PlacedAt >= plain),
                     (x => x.PlacedAt >= (x.Day ?? value), x => x.PlacedAt >= (x.Day ?? plain)),
                     (x => x.Day == (x.SentAt ?? today), x => x.Day == noon.Date),
                     (x => x.Heard >= value, x => x.Heard >= heard), (x => x.Heard.AddDays(1) >= value.AddDays(1), x => x.Heard >= heard),
                     (x => x.Heard.AddHours(x.Hours) >= value, x => x.Heard >= heard), (x => x.Kept.AddHours(x.Hours + 13) <= value, x => x.Kept.AddHours(13) <= noon),
                     (x => x.Kept >= value, x => x.Kept >= noon.Date), (x => x.Kept.AddHours(x.Hours) >= value.AddDays(-1).AddHours(1), x => x.Kept >= noon.Date.AddDays(kind == DateTimeKind.Utc ? 0 : -1)),
                     (x => x.Noted >= value, x => x.Noted >= noon), (x => x.Noted.AddDays(1) >= value.AddDays(1), x => x.Noted >= noon),
                     (x => x.Noted.AddHours(x.Hours) >= value, x => x.Noted >= noon),
                     // The serializer keeps whole seconds, of a value beside the member as of one beside a date computed from it.
                     (x => x.Noted >= value.AddTicks(-9_000_000), x => x.Noted >= noon.AddSeconds(-1)),
                     (x => x.Noted.AddHours(x.Hours) >= value.AddTicks(-9_000_000), x => x.Noted >= noon.AddSeconds(kind == DateTimeKind.Utc ? 0 : -1)), (x => values.Contains(x.Noted.AddHours(x.Hours)), x => x.Noted == noon),
                 })
        {
            Assert.That((await sendings.GetFilteredAsync(filter)).Select(sending => sending.Id).Order(), Is.EqualTo(rows.Where(expected).Select(sending => sending.Id).Order()), filter.ToString());
        }
    }

    /// <summary>The driver counts a list by itself, plain or computed with.</summary>
    [Test]
    public async Task The_Count_of_a_list_is_the_driver_s_to_translate()
    {
        using var database = NewDatabase(_ => { });
        using var scope = database.NewScope();
        var sendings = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sending, string>>();
        await sendings.AddRangeAsync(Enumerable.Range(0, 4).Select(count => new Sending { Id = $"{count}", Marks = [.. Enumerable.Repeat("m", count)] }));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        foreach (var (filter, expected) in new (Expression<Func<Sending, bool>>, string)[]
                 {
                     (x => x.Marks.Count > 1, "2 3"), (x => !(x.Marks.Count > 1), "0 1"), (x => x.Marks.Count * 2 > 3, "2 3"), (x => x.Marks.Count() == 1, "1"), (x => x.Marks.Count % 2 == 1, "1 3"),
                     (x => x.Marks.Count > 1 && x.PlacedAt.Year < 2026, "2 3"),
                 })
        {
            Assert.That(string.Join(' ', (await sendings.GetFilteredAsync(filter)).Select(sending => sending.Id).Order()), Is.EqualTo(expected), filter.ToString());
        }
    }

    /// <summary>A document may be taken for one of a derived type, which the driver knows.</summary>
    [Test]
    public async Task A_member_of_a_derived_type_is_the_driver_s_to_translate()
    {
        using var database = NewDatabase(_ => { });
        using var scope = database.NewScope();
        var sendings = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sending, string>>();
        await sendings.AddRangeAsync([new Sending { Id = "plain" }, new Parcelled { Id = "parcel", PackedAt = new DateTime(2026, 7, 6, 0, 0, 0, DateTimeKind.Utc) }]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That((await sendings.GetFilteredAsync(x => ((Parcelled)x).PackedAt.Year == 2026)).Select(sending => sending.Id), Is.EqualTo(new[] { "parcel" }));
    }

    /// <summary>The first date and the last are what the driver writes them as, in every zone.</summary>
    [Test]
    public async Task The_first_date_and_the_last_beside_a_computed_one_are_the_ones_a_document_holds()
    {
        using var database = NewDatabase(_ => { });
        using var scope = database.NewScope();
        var sendings = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Sending, string>>();
        await sendings.AddRangeAsync([new Sending { Id = "first", PlacedAt = DateTime.MinValue }, new Sending { Id = "last", PlacedAt = DateTime.MaxValue }]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        Assert.That((await sendings.GetFilteredAsync(x => (x.ReadAt ?? x.PlacedAt) == DateTime.MinValue)).Select(sending => sending.Id), Is.EqualTo(new[] { "first" }));
        Assert.That((await sendings.GetFilteredAsync(x => (x.ReadAt ?? x.PlacedAt) == DateTime.MaxValue)).Select(sending => sending.Id), Is.EqualTo(new[] { "last" }));

        // A declared member moves them as it moves any other local date.
        var (first, last) = (DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Local), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Local));
        await sendings.AddRangeAsync([new Sending { Id = "sent first", SentAt = first }, new Sending { Id = "sent last", SentAt = last }]);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.That((await sendings.GetFilteredAsync(x => x.SentAt!.Value.AddHours(x.Hours) == first)).Select(sending => sending.Id), Is.EqualTo(new[] { "sent first" }));
        Assert.That((await sendings.GetFilteredAsync(x => (x.SentAt ?? x.ReadAt) == last)).Select(sending => sending.Id), Is.EqualTo(new[] { "sent last" }));
    }

    [Test]
    public async Task Any_combination_of_computed_filters_answers_as_LINQ_to_Objects_does([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var rows = ComputedFilterShapes.Related();
        var wrong = new List<string>();
        foreach (var drawn in ComputedFilterShapes.Drawn(Shapes().ToList(), 200))
        {
            var found = await Shipments(scope).GetFilteredAsync(drawn.Filter);
            if (ComputedFilterShapes.Difference(drawn.Text, found.Select(row => row.Id), rows.Where(drawn.InMemory)) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 200 differ:\n{string.Join("\n", wrong.Take(5))}");
    }

    [Test]
    public async Task A_filtered_include_that_computes_loads_the_related_rows_CSharp_answers([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        Expression<Func<Leg, bool>> far = leg => leg.Distance * 2 > 3 || !(leg.CarrierId!.Length + leg.Distance > 1);

        var rows = await Shipments(scope).GetAllAsync(new QueryOptions<Shipment>().Include(x => x.Legs, legs => legs.Where(far)));

        // C# throws over a leg without a carrier, whose computed length is a null: neither above one nor below it.
        var expected = ComputedFilterShapes.Legs().Where(leg => leg.Distance * 2 > 3 || !(leg.CarrierId?.Length + leg.Distance > 1)).Select(leg => leg.Id).ToList();
        Assert.That(expected, Is.Not.Empty.And.Count.LessThan(ComputedFilterShapes.Legs().Count), "a condition that no leg, or every leg, meets proves nothing");
        Assert.That(rows.SelectMany(row => row.Legs ?? []).Select(leg => leg.Id), Is.EquivalentTo(expected));
    }

    [Test]
    public async Task A_count_and_a_test_of_every_row_by_a_computed_filter_answer_as_LINQ_to_Objects_does([Values] bool absent)
    {
        using var scope = await ReadingAsync(absent);
        var rows = ComputedFilterShapes.Related();
        Expression<Func<Shipment, bool>> some = x => x.Total * x.Quantity > 20, every = x => x.Total * 2 > -50, not = x => x.PlacedAt.Year > 2025;

        Assert.That(await Shipments(scope).CountAsync(new QueryOptions<Shipment>().Where(some)), Is.EqualTo(rows.Count(some.Compile())));
        Assert.That(await Shipments(scope).AnyAsync(new QueryOptions<Shipment>().Where(some)), Is.True);
        Assert.That(await Shipments(scope).AnyAsync(new QueryOptions<Shipment>().Where(x => x.Total * 2 > 1000)), Is.False);
        Assert.That(await Shipments(scope).AllAsync(every), Is.EqualTo(rows.All(every.Compile())).And.True);
        Assert.That(await Shipments(scope).AllAsync(not), Is.EqualTo(rows.All(not.Compile())).And.False);
        Assert.That(await Shipments(scope).AllAsync(x => x.Name!.Length < 100), Is.False, "a null name is no shorter than any text");
        Assert.That((await Shipments(scope).GetFirstAsync(new QueryOptions<Shipment>().Where(some)))!.Id, Is.AnyOf(rows.Where(some.Compile()).Select(row => (object)row.Id).ToArray()));
    }

    [Test]
    public async Task A_related_document_beside_the_entity_s_own_members_is_refused()
    {
        using var scope = await ReadingAsync(absent: false);
        foreach (var computed in ComputedFilterShapes.AcrossAReference().Where(shape => !AgainstValues(shape)))
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetFilteredAsync(computed.Filter), computed.Text);
            Assert.That(refusal!.Message, Does.Contain("entity's own members").Or.Contain("another set"), computed.Text);
        }
    }

    [Test]
    public async Task A_projected_count_that_reads_the_entity_beside_the_related_documents_is_refused()
    {
        using var scope = await ReadingAsync(absent: false);

        var refusal = Assert.CatchAsync<NotSupportedException>(() => Shipments(scope).GetMappedAsync(x => new { x.Id, Same = x.Legs!.Count(leg => leg.CarrierId == x.CarrierId) }));

        Assert.That(refusal!.Message, Does.Contain("Legs").And.Contain("entity's own members"));
    }

    [Test]
    public async Task What_has_no_expression_here_is_left_to_the_driver()
    {
        using var scope = await ReadingAsync(absent: false);
        foreach (Expression<Func<Shipment, bool>> filter in new Expression<Func<Shipment, bool>>[]
                 {
                     x => x.PlacedAt.Millisecond == 0 && x.Quantity > 2, x => x.PlacedAt.AddMilliseconds(5).Millisecond == 5 && x.Quantity > 2,
                 })
        {
            var found = await Shipments(scope).GetFilteredAsync(filter);
            Assert.That(ComputedFilterShapes.Difference(filter.ToString(), found.Select(row => row.Id), ComputedFilterShapes.Related().Where(filter.Compile())), Is.Null);
        }
    }

    /// <summary>One shape of each kind: a write by a filter renders it as a read does.</summary>
    public static IEnumerable<ComputedCase> Written() => Shapes().Where(shape => shape.Text
        is "two dates" or "a product" or "a cast of a decimal" or "Trim" or "Year of two members" or "Math.Round to 2" or "Year in a list");

    [TestCaseSource(nameof(Written))]
    public async Task An_update_and_a_delete_by_a_computed_filter_write_the_rows_CSharp_answers(ComputedCase computed)
    {
        var database = await SeededAsync(absent: false);
        var expected = ComputedFilterShapes.Related().Where(computed.InMemory).ToList();
        using var scope = database.NewScope();

        Assert.That(await Shipments(scope).UpdateManyAsync(computed.Filter, x => new Shipment { Marked = true }), Is.EqualTo(expected.Count));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        var marked = await Shipments(scope).GetFilteredAsync(x => x.Marked);
        Assert.That(ComputedFilterShapes.Difference(computed.Text, marked.Select(row => row.Id), expected), Is.Null);

        Assert.That(await Shipments(scope).DeleteManyAsync(computed.Filter), Is.EqualTo(expected.Count));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        Assert.That(await Shipments(scope).CountAsync(), Is.EqualTo(ComputedFilterShapes.Rows().Count - expected.Count));
    }

    [Test]
    public async Task A_computed_global_filter_is_applied_in_the_database()
    {
        var database = await SeededAsync(absent: false, services => services.AddSingleton(
            new QueryFilters().For<Shipment>(_ => (Expression<Func<Shipment, bool>>)(x => x.Total * x.Quantity > 20))));
        using var scope = database.NewScope();

        Assert.That(ComputedFilterShapes.Difference("the global filter", (await Shipments(scope).GetAllAsync()).Select(row => row.Id),
            ComputedFilterShapes.Related().Where(x => x.Total * x.Quantity > 20)), Is.Null);
    }
}

/// <summary>A sending of another type, in the same collection.</summary>
public sealed class Parcelled : Sending
{
    public DateTime PackedAt { get; set; }
}

/// <summary>Dates kept in part: a day, and a start to the second.</summary>
public class Sending : IEntity<string>
{
    public string Id { get; set; } = "";

    public List<string> Marks { get; set; } = [];

    public DateTime PlacedAt { get; set; }

    public DateTime? ReadAt { get; set; }

    [Modeling.DateStorage(Precision = 3)]
    public DateTime? SentAt { get; set; }

    [BsonDateTimeOptions(DateOnly = true)]
    public DateTime? Day { get; set; }

    [BsonSerializer(typeof(ClockSerializer))]
    public DateTime Noted { get; set; }

    [BsonSerializer(typeof(DaySerializer))]
    public DateTime Kept { get; set; }

    [BsonSerializer(typeof(OfficeSerializer))]
    public DateTime Heard { get; set; }

    public int Hours { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A date serializer of the application's own.</summary>
/// <param name="written">The moment it writes a date as.</param>
public abstract class OwnDateSerializer(Func<DateTime, DateTime> written) : StructSerializerBase<DateTime>, IRepresentationConfigurable
{
    public BsonType Representation => BsonType.DateTime;

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, DateTime value) =>
        context.Writer.WriteDateTime(BsonUtils.ToMillisecondsSinceEpoch(DateTime.SpecifyKind(written(value), DateTimeKind.Utc)));

    public override DateTime Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args) =>
        BsonUtils.ToDateTimeFromMillisecondsSinceEpoch(context.Reader.ReadDateTime());

    public IBsonSerializer WithRepresentation(BsonType representation) => this;
}

/// <summary>The clock of a date, whatever its kind, to the second.</summary>
public sealed class ClockSerializer() : OwnDateSerializer(date => date.AddTicks(-(date.Ticks % TimeSpan.TicksPerSecond)));

/// <summary>The day of a date, whatever its kind.</summary>
public sealed class DaySerializer() : OwnDateSerializer(date => date.Date);

/// <summary>A date that is not in UTC is one of an office that is not where the machine is.</summary>
public sealed class OfficeSerializer() : OwnDateSerializer(date => date.Kind == DateTimeKind.Utc ? date : TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), Office))
{
    private static readonly TimeZoneInfo Office = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
}

public sealed class Shift : IEntity<string>
{
    public string Id { get; set; } = "";

    [BsonDateTimeOptions(DateOnly = true)]
    public DateTime Day { get; set; }

    [Modeling.DateStorage(Precision = 0)]
    public DateTime StartsAt { get; set; }

    public int Hours { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}
