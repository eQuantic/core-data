using System.Collections.Immutable;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Azure.Cosmos;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>What a helper of the application's asks of an entity.</summary>
public interface IPaid
{
    DateTime? PaidAt { get; }
}

public interface IDecked
{
    int Decks { get; }
}

/// <summary>What an object of the document's may be read as.</summary>
public struct Span
{
    public DateTime From { get; set; }
}

/// <summary>A voyage whose members a document holds in each of the forms the provider's serializer writes.</summary>
public class Voyage : IEntity<string>, IPaid
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    /// <summary>At the kind it was written with.</summary>
    public DateTime LeftAt { get; set; }

    public DateTime? ArrivedAt { get; set; }

    /// <summary>At the offset it was written with.</summary>
    public DateTimeOffset CalledAt { get; set; }

    public DateTimeOffset? AnsweredAt { get; set; }

    /// <summary>Always in UTC.</summary>
    [DateStorage]
    public DateTimeOffset BookedAt { get; set; }

    [DateStorage]
    public DateTime? PaidAt { get; set; }

    /// <summary>As its label.</summary>
    public Channel Via { get; set; }

    public Channel? Before { get; set; }

    /// <summary>As a converter writes it.</summary>
    public GadgetGrade Grade { get; set; }

    public GadgetGrade? Wanted { get; set; }

    public Guid Token { get; set; }

    public Guid? Other { get; set; }

    public DateOnly Day { get; set; }

    public DateOnly? Until { get; set; }

    /// <summary>As a text that does not sort as it does.</summary>
    public TimeSpan Took { get; set; }

    public TimeSpan? Planned { get; set; }

    public int Total { get; set; }

    public decimal? Fee { get; set; }

    public float Draft { get; set; }

    public List<string>? Flags { get; set; }

    public string[]? Crew { get; set; }

    public byte[]? Photo { get; set; }

    public Dictionary<string, int>? Seats { get; set; }

    public int? Limit { get; set; }

    public string? Note { get; set; }

    public System.Collections.Generic.ISet<int> Ports { get; set; } = new HashSet<int>();

    public IImmutableList<int> Gates { get; set; } = [];

    public List<List<int>> Grid { get; set; } = [];

    /// <summary>A list whose type declares a count of its own.</summary>
    public JsonArray? Notes { get; set; }

    /// <summary>What the application says it is when it reads it.</summary>
    public object? Period { get; set; }

    /// <summary>A field, which the provider's serializer does not write.</summary>
    public int Rank;

    /// <summary>In the voyage's own document.</summary>
    public List<Stop> Stops { get; set; } = [];

    public Stop? Last { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A voyage of another type, whose documents share the container.</summary>
public sealed class Cruise : Voyage, IDecked
{
    public DateTime Boards { get; set; }

    public int Decks { get; set; }

    public DateTime? Docks { get; set; }

    /// <summary>A date where the voyage has a text.</summary>
    [StoredAs("cruiseNote")]
    public new DateTime Note { get; set; }
}

/// <summary>A stop, a part of its voyage's document.</summary>
public sealed class Stop
{
    public string? Port { get; set; }

    public decimal Price { get; set; }

    public int Quantity { get; set; }

    public DateTime At { get; set; }
}

/// <summary>A filter that computes with what a document does not hold as C# does: dates at each edge, offsets, labels, a converter's values, embedded lists.</summary>
[TestFixture]
public sealed class CosmosComputedFormsTests : CosmosIntegrationTest
{
    private static readonly DateTime[] Moments =
    [
        new(1, 1, 1, 0, 0, 0, DateTimeKind.Utc), new(1500, 2, 28, 23, 0, 0, DateTimeKind.Utc), new(1600, 12, 31, 23, 59, 59, DateTimeKind.Utc),
        new(1970, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), new(2026, 3, 8, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 8, 0, 0, 0, DateTimeKind.Utc).AddTicks(1),
        new DateTime(2026, 3, 8, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(500), new DateTime(2026, 3, 8, 0, 0, 0, DateTimeKind.Unspecified).AddMilliseconds(50),
        new DateTime(2026, 3, 7, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999), new(2026, 3, 8, 0, 0, 0, DateTimeKind.Unspecified),
        new DateTime(2026, 3, 8, 12, 30, 15, DateTimeKind.Local).AddMilliseconds(120), new(2026, 3, 8, 0, 0, 0, DateTimeKind.Local), new(4000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        new(9998, 12, 31, 23, 59, 59, DateTimeKind.Utc),
    ];

    private static readonly float[] Drafts = [0f, 0.1f, 0.7f, 16777216f, 2000001f, 1f / 3, 1000.1234f, -0.3f, 3e-7f, 16777215f];

    private static readonly double[] Offsets = [0, 1, -5.5, 14, -12];

    private static readonly DateTime Midnight = new(2026, 3, 8, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Called = new(2026, 3, 8, 1, 0, 0, TimeSpan.FromHours(1));
    private static readonly Guid Known = new("8c3fbd6e-6c55-4f3a-8f0e-0d8c2a7a9b11");

    private static string? _read;

    private IAsyncRepository<Voyage, string> Voyages => Resolve<IAsyncRepository<Voyage, string>>();

    private static List<Voyage> Rows(string partition) => Enumerable.Range(0, Moments.Length * 6).Select(index => new Voyage
    {
        Id = $"v{index:D3}",
        Category = partition,
        LeftAt = Moments[index % Moments.Length],
        ArrivedAt = index % 3 == 0 ? null : Moments[index * 5 % Moments.Length],
        CalledAt = new DateTimeOffset(Midnight).AddMinutes(index % 7 * 30 - 60).AddMilliseconds(index % 4 * 250).ToOffset(TimeSpan.FromHours(Offsets[index % Offsets.Length])),
        AnsweredAt = index % 4 == 0 ? null : new DateTimeOffset(Midnight).AddMinutes(index % 5 * 30 - 60).ToOffset(TimeSpan.FromHours(Offsets[(index + 2) % Offsets.Length])),
        BookedAt = new DateTimeOffset(index % 7 == 0 ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) : Midnight).AddMinutes(index % 5 * 30 - 60).AddMilliseconds(index % 3 * 500).ToOffset(TimeSpan.FromHours(Offsets[(index + 1) % Offsets.Length])),
        PaidAt = index % 5 == 0 ? null : Midnight.AddDays(index % 4 - 1).AddMilliseconds(index % 3 * 500),
        Via = (Channel)(index % 2),
        Before = (index % 3) switch { 0 => null, 1 => Channel.Email, _ => Channel.Sms },
        Grade = Enum.GetValues<GadgetGrade>()[index % Enum.GetValues<GadgetGrade>().Length],
        Wanted = index % 4 == 0 ? null : Enum.GetValues<GadgetGrade>()[index / 2 % Enum.GetValues<GadgetGrade>().Length],
        Token = index % 2 == 0 ? Known : new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
        Other = (index % 3) switch { 0 => null, 1 => Known, _ => new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10) },
        Day = DateOnly.FromDateTime(Midnight.AddDays(index % 5 - 2)),
        Until = index % 4 == 0 ? null : DateOnly.FromDateTime(Midnight.AddDays(index % 3 - 1)),
        Took = TimeSpan.FromHours(index % 5),
        Planned = index % 4 == 0 ? null : TimeSpan.FromHours(index % 3),
        Total = index % 9 * 5,
        Fee = (index % 7) switch { 0 => null, 1 => 0.1m, 2 => 0.2m, 3 => 0.3m, 4 => 200000000000001m, 5 => -10.9m, _ => 19.99m },
        Draft = Drafts[index % Drafts.Length],
        Flags = index % 4 == 0 ? null : Enumerable.Repeat("f", index % 4 - 1).ToList(),
        Limit = (index % 5) switch { 0 => null, var limit => limit - 1 },
        Ports = Enumerable.Range(0, index % 3).ToHashSet(),
        Grid = [.. Enumerable.Range(0, index % 3).Select(row => Enumerable.Range(0, row + 1).ToList())],
        Gates = [.. Enumerable.Range(0, index % 3)],
        Notes = [.. Enumerable.Range(0, index % 4).Select(note => (JsonNode)note)],
        Crew = index % 3 == 0 ? null : Enumerable.Repeat("c", index % 3).ToArray(),
        Stops = Enumerable.Range(0, index % 4).Select(stop => new Stop
        {
            Port = (index + stop) % 3 == 0 ? null : (index + stop) % 3 == 1 ? "porto " : "\u00c9vora",
            Price = 2.5m * (stop + 1),
            Quantity = (index + stop) % 6 - 1,
            At = Moments[(index + stop) % Moments.Length],
        }).ToList(),
        Last = index % 5 == 0 ? null : new Stop { Port = index % 2 == 0 ? null : " faro", Price = index % 3, Quantity = index % 4, At = Moments[(index + 3) % Moments.Length] },
    }).ToList();

    /// <summary>A filter, and what it answers in memory where C# would throw on a null.</summary>
    public sealed record FormCase(string Text, Expression<Func<Voyage, bool>> Filter, Func<Voyage, bool> InMemory)
    {
        public override string ToString() => Text;
    }

    private static FormCase Case(string text, Expression<Func<Voyage, bool>> filter, Func<Voyage, bool>? inMemory = null) => new(text, filter, inMemory ?? filter.Compile());

    public static IEnumerable<FormCase> Dates() =>
    [
        Case("the first year there is", x => x.LeftAt.Year == 1),
        Case("a year before 1601", x => x.LeftAt.Year < 1601),
        Case("a late year", x => x.LeftAt.Year >= 4000),
        Case("a day, its fractions and each kind", x => x.LeftAt.Date == new DateTime(2026, 3, 8)),
        Case("a day of a member that may be null", x => x.ArrivedAt!.Value.Date != new DateTime(2026, 3, 8), x => x.ArrivedAt?.Date != new DateTime(2026, 3, 8)),
        Case("after a day that starts between two fractions", x => x.LeftAt.AddTicks(0) > Midnight),
        Case("from a fraction", x => x.LeftAt.Year > 1 && x.LeftAt.AddMilliseconds(-50) >= Midnight),
        Case("a year of a member that may be null, from one", x => x.ArrivedAt!.Value.Year >= 2026, x => x.ArrivedAt?.Year >= 2026),
        Case("a member that may be null, moved, before a day", x => x.ArrivedAt!.Value.AddTicks(1) < Midnight, x => x.ArrivedAt?.AddTicks(1) < Midnight),
        Case("until a fraction", x => x.LeftAt.Year > 1 && x.LeftAt.AddMilliseconds(-50) <= Midnight),
        Case("before a fraction", x => x.LeftAt.Year > 1 && x.LeftAt.AddTicks(-1) < Midnight),
        Case("moved to a fraction exactly", x => x.LeftAt.Year > 1 && x.LeftAt.AddTicks(-1) == Midnight),
        Case("moved from before 1601", x => x.LeftAt.Year < 1700 && x.LeftAt.AddDays(x.Total).Month == 3, x => x.LeftAt.Year < 1700 && x.LeftAt.AddDays(x.Total).Month == 3),
        Case("moved by months from before 1601", x => x.LeftAt.Year == 1500 && x.LeftAt.AddMonths(x.Total) > new DateTime(1501, 1, 1)),
        Case("moved back over 4000", x => x.LeftAt.Year == 4000 && x.LeftAt.AddDays(-x.Total) < new DateTime(4000, 1, 1)),
        Case("moved by a part of a second", x => x.LeftAt.AddSeconds(x.Total / 10.0) >= new DateTime(2026, 3, 8, 0, 0, 2).AddMilliseconds(500)),
        Case("two dates of any kind equal", x => x.LeftAt == x.ArrivedAt),
        Case("two dates of any kind unequal", x => x.LeftAt != x.ArrivedAt),
        Case("two dates by their fractions", x => x.LeftAt < x.ArrivedAt),
        Case("a second and a minute beside a fraction", x => x.LeftAt.Second == 59 || x.LeftAt.Minute == 30),
        Case("the day of the week before 1601", x => x.LeftAt.DayOfWeek == DayOfWeek.Sunday),
        Case("the day of the year", x => x.LeftAt.DayOfYear > 60),
        Case("a default beside a fraction", x => (x.ArrivedAt ?? x.LeftAt) > Midnight),
        Case("a choice of two dates", x => (x.Total > 10 ? x.LeftAt : x.ArrivedAt) <= Midnight, x => (x.Total > 10 ? x.LeftAt : x.ArrivedAt) <= Midnight),
    ];

    public static IEnumerable<FormCase> OffsetDates() =>
    [
        Case("two moments in their own offsets", x => x.AnsweredAt < x.CalledAt),
        Case("two moments equal in other offsets", x => x.AnsweredAt == x.BookedAt),
        Case("two moments unequal", x => x.AnsweredAt != x.BookedAt),
        Case("a moment moved", x => x.CalledAt.AddMinutes(30) > Called),
        Case("a moment moved by a member", x => x.CalledAt.AddMinutes(x.Total) >= Called),
        Case("a moment moved against another", x => x.CalledAt.AddMinutes(x.Total) >= x.AnsweredAt),
        Case("an hour as its own clock has it", x => x.CalledAt.Hour == 1),
        Case("a day as its own clock has it", x => x.CalledAt.Day == 7),
        Case("a year as its own clock has it", x => x.AnsweredAt!.Value.Year == 2026, x => x.AnsweredAt?.Year == 2026),
        Case("a default of a moment", x => (x.AnsweredAt ?? x.CalledAt) > Called),
        Case("a year kept in UTC", x => x.BookedAt.Year == 2026),
        Case("a day kept in UTC", x => x.PaidAt!.Value.Date == Midnight, x => x.PaidAt?.Date == Midnight),
        Case("a moment kept in UTC, moved", x => x.BookedAt.AddMinutes(30) > Called),
        Case("a moment kept in UTC, moved by a member", x => x.BookedAt.AddMinutes(x.Total) > Called),
        Case("a date kept in UTC, moved over a null", x => x.PaidAt!.Value.AddDays(x.Total) != Midnight, x => x.PaidAt?.AddDays(x.Total) != Midnight),
        Case("a date kept in UTC beside one kept at its kind", x => x.PaidAt > x.LeftAt),
    ];

    private static readonly DateTime[] SomeDates = [new(2026, 3, 8), new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc), Midnight.AddMilliseconds(500)];
    private static readonly DateTime?[] SomeDatesOrNone = [new(2026, 3, 8), null];
    private static readonly DateTimeOffset[] SomeMoments = [Called, Called.AddMinutes(30), Called.AddMilliseconds(250).ToOffset(TimeSpan.FromHours(-7))];

    /// <summary>Dates that nothing is computed from: their texts do not sort as they do.</summary>
    public static IEnumerable<FormCase> Compared() =>
    [
        Case("a date equal to one of no kind", x => x.LeftAt == new DateTime(2026, 3, 8)),
        Case("a date unequal to one of no kind", x => x.LeftAt != new DateTime(2026, 3, 8)),
        Case("a date equal to a fraction", x => x.LeftAt == Midnight.AddMilliseconds(500)),
        Case("a date after a whole second", x => x.LeftAt > Midnight),
        Case("a date from a whole second", x => x.LeftAt >= Midnight),
        Case("a date before a whole second", x => x.LeftAt < Midnight),
        Case("a date until a whole second", x => Midnight >= x.LeftAt),
        Case("a date after a fraction", x => x.LeftAt > Midnight.AddMilliseconds(50)),
        Case("a date until a fraction", x => x.LeftAt <= Midnight.AddMilliseconds(500)),
        Case("a date that may be null after a value", x => x.ArrivedAt > Midnight),
        Case("a date that may be null, unequal", x => x.ArrivedAt != Midnight),
        Case("a date's value until another", x => x.ArrivedAt!.Value <= Midnight, x => x.ArrivedAt <= Midnight),
        Case("a date between two", x => x.LeftAt >= new DateTime(2026, 3, 8) && x.LeftAt < new DateTime(2026, 3, 9)),
        Case("a date from the first there is", x => x.LeftAt > DateTime.MinValue),
        Case("a date in a list", x => SomeDates.Contains(x.LeftAt)),
        Case("a date that may be null, in a list", x => SomeDatesOrNone.Contains(x.ArrivedAt)),
        Case("a moment equal in another offset", x => x.CalledAt == Called),
        Case("a moment unequal in another offset", x => x.CalledAt != Called),
        Case("a moment after another", x => x.CalledAt > Called),
        Case("a moment from another", x => x.CalledAt >= Called.ToOffset(TimeSpan.FromHours(-9))),
        Case("a moment before another", x => x.CalledAt < Called),
        Case("a moment until another", x => x.CalledAt <= Called),
        Case("a moment that may be null, after another", x => x.AnsweredAt > Called),
        Case("a moment that may be null, unequal", x => x.AnsweredAt != Called),
        Case("a moment in a list", x => SomeMoments.Contains(x.CalledAt)),
        Case("a moment before noon of the next day", x => x.CalledAt < Called.AddMinutes(90) && x.CalledAt > Called.AddMinutes(-60)),
        Case("a moment kept in UTC, equal", x => x.BookedAt == Called),
        Case("a moment kept in UTC, after a fraction", x => x.BookedAt > Called.AddMilliseconds(250)),
        Case("a date kept in UTC, until another", x => x.PaidAt <= Midnight),
        Case("a date kept in UTC, unequal", x => x.PaidAt != Midnight),
        Case("any embedded one after a date", x => x.Stops.Any(stop => stop.At > Midnight)),
        Case("an embedded date until another", x => x.Last!.At <= Midnight, x => x.Last?.At <= Midnight),
    ];

    public static IEnumerable<FormCase> Kept() =>
    [
        Case("a label's default", x => (x.Before ?? x.Via) == Channel.Sms),
        Case("two labels", x => x.Before == x.Via),
        Case("two labels unequal", x => x.Before != x.Via),
        Case("a label chosen", x => (x.Total > 10 ? x.Via : Channel.Email) == Channel.Sms),
        Case("a label's default, in its order", x => (x.Before ?? Channel.Email) >= Channel.Sms),
        Case("a label's default, in a list", x => new[] { Channel.Sms }.Contains(x.Before ?? x.Via)),
        Case("two of a converter's values", x => x.Wanted == x.Grade),
        Case("two of a converter's values unequal", x => x.Wanted != x.Grade),
        Case("a converter's value by default", x => (x.Wanted ?? x.Grade) == GadgetGrade.Premium),
        Case("a converter's value by default, in its order", x => (x.Wanted ?? x.Grade) > GadgetGrade.Basic),
        Case("two spans of time", x => x.Took == x.Planned),
        Case("two spans of time unequal", x => x.Took != x.Planned),
        Case("two identifiers", x => x.Other == x.Token),
        Case("an identifier by default", x => (x.Other ?? x.Token) == Known),
        Case("an identifier by default, in a list", x => new[] { Known }.Contains(x.Other ?? x.Token)),
        Case("two days", x => x.Until > x.Day),
        Case("two days equal or later", x => x.Until >= x.Day),
        Case("a day by default", x => (x.Until ?? x.Day) == new DateOnly(2026, 3, 8)),
        Case("a sum a double does not hold", x => x.Fee + 0.2m == 0.3m),
        Case("a product a double does not hold", x => x.Fee * 3 == 59.97m),
        Case("a sum a double does not hold, unequal", x => x.Fee + 0.2m != 0.3m),
        Case("a product of small decimals", x => x.Fee * 0.0000000001m * 0.0000001m > 0.00000000000000001m),
        Case("a product of small decimals, exactly", x => x.Fee * 0.000012345m * 0.0000123m == 0.0000000000303687m),
        Case("a quotient of small decimals", x => x.Fee / 3000000000m > 0.00000000006666666m),
        Case("a remainder of a large decimal", x => x.Fee % 2 == 1),
        Case("a remainder by a tenth", x => x.Fee % 0.1m == 0),
        Case("a sum a float rounds", x => x.Draft + 0.2f == 0.3f),
        Case("a sum a float rounds to the even one", x => x.Draft + 1f == 16777216f),
        Case("a product a float rounds", x => x.Draft * 3 == 0.3f),
        Case("a product that leaves a float as it is", x => x.Draft * 1f == x.Draft && x.Draft > 0.2f),
        Case("a product that leaves a large float as it is", x => x.Draft * 1f == 16777216f),
        Case("a quotient a float rounds", x => x.Draft / 7f == 0.1f),
        Case("a remainder of a float", x => x.Draft % 0.1f == 0),
        Case("a remainder of a large float", x => x.Draft % 2 == 1),
        Case("a remainder of a float with digits to spare", x => x.Draft % 1 > 0.1232f),
        Case("a float computed with as a double", x => x.Draft * 2.0 == 0.20000000298023224),
        Case("a double as a float", x => (float)((double)x.Total / 3) == 1.6666666f),
        Case("a float in a list", x => new[] { 0.3f, 3f }.Contains(x.Draft * 3)),
        Case("a float negated, beside another", x => -x.Draft * 1f == 0.3f),
        Case("a list's Count", x => x.Stops.Count > 1),
        Case("a list's Count, computed with", x => x.Stops.Count * 2 > 3),
        Case("a list's Count, computed with as a decimal", x => x.Stops.Count * 0.1m == 0.3m),
        Case("a list's Count()", x => x.Stops.Count() * 0.1m == 0.3m),
        Case("divided by a list's Count", x => x.Total / x.Stops.Count > 5, x => x.Stops.Count > 0 && x.Total / x.Stops.Count > 5),
        Case("a list's Count beside a date", x => x.Stops.Count > 1 ? x.LeftAt > Midnight : x.Total > 3),
        Case("the Count of a list of a type with its own", x => x.Notes!.Count() * 2 > 3),
        Case("the Count of a set, and of a list that never changes", x => x.Ports.Count * 2 > 3 && x.Gates.Count > 1),
        Case("the Count of a list in a list", x => x.Grid.Any(row => row.Count > 1)),
        Case("a list's Count beside a function the SDK has", x => x.Stops.Count > x.Id.IndexOf("3")),
        Case("a text's Count()", x => x.Last!.Port!.Count() * 2 > 8, x => x.Last?.Port?.Length * 2 > 8),
        Case("a member of an interface", x => ((IPaid)x).PaidAt!.Value.Date == Midnight, x => x.PaidAt?.Date == Midnight),
    ];

    public static IEnumerable<FormCase> Embedded() =>
    [
        Case("any embedded one computed", x => x.Stops.Any(stop => stop.Price * stop.Quantity > 10)),
        Case("no embedded one computed", x => !x.Stops.Any(stop => stop.Price * stop.Quantity > 10)),
        Case("any embedded one beside the document's own", x => x.Stops.Any(stop => stop.Price * stop.Quantity > x.Total)),
        Case("no embedded one beside the document's own", x => !x.Stops.Any(stop => stop.Price * stop.Quantity > x.Total)),
        Case("any embedded one's year", x => x.Stops.Any(stop => stop.At.Year == 2026 && stop.Port!.Trim() == "porto"), x => x.Stops.Any(stop => stop.At.Year == 2026 && stop.Port?.Trim() == "porto")),
        Case("any embedded one's year beside the document's", x => x.Stops.Any(stop => stop.At.Year == x.LeftAt.Year)),
        Case("any embedded date after the document's", x => x.Stops.Any(stop => stop.At > x.LeftAt)),
        Case("any embedded date equal to the document's", x => x.Stops.Any(stop => stop.At == x.LeftAt)),
        Case("no embedded date until one of the document's that may be null", x => !x.Stops.Any(stop => stop.At <= x.ArrivedAt)),
        Case("an embedded clause beside a year of the document's", x => x.Stops.Any(stop => stop.Quantity > 2 && x.LeftAt.Year == 2026)),
        Case("an embedded clause beside a date of the document's", x => x.Stops.Any(stop => stop.Quantity > 1 && x.LeftAt < Midnight.AddMilliseconds(500))),
        Case("an embedded value computed", x => x.Last!.Price * 2 > x.Last.Quantity, x => x.Last is { } last && last.Price * 2 > last.Quantity),
        Case("an embedded text computed", x => x.Last!.Port!.Trim() == "faro", x => x.Last?.Port?.Trim() == "faro"),
        Case("an embedded date's year", x => x.Last!.At.Year == 2026, x => x.Last?.At.Year == 2026),
        Case("an embedded clause beside one of the document's", x => x.Stops.Any(stop => stop.Quantity > 2) && x.Total * 2 > 20),
    ];

    /// <summary>The rows, and what they read back as: a date kept in UTC has no offset of its own.</summary>
    private async Task<(string Partition, List<Voyage> Rows)> ReadingAsync()
    {
        if (_read is null)
        {
            foreach (var row in Rows(Partition))
            {
                await Voyages.AddAsync(row);
            }

            await Uow.CommitAsync();
            _read = Partition;
        }

        var rows = Rows(_read);
        rows.ForEach(row => row.BookedAt = row.BookedAt.ToUniversalTime());
        return (_read, rows);
    }

    private static string Text(Voyage row) => string.Create(CultureInfo.InvariantCulture,
        $"[{row.Id} left={row.LeftAt:O} arrived={row.ArrivedAt:O} called={row.CalledAt:O} answered={row.AnsweredAt:O} booked={row.BookedAt:O} paid={row.PaidAt:O} total={row.Total}]");

    [TestCaseSource(nameof(Dates)), TestCaseSource(nameof(OffsetDates)), TestCaseSource(nameof(Compared)), TestCaseSource(nameof(Kept)), TestCaseSource(nameof(Embedded))]
    public async Task A_filter_computes_with_what_the_document_holds(FormCase computed)
    {
        var (partition, rows) = await ReadingAsync();
        var negated = Expression.Lambda<Func<Voyage, bool>>(Expression.Not(computed.Filter.Body), computed.Filter.Parameters);
        foreach (var (filter, expected) in new[] { (computed.Filter, rows.Where(computed.InMemory).ToList()), (negated, rows.Where(row => !computed.InMemory(row)).ToList()) })
        {
            var found = (await Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition))).Select(row => row.Id).ToHashSet();
            var wrong = rows.Where(row => found.Contains(row.Id) != expected.Contains(row)).ToList();
            Assert.That(wrong, Is.Empty, $"{filter}: {wrong.Count} rows wrong, such as\n{string.Join("\n", wrong.Take(3).Select(row => (found.Contains(row.Id) ? "too many " : "left out ") + Text(row)))}");
        }

        Assert.That(rows.Any(computed.InMemory) && !rows.All(computed.InMemory), "a filter that every row meets, or none, proves nothing");
    }

    /// <summary>
    ///     A member declared with <c>[DateStorage]</c> is a moment, and so is what is compared with it, on whichever side it is
    ///     written. Any other member is a clock, and a value beside it is one too, in the same comparison.
    /// </summary>
    [Test]
    public async Task A_value_is_what_it_is_beside_the_member_it_is_compared_with([Values] DateTimeKind kind)
    {
        var (partition, rows) = await ReadingAsync();
        var value = DateTime.SpecifyKind(Midnight, kind);
        var moment = kind == DateTimeKind.Local ? value.ToUniversalTime() : Midnight;
        var last = value.AddDays(1);
        DateTime[] values = [value];
        DateTime[] kinds = [DateTime.SpecifyKind(Midnight, DateTimeKind.Local), value, Midnight];
        foreach (var (filter, expected) in new (Expression<Func<Voyage, bool>>, Func<Voyage, bool>)[]
                 {
                     (x => x.PaidAt >= value, x => x.PaidAt >= moment), (x => kinds.Contains(x.PaidAt!.Value), x => x.PaidAt == Midnight || x.PaidAt == kinds[0].ToUniversalTime()),
                     (x => (x.PaidAt ?? value) > x.LeftAt, x => (x.PaidAt ?? Midnight) > x.LeftAt), (x => x.LeftAt < (x.PaidAt ?? value), x => (x.PaidAt ?? Midnight) > x.LeftAt),
                     (x => (x.PaidAt ?? x.LeftAt) >= value, x => x.PaidAt == null ? x.LeftAt >= Midnight : x.PaidAt >= moment),
                     (x => values.Contains(x.PaidAt ?? x.LeftAt), x => x.PaidAt == null ? x.LeftAt == Midnight : x.PaidAt == moment),
                     (x => values.Contains(x.PaidAt ?? value), x => (x.PaidAt ?? moment) == moment),
                     (x => (x.PaidAt ?? value).Hour == value.Hour, x => (x.PaidAt ?? value).Hour == value.Hour), (x => (x.PaidAt ?? value) != null, x => true),
                     (x => (x.PaidAt ?? value).AddDays(x.Total - x.Total) >= value, x => (x.PaidAt ?? moment) >= moment),
                     (x => x.PaidAt!.Value.Date == value, x => x.PaidAt?.Date == Midnight), (x => x.PaidAt!.Value.AddDays(1) >= last, x => x.PaidAt >= moment),
                 })
        {
            var found = await Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition));
            Assert.That(found.Select(row => row.Id).Order(), Is.EqualTo(rows.Where(expected).Select(row => row.Id).Order()).And.Not.Empty, filter.ToString());
        }
    }

    /// <summary>A span of time is a text that does not sort as it does (<c>"1.00:00:00"</c> is before <c>"23:00:00"</c>), and neither does an identifier.</summary>
    [Test]
    public async Task What_a_document_does_not_hold_as_it_reads_is_neither_ordered_nor_computed_with()
    {
        var (partition, _) = await ReadingAsync();
        foreach (var (filter, member) in new (Expression<Func<Voyage, bool>>, string)[]
                 {
                     (x => x.Took > x.Planned, nameof(Voyage.Took)), (x => !(x.Took <= x.Planned), nameof(Voyage.Took)),
                     (x => (x.Planned ?? x.Took) > TimeSpan.FromHours(1), nameof(Voyage.Planned)), (x => x.Token >= x.Other, nameof(Voyage.Token)),
                 })
        {
            var options = new QueryOptions<Voyage>().Where(x => x.Category == partition);
            var refusal = Assert.CatchAsync<NotSupportedException>(() => Voyages.GetFilteredAsync(filter, options), filter.ToString());
            Assert.That(refusal!.Message, Does.Contain($"'{member}'").And.Contain("Cosmos DB has no exact expression"), filter.ToString());
        }
    }

    [Test]
    public async Task Nothing_computed_is_in_an_empty_list()
    {
        var (partition, rows) = await ReadingAsync();
        int[] none = [];
        DateTime[] never = [];
        foreach (var (filter, expected) in new (Expression<Func<Voyage, bool>>, Func<Voyage, bool>)[]
                 {
                     (x => none.Contains(x.LeftAt.Year), x => false), (x => !none.Contains(x.LeftAt.Year), x => true), (x => never.Contains(x.LeftAt), x => false),
                     (x => none.Contains(x.Total * 2) || x.LeftAt.Year == 2026, x => x.LeftAt.Year == 2026), (x => x.Stops.Any(stop => none.Contains(stop.Quantity * 2)), x => false),
                     (x => x.Stops.Any(stop => !none.Contains(stop.Quantity * 2)), x => x.Stops.Count > 0),
                 })
        {
            var found = await Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition));
            Assert.That(found.Select(row => row.Id).Order(), Is.EqualTo(rows.Where(expected).Select(row => row.Id).Order()), filter.ToString());
        }
    }

    /// <summary>C# throws over the Count of a null list: a document without the list meets neither the test nor its negation, so that no write takes it.</summary>
    [Test]
    public async Task The_Count_of_a_list_counts_it_where_there_is_one()
    {
        var (partition, rows) = await ReadingAsync();
        foreach (var (filter, expected) in new (Expression<Func<Voyage, bool>>, Func<Voyage, bool>)[]
                 {
                     (x => x.Flags!.Count == 2, x => x.Flags?.Count == 2), (x => x.Flags!.Count != 2, x => x.Flags is { Count: not 2 }), (x => x.Flags!.Count * 2 > 3, x => x.Flags?.Count * 2 > 3),
                     (x => !(x.Flags!.Count * 2 > 3), x => x.Flags?.Count * 2 <= 3), (x => !(x.Flags!.Count > 1), x => x.Flags?.Count <= 1), (x => !(x.Flags!.Count() > 1), x => x.Flags?.Count <= 1),
                     (x => x.Flags!.Count == 2 || x.LeftAt.Year < 1600, x => x.Flags?.Count == 2 || x.LeftAt.Year < 1600), (x => x.Flags!.Count % 2 != 0, x => x.Flags?.Count % 2 == 1),
                     (x => x.Crew!.Length > 1, x => x.Crew?.Length > 1), (x => !(x.Crew!.Length * 2 > 3), x => x.Crew?.Length * 2 <= 3),
                     // Beside a member that may be null, whose lack the negation does answer for.
                     (x => x.Flags!.Count != x.Limit, x => x.Flags != null && x.Flags.Count != x.Limit), (x => !(x.Flags!.Count > x.Limit), x => x.Flags != null && !(x.Flags.Count > x.Limit)),
                     (x => !((x.Flags!.Count > 1 ? x.Total : 0) > 3), x => x.Flags != null && !((x.Flags.Count > 1 ? x.Total : 0) > 3)),
                     (x => ((x.Flags!.Count * x.Limit) ?? 0) == 0, x => x.Flags != null && ((x.Flags.Count * x.Limit) ?? 0) == 0),
                     // Where the test says what a list that is not there counts for.
                     (x => (x.Flags == null ? 0 : x.Flags.Count) == 0, x => (x.Flags?.Count ?? 0) == 0), (x => ((int?)x.Flags!.Count ?? 0) * 2 < 3, x => (x.Flags?.Count ?? 0) * 2 < 3),
                     (x => !((x.Flags == null ? 0 : x.Flags.Count) > 1), x => !((x.Flags?.Count ?? 0) > 1)), (x => (x.Limit ?? x.Flags!.Count) == 1, x => (x.Limit ?? x.Flags?.Count) == 1),
                 })
        {
            var found = await Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition));
            Assert.That(found.Select(row => row.Id).Order(), Is.EqualTo(rows.Where(expected).Select(row => row.Id).Order()).And.Not.Empty, filter.ToString());
        }
    }

    /// <summary>A test may take a document for one of a derived type, whose members the queried type does not have.</summary>
    [Test]
    public async Task A_member_of_a_derived_type_is_read_through_its_cast()
    {
        var partition = $"cruises-{Guid.NewGuid():N}";
        var container = Database.GetContainer(CosmosTestServer.ContainerName);
        for (var index = 0; index < 4; index++)
        {
            var cruise = new Cruise { Id = $"c{index}", Category = partition, Boards = Midnight.AddMilliseconds(index * 500 - 500), Decks = index, Note = Midnight.AddMilliseconds(index * 500), Docks = index % 2 == 0 ? null : Midnight.AddYears(index - 1) };
            await container.CreateItemAsync(cruise, new PartitionKey(partition));
        }

        await Voyages.AddAsync(new Voyage { Id = "v", Category = partition });
        await Uow.CommitAsync();
        foreach (var (filter, expected) in new (Expression<Func<Voyage, bool>>, string)[]
                 {
                     (x => ((Cruise)x).Boards > Midnight, "c2 c3"), (x => ((Cruise)x).Boards == Midnight, "c1"), (x => ((Cruise)x).Boards.AddHours(1) <= Midnight.AddHours(1), "c0 c1"),
                     (x => (x as Cruise)!.Boards.Second == 59, "c0"), (x => ((Cruise)x).Decks * 2 > 3, "c2 c3"), (x => ((Cruise)x).Decks > 2, "c3"),
                     (x => ((Cruise)x).Decks * 0.1m == 0.3m && ((Cruise)x).Boards > Midnight, "c3"),
                     // A voyage has no decks: it meets neither the test nor its negation, so that no write takes it.
                     (x => !(((Cruise)x).Decks * 2 > 3), "c0 c1"), (x => ((IDecked)x).Decks + ((Cruise)x).Decks > 3, "c2 c3"), (x => !(((Cruise)x).Decks > 2), "c0 c1 c2"), (x => !(((Cruise)x).Boards > Midnight), "c0 c1"), (x => ((Cruise)x).Boards != Midnight, "c0 c2 c3"),
                     (x => ((Cruise)x).Docks.HasValue ? ((Cruise)x).Docks!.Value.Year == 2026 : ((Cruise)x).Decks == 2, "c1 c2"), (x => ((Cruise)x).Docks!.Value.AddDays(1) > Midnight.AddYears(1), "c3"),
                     (x => ((Span)x.Period!).From > Midnight, ""), (x => ((Cruise)x).Note > Midnight, "c1 c2 c3"), (x => ((Cruise)x).Note.Year == 2026, "c0 c1 c2 c3"),
                 })
        {
            var found = await Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition));
            Assert.That(string.Join(' ', found.Select(row => row.Id).Order()), Is.EqualTo(expected), filter.ToString());
        }
    }

    [Test]
    public async Task What_a_document_does_not_hold_as_a_member_is_refused()
    {
        var (partition, _) = await ReadingAsync();
        foreach (var (filter, reason) in new (Expression<Func<Voyage, bool>>, string)[]
                 {
                     (x => x.Rank * 2 > 3, "'Rank' is a field"), (x => !(x.Rank * 2 > 3), "'Rank' is a field"), (x => x.Photo!.Length > 100, "does not hold as an array"),
                     (x => x.Seats!.Count > 1, "does not hold as an array"), (x => !(x.Seats!.Count * 2 > 3), "does not hold as an array"), (x => x.Notes!.Count * 2 > 3, "call Count()"),
                     (x => x.Seats!.Keys.Count > 1, "call Count()"), (x => x.Seats!.ToList().Count > 1, "call Count()"), (x => x.Photo!.ToList().Count > 1, "call Count()"),
                     (x => new int[0].Contains((x.Flags ?? x.Crew!.ToList()).Count), "call Count()"), (x => x.Note!.Length > ((Cruise)x).Note.Year, "Test each apart"),
                 })
        {
            Assert.That(() => Voyages.GetFilteredAsync(filter, new QueryOptions<Voyage>().Where(x => x.Category == partition)),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains(reason), filter.ToString());
            Assert.That(() => Voyages.DeleteManyAsync(filter), Throws.TypeOf<NotSupportedException>().With.Message.Contains(reason), filter.ToString());
        }
    }

    [Test]
    public async Task A_write_by_the_Count_of_a_list_takes_the_documents_a_read_finds()
    {
        var partition = $"counts-{Guid.NewGuid():N}";
        for (var index = 0; index < 6; index++)
        {
            await Voyages.AddAsync(new Voyage { Id = $"w{index}", Category = partition, Stops = Enumerable.Range(0, index % 3).Select(_ => new Stop()).ToList() });
        }

        await Uow.CommitAsync();
        Assert.That(await Voyages.UpdateManyAsync(x => x.Category == partition && x.Stops.Count * 2 > 3, x => new Voyage { Total = 7 }), Is.EqualTo(2));
        Assert.That(await Voyages.UpdateManyAsync(x => x.Category == partition && x.Stops.Count == 1, x => new Voyage { Total = 8 }), Is.EqualTo(2));
        Assert.That((await Voyages.GetAllAsync(new QueryOptions<Voyage>().Where(x => x.Category == partition))).OrderBy(row => row.Id).Select(row => row.Total), Is.EqualTo(new[] { 0m, 8, 7, 0, 8, 7 }));
        Assert.That(await Voyages.DeleteManyAsync(x => x.Category == partition && x.Stops.Count() < 1), Is.EqualTo(2));
    }

    [Test]
    public async Task A_projection_counts_the_embedded_ones_a_test_beside_the_document_finds()
    {
        var (partition, rows) = await ReadingAsync();

        var found = (await Voyages.GetMappedAsync(x => new { x.Id, Dear = x.Stops.Count(stop => stop.Price * stop.Quantity > x.Total), Leaves = x.Stops.Any(stop => stop.At == x.LeftAt) },
            new QueryOptions<Voyage>().Where(x => x.Category == partition))).ToList();

        Assert.That(found.OrderBy(row => row.Id), Is.EqualTo(rows.OrderBy(row => row.Id)
            .Select(x => new { x.Id, Dear = x.Stops.Count(stop => stop.Price * stop.Quantity > x.Total), Leaves = x.Stops.Any(stop => stop.At == x.LeftAt) })));
        Assert.That(found.Any(row => row.Dear > 0) && found.Any(row => row.Leaves));
    }

    [Test]
    public async Task A_window_over_labels_in_their_order_skips_the_rows_a_computed_filter_finds()
    {
        var (partition, rows) = await ReadingAsync();
        var expected = rows.Where(row => row.Total * 2 > 10 && row.LeftAt.Year == 2026).OrderByDescending(row => row.Via).ThenBy(row => row.Id).Select(row => row.Id).ToList();
        var first = expected.Count(id => rows.Single(row => row.Id == id).Via == Channel.Sms);
        Assert.That(first, Is.GreaterThan(2));

        // Each label is a query of its own, and one the window passes whole is counted.
        var found = await Voyages.GetAllAsync(new QueryOptions<Voyage>().Where(x => x.Category == partition && x.Total * 2 > 10 && x.LeftAt.Year == 2026)
            .OrderByDescending(x => x.Via).ThenBy(x => x.Id).Skip(first + 2).Take(5));

        Assert.That(found.Select(row => row.Id).ToList(), Is.EqualTo(expected.Skip(first + 2).Take(5)).And.Count.EqualTo(5));
    }
}
