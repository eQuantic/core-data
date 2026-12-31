using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;

namespace eQuantic.Core.Data.ComputedFilters.Contract;

/// <summary>A shipment whose members sit on the edges stores and C# disagree over: halves, negatives, nulls, white space, year ends.</summary>
public sealed class Shipment : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>The partition, where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Category { get; set; } = "";

    [Modeling.Facet(Length = 40, Comparison = Modeling.TextComparison.Ordinal)]
    public string? Name { get; set; }

    /// <summary>Never null.</summary>
    [Modeling.Facet(Length = 40, Comparison = Modeling.TextComparison.Ordinal)]
    public string Code { get; set; } = "";

    public decimal Total { get; set; }

    public decimal? Discount { get; set; }

    public double Weight { get; set; }

    public double? Volume { get; set; }

    public float Draft { get; set; }

    public float? Keel { get; set; }

    public int Quantity { get; set; }

    public int? Packs { get; set; }

    public DateTime PlacedAt { get; set; }

    public DateTime? ShippedAt { get; set; }

    public DateTime? ReturnedAt { get; set; }

    public ShipmentState State { get; set; }

    public bool? Fragile { get; set; }

    [Modeling.Facet(Length = 40)]
    public string? CarrierId { get; set; }

    public Carrier? Carrier { get; set; }

    public List<Leg>? Legs { get; set; }

    /// <summary>A text kept in the collation the store gives a column by itself.</summary>
    [Modeling.Facet(Length = 40)]
    public string? Note { get; set; }

    /// <summary>What a set-based write marks.</summary>
    public bool Marked { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>Kept as its number.</summary>
public enum ShipmentState
{
    Draft = 0,
    Open = 1,
    Paid = 2,
}

/// <summary>Who carries a shipment, for a filter across a reference.</summary>
public sealed class Carrier : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>The partition, where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Category { get; set; } = "";

    [Modeling.Facet(Length = 40, Comparison = Modeling.TextComparison.Ordinal)]
    public string? Name { get; set; }

    /// <summary>Of more digits than a server may send.</summary>
    public float Toll { get; set; } = 1f / 3;

    /// <summary>On either side of half past one of the same day, by an hour that a zone's offset may cross.</summary>
    public DateTime? Since { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A part of a shipment's way, for a filter that reads the related rows beside the shipment's own members.</summary>
public sealed class Leg : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>The partition, where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Category { get; set; } = "";

    [Modeling.Facet(Length = 40)]
    public string ShipmentId { get; set; } = "";

    public int Distance { get; set; }

    [Modeling.Facet(Length = 40)]
    public string? CarrierId { get; set; }

    public Carrier? Carrier { get; set; }

    /// <summary>Of more digits than a server may send.</summary>
    public float Toll { get; set; } = 16_777_215f;

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A filter, and what it answers in memory: the same expression, but where C# would throw on a null member.</summary>
/// <param name="Text">The filter as it is written, for the test's name.</param>
/// <param name="Filter">The filter the store runs.</param>
/// <param name="InMemory">What a row answers.</param>
public sealed record ComputedCase(string Text, Expression<Func<Shipment, bool>> Filter, Func<Shipment, bool> InMemory)
{
    public override string ToString() => Text;

    /// <summary>The filter negated.</summary>
    public ComputedCase Negated() => new($"!({Text})",
        Expression.Lambda<Func<Shipment, bool>>(Expression.Not(Filter.Body), Filter.Parameters), row => !InMemory(row));
}

/// <summary>
///     The filters that compute, and the rows they are asked of, the same for every store. Each is checked against LINQ to
///     Objects over the same rows. Where C# throws over a null (<c>x.Name.Length</c>, <c>x.ShippedAt.Value</c>), the value is
///     null, and a comparison with it answers what a lifted one does.
/// </summary>
public static class ComputedFilterShapes
{
    private static readonly DateTime Since = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Day = new(2026, 3, 8, 0, 0, 0, DateTimeKind.Utc);

    private static readonly string?[] Names =
        [null, "", "  ", "\t", "o1", "O1", " o1 ", "\tab ", "porto", "a\r\n", "bob%", "carrier-1", "\u00a0x\u2003"];

    // Texts in characters that every character set has. The last four are codes, two of them but for their case, which only
    // the comparison the code declares tells. Eleven, so that each meets every code.
    private static readonly string?[] Notes = [null, "", "north", "\tsouth ", "caf\u00e9 5", "west-1", "\u00a0", "o1", "O1", "x-2", "X-3"];

    private static readonly int[] Years = [2024, 2025, 2027];
    private static readonly int?[] Sums = [null, 2, 4];
    private static readonly string[] Trimmed = ["o1", "ab"];

    // Days as the machine's own calendar has them, which C# compares by the wall and not by the moment.
    private static readonly DateTime[] LocalDays = [new(2026, 7, 7, 0, 0, 0, DateTimeKind.Local), new(2026, 7, 8, 0, 0, 0, DateTimeKind.Local)];

    private static readonly decimal[] Totals = [-10.9m, -2.5m, -1.5m, -0.5m, 0m, 0.5m, 1.5m, 2.5m, 9.9m, 10m, 10.5m, 10.9m, 101m, 2.345m];

    private static readonly DateTime[] Dates =
    [
        Utc(2025, 12, 31, 23, 59, 59), Utc(2026, 1, 1), Utc(2026, 1, 1, 1), Utc(2026, 1, 31, 12), Utc(2024, 2, 29, 8, 30),
        Utc(2026, 3, 7, 12), Utc(2026, 3, 8, 1, 30), Utc(2026, 3, 8, 23, 59, 59), Utc(2026, 3, 9), Utc(2026, 12, 31, 22, 0, 1), Utc(2027, 1, 1),
    ];

    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    /// <summary>The carriers a shipment refers to.</summary>
    /// <param name="category">The partition the rows are in, where the store has one.</param>
    public static List<Carrier> Carriers(string category = "") =>
    [
        new() { Id = $"{category}c0", Category = category, Name = "o1", Since = Utc(2026, 3, 8, 3) },
        new() { Id = $"{category}c1", Category = category, Name = null, Since = Utc(2026, 3, 7, 22) },
        new() { Id = $"{category}c2", Category = category, Name = "porto" },
    ];

    /// <summary>Up to three legs of each shipment, by turns with a carrier and without one.</summary>
    /// <param name="category">The partition the rows are in, where the store has one.</param>
    public static List<Leg> Legs(string category = "")
    {
        var carriers = Carriers(category);
        return Rows(category).SelectMany((row, index) => Enumerable.Range(0, index % 4).Select(leg => new Leg
        {
            Id = $"{row.Id}-{leg}",
            Category = category,
            ShipmentId = row.Id,
            Distance = (index + leg * 5) % 9 - 3,
            CarrierId = (index + leg) % 4 == 3 ? null : carriers[(index + leg) % 4].Id,
        })).ToList();
    }

    /// <summary>The rows in memory, each with its carrier and its legs.</summary>
    /// <param name="category">The partition the rows are in, where the store has one.</param>
    public static List<Shipment> Related(string category = "")
    {
        var carriers = Carriers(category).ToDictionary(carrier => carrier.Id);
        var legs = Legs(category);
        legs.ForEach(leg => leg.Carrier = leg.CarrierId is null ? null : carriers[leg.CarrierId]);
        var rows = Rows(category);
        rows.ForEach(row =>
        {
            row.Carrier = row.CarrierId is null ? null : carriers[row.CarrierId];
            row.Legs = legs.Where(leg => leg.ShipmentId == row.Id).ToList();
        });
        return rows;
    }

    /// <summary>Rows whose members go round their edges at different paces, so that every pair of them meets.</summary>
    /// <param name="category">The partition the rows are in, where the store has one.</param>
    public static List<Shipment> Rows(string category = "")
    {
        var carriers = Carriers(category);
        return Enumerable.Range(0, 154).Select(index => new Shipment
        {
            Id = $"{category}s{index:D3}",
            Category = category,
            Name = Names[index % Names.Length],
            Code = index % 3 == 0 ? "o1" : $"x-{index % 5}",
            Total = Totals[index % Totals.Length],
            Discount = (index % 5) switch { 0 => null, 1 => 10m, 2 => 3m, 3 => 0m, _ => 2.5m },
            Weight = (index % 9) switch { 0 => -2.5, 1 => -0.4, 2 => 0.5, 3 => 1.5, 4 => 2.5, 5 => 2.9, 6 => 16, 7 => 100.25, _ => 0 },
            Volume = (index % 6) switch { 0 => null, 1 => 2, 2 => 2.9, 3 => -2.9, 4 => 0.5, _ => 4 },
            Draft = (index % 11) switch { 0 => 0.1f, 1 => -0.1f, 2 => 0.2f, 3 => 0.3f, 4 => 1f / 3, 5 => 16_777_216f, 6 => 2.5f, 7 => 0.7f, 8 => 1e-3f, 9 => 1.1f, _ => 0 },
            Keel = (index % 7) switch { 0 => null, 1 => 0.2f, 2 => 0.1f, 3 => 3f, 4 => -0.7f, 5 => 0.7f, _ => 10f },
            Quantity = index % 10 - 3,
            Packs = (index % 7) switch { 0 => null, var rest => rest - 3 },
            PlacedAt = Dates[index % Dates.Length],
            ShippedAt = index % 4 == 0 ? null : Dates[index * 3 % Dates.Length].AddHours(index % 3),
            ReturnedAt = index % 3 == 0 ? null : Dates[index * 3 % Dates.Length].AddHours(index % 3),
            State = (ShipmentState)(index % 3),
            Fragile = (index % 5) switch { 0 or 1 => null, 2 or 3 => true, _ => false },
            CarrierId = index % 4 == 3 ? null : carriers[index % 4].Id,
            Note = Notes[index % Notes.Length],
        }).ToList();
    }

    /// <summary>Rows with the doubles that no float has: past the largest one, halfway to it, and too small for the smallest.</summary>
    public static List<Shipment> Extremes(string category = "") =>
        Rows(category).Take(9).Zip(new[] { 1e300, -1e300, 3.4028235E38, 3.4028235677973366E38, 1e-50, 2.9, 2.9000000953674316, -0.4, 3e38 }, (row, weight) =>
        {
            (row.Id, row.Code, row.Weight, row.Volume) = ($"{category}extreme{weight}", "extreme", weight, weight > 1 ? weight : null);
            row.Draft = weight == 3e38 ? 3e38f : 2.9f;
            return row;
        }).ToList();

    /// <summary>What is asked of them: each answers as C# does, and none fails the statement for a row it cannot cast.</summary>
    public static IEnumerable<Expression<Func<Shipment, bool>>> AskedOfExtremes()
    {
        var many = Enumerable.Range(0, 200).Select(index => index + 0.5f).Append(2.9f).Append(float.MaxValue).ToArray();
        float? wanted = 2.9f;
        double? limit = 2.9;
        return
        [
            x => (float)x.Weight == 2.9f, x => (float)x.Weight != 2.9f, x => (float)x.Weight > 2.9f, x => (float)x.Weight <= 2.9f, x => 2.9f <= (float)x.Weight, x => !((float)x.Weight < 2.9f),
            x => (float)x.Weight == float.MaxValue, x => (float)x.Weight > float.MaxValue, x => (float)x.Weight == float.PositiveInfinity, x => (float)x.Weight < float.PositiveInfinity,
            x => (float)x.Weight <= float.NegativeInfinity, x => (float)x.Weight > float.NegativeInfinity, x => (float)x.Weight == 0f, x => (float)x.Weight > 2.9,
            x => (float?)x.Volume == 2.9f, x => (float?)x.Volume != 2.9f, x => !((float?)x.Volume > 2.9f), x => (float?)x.Volume <= float.PositiveInfinity, x => (float?)x.Volume == null,
            x => new[] { 2.9f, float.MaxValue }.Contains((float)x.Weight), x => !new[] { 2.9f, float.PositiveInfinity }.Contains((float)x.Weight), x => many.Contains((float)x.Weight),
            x => (float)x.Weight == wanted, x => (float)x.Weight != wanted, x => (float)x.Weight > limit, x => x.Draft > limit,
            x => new float?[] { 2.9f, null }.Contains((float)x.Weight), x => new float?[] { 2.9f, null }.Contains((float?)x.Volume), x => (float)x.Weight >= x.Draft, x => (float)x.Weight == x.Draft, x => (float)x.Weight < x.Draft,
            x => (float)x.Weight == 2.9, x => (float)x.Weight != 2.9, x => (float)x.Weight <= limit, x => 2.9 < (float)x.Weight, x => (float?)x.Volume != limit, x => !((float?)x.Volume <= limit),
            x => new[] { 2.9, 2.9000000953674316 }.Contains((float)x.Weight), x => !((float?)x.Volume <= float.PositiveInfinity), x => !((float?)x.Volume >= float.NegativeInfinity),
            x => (float?)x.Volume > float.PositiveInfinity, x => !((float?)x.Volume > float.PositiveInfinity), x => (float)x.Weight >= double.NegativeInfinity,
            x => (float)x.Weight * 3f > 1f, x => (float)x.Weight * 3f == 2.9f * 3f, x => (float)x.Weight * 3f == float.PositiveInfinity, x => (float)x.Weight - x.Draft < 1f,
            x => new float?[] { 2.9f, null }.Contains((float?)x.Volume) && x.Weight != 0, x => !new float?[] { 2.9f, null }.Contains((float?)x.Volume), x => new double?[] { 2.9000000953674316, null }.Contains((float?)x.Volume),
            x => (float)x.Weight * 2f == 0f, x => ((float)x.Weight * 0.7f + 1f) * 1.3f == (2.9f * 0.7f + 1f) * 1.3f,
        ];
    }

    /// <summary>What a filter's rows differ by from LINQ to Objects', or null.</summary>
    public static string? Difference(string filter, IEnumerable<string> actual, IEnumerable<Shipment> expected)
    {
        var found = actual.ToHashSet();
        var wanted = expected.ToDictionary(row => row.Id);
        var missing = wanted.Values.Where(row => !found.Contains(row.Id)).ToList();
        var extra = Rows().Concat(Rows("a")).Concat(Rows("b")).Where(row => found.Contains(row.Id) && !wanted.ContainsKey(row.Id)).ToList();
        return missing.Count == 0 && extra.Count == 0
            ? null
            : $"{filter}: {found.Count} rows for {wanted.Count}\n  left out: {Sample(missing)}\n  too many: {Sample(extra)}";

        static string Sample(IReadOnlyList<Shipment> rows) => rows.Count == 0 ? "none" : $"{rows.Count}, such as " + string.Join("; ", rows.Take(3).Select(row =>
            $"[{row.Id} name={(row.Name is null ? "null" : $"\"{Uri.EscapeDataString(row.Name)}\"")} total={row.Total} discount={row.Discount?.ToString() ?? "null"} " +
            $"weight={row.Weight} volume={row.Volume?.ToString() ?? "null"} qty={row.Quantity} packs={row.Packs?.ToString() ?? "null"} " +
            $"placed={row.PlacedAt:s} shipped={row.ShippedAt?.ToString("s") ?? "null"} returned={row.ReturnedAt?.ToString("s") ?? "null"}]"));
    }

    private static ComputedCase Case(string text, Expression<Func<Shipment, bool>> filter, Func<Shipment, bool>? inMemory = null) =>
        new(text, filter, inMemory ?? filter.Compile());

    /// <summary>Two members, arithmetic, defaults, conditions and casts.</summary>
    public static IEnumerable<ComputedCase> Numbers() =>
    [
        Case("two dates", x => x.ShippedAt > x.PlacedAt),
        Case("two dates, the other way", x => x.PlacedAt >= x.ShippedAt),
        Case("two nullable members equal", x => x.ShippedAt == x.ReturnedAt),
        Case("two nullable members unequal", x => x.ShippedAt != x.ReturnedAt),
        Case("two texts", x => x.Name == x.Code),
        Case("a whole number and a decimal", x => x.Quantity > x.Total),
        Case("a product", x => x.Total * x.Quantity > 20),
        Case("a product widened before it overflows", x => (long)(x.Quantity * 300_000_000) * x.Packs > 2_000_000_000L),
        Case("a sum of whole numbers", x => x.Quantity + 2 == 5),
        Case("a sum with a member that may be null", x => x.Quantity + x.Packs > 3),
        Case("a sum unequal over a null", x => x.Quantity + x.Packs != 3),
        Case("a difference on the right", x => x.Total < x.Quantity - 3),
        Case("a negated member", x => -x.Quantity > 1),
        Case("a quotient of decimals", x => x.Total / 4 > 2.6m),
        Case("whole division", x => x.Quantity / 2 == 1),
        Case("whole division of negatives", x => x.Quantity / 2 == -1),
        Case("whole division of a value", x => 7 / (x.Quantity * 2 + 7) == 1),
        Case("whole division guarded from zero", x => (x.Quantity == 0 ? 0 : 12 / x.Quantity) > 3),
        Case("division guarded from zero", x => (x.Volume != 0 ? x.Weight / x.Volume : 0) > 1),
        Case("whole division by a member that may be null", x => x.Packs / 2 == 1),
        Case("a remainder", x => x.Quantity % 2 == 0),
        Case("a remainder of negatives", x => x.Quantity % 2 == -1),
        Case("a remainder of decimals", x => x.Total % 2 == 0.5m),
        Case("a remainder of decimals that leaves nothing", x => x.Total % 2 == 0),
        Case("a remainder of decimals by a tenth", x => x.Total % 0.1m == 0),
        Case("a remainder of decimals by more than a tenth", x => x.Total % 0.3m == 0.1m),
        Case("a remainder of doubles", x => x.Weight % 2 == 0.5),
        Case("a comparison of floating numbers", x => x.Draft == 0.1f),
        Case("a comparison of floating numbers, above", x => x.Draft > 0.1f),
        Case("a comparison of floating numbers, or the same", x => x.Keel >= 0.7f),
        Case("a comparison of floating numbers in a list", x => new[] { 0.1f, 0.7f }.Contains(x.Draft)),
        Case("a comparison of floating numbers with a double", x => x.Draft == 0.1 || x.Draft == 0.3f),
        Case("a comparison of floating numbers with a double, above", x => x.Draft > 0.1),
        Case("a comparison of floating numbers with a double, or the same", x => x.Keel >= 0.7),
        Case("a comparison of floating numbers with a double, below", x => x.Draft < 0.7),
        Case("a comparison of floating numbers with a double that is one", x => x.Draft <= 2.5),
        Case("a comparison of floating numbers with a double past any of them", x => x.Draft < 1e300 && x.Keel > -1e300),
        Case("a comparison of floating numbers in a list of doubles", x => new[] { 0.1, 2.5, 3 }.Contains(x.Draft)),
        Case("a cast of a double among floating numbers", x => (float)x.Weight == -0.4f || (float)x.Weight == 2.9f),
        Case("a cast of a decimal among floating numbers", x => (float)x.Total == 9.9f || (float)x.Total == -0.5f),
        Case("a cast to a float among floating numbers in a list", x => new[] { 2.9f, 16f, 0.1f }.Contains((float)x.Weight)),
        Case("a cast of a nullable double among floating numbers", x => (float?)x.Volume != 2.9f && (float?)x.Volume != null),
        Case("a cast of a double computed with among floating numbers", x => (float)x.Weight * 3f == -0.4f * 3f || (float)x.Weight + 1f == 3.9f),
        Case("a decimal among doubles and decimals, inside a choice", x => ((double)x.Total == 2.345 || x.Total == 9.9m ? 1 : 0) == 1),
        Case("a cast of a decimal among doubles, inside a choice", x => ((double)x.Total == 9.9 ? 1 : 0) == 1),
        Case("a default among floating numbers", x => (x.Keel ?? x.Draft) == 0.1f),
        Case("a cast of a decimal among doubles", x => (double)x.Total == 9.9 || (double)x.Total == 2.345),
        Case("a cast to a float among floating numbers of two members", x => (float)x.Weight >= x.Draft && x.Draft > 0.1f),
        Case("a comparison of floating numbers, two members", x => x.Draft == x.Keel),
        Case("a sum of floating numbers", x => x.Draft + 0.2f == 0.3f),
        Case("a sum of floating numbers, two members", x => x.Draft + x.Keel == 0.3f),
        Case("a sum of floating numbers that reaches past their digits", x => x.Draft + 1 == 16_777_216f),
        Case("a difference of floating numbers", x => x.Draft - 0.1f == 0.7f - 0.1f),
        Case("a product of floating numbers", x => x.Draft * 3 == 0.3f),
        Case("a product of floating numbers above", x => x.Draft * 1.1f > 0.11f),
        Case("a product of floating numbers and a whole number", x => x.Draft * x.Quantity == 0.3f),
        Case("a quotient of floating numbers", x => x.Draft / 3 == 0.1f / 3),
        Case("a quotient of floating numbers that leaves digits", x => 1 / (x.Draft + 3) < 0.3f),
        Case("a negation of floating numbers", x => -x.Draft == 0.1f),
        Case("a remainder of floating numbers", x => x.Draft % 2 == 0.5f),
        Case("a default of floating numbers", x => (x.Keel ?? x.Draft) == 0.1f),
        Case("a default of floating numbers computed with", x => (x.Keel ?? 0.1f) * 3 == 0.3f),
        Case("a condition of floating numbers", x => (x.Quantity > 2 ? x.Draft : 0.7f) == 0.7f),
        Case("a widening of floating numbers", x => (double)x.Draft + 0.2 > 0.3),
        Case("a widening of floating numbers, summed first", x => (double)(x.Draft + 0.2f) == 0.3f),
        Case("a product of floating numbers and a double", x => x.Draft * x.Weight > 0.25),
        Case("a cast of floating numbers", x => (int)(x.Draft * 10) == 7),
        Case("a cast of floating numbers alone", x => (int)x.Draft == 2),
        Case("Math.Abs of floating numbers", x => Math.Abs(x.Draft) == 0.1f),
        Case("Math.Round of floating numbers", x => Math.Round(x.Draft) == 2),
        Case("Math.Max of floating numbers", x => Math.Max(x.Draft, 0.2f) == 0.2f),
        Case("a default above", x => (x.Discount ?? 0) > 2),
        Case("a default below", x => (x.Discount ?? 0) < 3),
        Case("a member as the default", x => (x.ShippedAt ?? x.PlacedAt) >= Since),
        Case("a default of a flag", x => x.Fragile ?? false),
        Case("a default of a flag, true", x => (x.Fragile ?? true) == true),
        Case("GetValueOrDefault", x => x.Discount.GetValueOrDefault() < 3),
        Case("GetValueOrDefault of a value", x => x.Packs.GetValueOrDefault(9) > 2),
        Case("a condition", x => (x.Quantity > 2 ? x.Total : 0) > 5),
        Case("a condition over a null", x => (x.Discount > 2 ? 1 : 2) == 2),
        Case("a condition that answers a flag", x => x.Quantity > 2 ? x.Total > 5 : x.Weight > 5),
        Case("a condition written with ==  null", x => (x.Discount == null ? -1 : x.Discount) < 0),
        Case("a cast of a decimal", x => (int)x.Total == 10),
        Case("a cast of a negative decimal", x => (int)x.Total == -2),
        Case("a cast of a double", x => (int)x.Weight == 2),
        Case("a cast of a member that may be null", x => (int?)x.Volume == 2),
        Case("a cast above", x => (int)x.Total > 9),
        Case("a cast computed with", x => (int)x.Total * 2 == 20),
        Case("a cast to long", x => (long)x.Total == 10),
        Case("HasValue", x => x.ShippedAt.HasValue),
        Case("HasValue compared", x => x.ShippedAt.HasValue == false),
        Case("HasValue of two members", x => x.ShippedAt.HasValue == x.ReturnedAt.HasValue),
        Case("Value", x => x.ShippedAt!.Value > Since, x => x.ShippedAt > Since),
        Case("Value computed with", x => x.Packs!.Value + 1 == 2, x => x.Packs + 1 == 2),
        Case("an enum computed", x => (int)x.State + 1 == 2),
        Case("two comparisons compared", x => (x.Quantity > 2) == (x.Total > 5)),
        Case("a computed value in a list", x => new[] { 1, 3 }.Contains(x.Quantity % 4)),
        Case("a computed value in a list that holds a null", x => Sums.Contains(x.Quantity + x.Packs)),
        Case("a computed value in no list", x => !new[] { 1, 3 }.Contains(x.Quantity + x.Packs!.Value), x => x.Packs is not { } packs || !new[] { 1, 3 }.Contains(x.Quantity + packs)),
        Case("a clause that computes beside one that does not", x => x.State == ShipmentState.Paid && x.Total * 2 > 5 || x.Quantity == 1),
    ];

    /// <summary>What <c>Math</c> computes.</summary>
    public static IEnumerable<ComputedCase> Mathematics() =>
    [
        Case("Math.Abs", x => Math.Abs(x.Total) > 5),
        Case("Math.Abs of a whole number", x => Math.Abs(x.Quantity) == 3),
        Case("Math.Round to 2", x => Math.Round(x.Total) == 2),
        Case("Math.Round to 0", x => Math.Round(x.Total) == 0),
        Case("Math.Round to -2", x => Math.Round(x.Total) == -2),
        Case("Math.Round of a double", x => Math.Round(x.Weight) == 2),
        Case("Math.Round of a double to -2", x => Math.Round(x.Weight) == -2),
        Case("Math.Round to digits", x => Math.Round(x.Total, 2) == 2.34m),
        Case("Math.Round away from zero", x => Math.Round(x.Total, MidpointRounding.AwayFromZero) == 3),
        Case("Math.Round of a negative away from zero", x => Math.Round(x.Total, MidpointRounding.AwayFromZero) == -3),
        Case("Math.Round of a double away from zero", x => Math.Round(x.Weight, MidpointRounding.AwayFromZero) == 3),
        Case("Math.Floor", x => Math.Floor(x.Total) == -3),
        Case("Math.Ceiling", x => Math.Ceiling(x.Total) == -2),
        Case("Math.Truncate", x => Math.Truncate(x.Total) == -2),
        Case("Math.Truncate of a double", x => Math.Truncate(x.Weight) == 2),
        Case("Math.Max", x => Math.Max(x.Quantity, 3) == 3),
        Case("Math.Min of two members", x => Math.Min(x.Total, x.Quantity) < -2),
        Case("Math.Max through Value", x => Math.Max(x.Packs!.Value, 1) == 1, x => x.Packs is { } packs && Math.Max(packs, 1) == 1),
        Case("Math.Sign", x => Math.Sign(x.Total) == -1),
        Case("Math.Sqrt", x => Math.Sqrt(Math.Abs(x.Weight)) == 4),
        Case("Math.Pow", x => Math.Pow(x.Quantity, 2) == 9),
    ];

    /// <summary>What is computed from a text.</summary>
    public static IEnumerable<ComputedCase> Texts() =>
    [
        Case("Length", x => x.Name!.Length > 2, x => x.Name?.Length > 2),
        Case("Length unequal", x => x.Name!.Length != 2, x => x.Name?.Length != 2),
        Case("Length with a trailing space", x => x.Name!.Length == 4, x => x.Name?.Length == 4),
        Case("Length of two members", x => x.Name!.Length > x.Code.Length, x => x.Name?.Length > x.Code.Length),
        Case("a text added", x => x.Name + "x" == "o1x"),
        Case("a text added to a null", x => x.Name + "x" == "x"),
        Case("a text added in front", x => "[" + x.Name + "]" == "[porto]"),
        Case("two members added", x => x.Name + x.Code == "o1o1"),
        Case("a number added to a text", x => x.Name + x.Quantity == "o11"),
        Case("Substring", x => x.Code.Substring(0, 1) == "x"),
        Case("Substring to the end", x => x.Code.Substring(1) == "1"),
        Case("Substring of a member that may be null", x => x.Name!.Substring(0) == "porto", x => x.Name == "porto"),
        Case("Replace", x => x.Name!.Replace("o", "") == "1", x => x.Name?.Replace("o", "") == "1"),
        Case("Replace by the length", x => x.Name!.Replace("o", "").Length == 3, x => x.Name?.Replace("o", "").Length == 3),
        Case("Trim", x => x.Name!.Trim() == "ab", x => x.Name?.Trim() == "ab"),
        Case("Trim, by the length", x => x.Name!.Trim().Length == 1, x => x.Name?.Trim().Length == 1),
        Case("Trim to nothing", x => x.Name!.Trim() == "", x => x.Name?.Trim() == ""),
        Case("TrimStart", x => x.Name!.TrimStart().Length == 3, x => x.Name?.TrimStart().Length == 3),
        Case("TrimEnd", x => x.Name!.TrimEnd().Length == 3, x => x.Name?.TrimEnd().Length == 3),
        Case("Trim of a letter, by its case", x => x.Name!.Trim('o') == "1", x => x.Name?.Trim('o') == "1"),
        Case("Trim of a letter, by the length", x => x.Name!.Trim('o').Length > 3, x => x.Name?.Trim('o').Length > 3),
        Case("TrimStart of what a pattern reads otherwise", x => ("^-]" + x.Code).TrimStart(']', '-', '^', '.') == "o1"),
        Case("TrimEnd of a range's sign", x => x.Code.TrimEnd('4', '-', '2') == "x"),
        Case("Trim of every mark", x => (".,;:0" + x.Code + "0:;,.").Trim('.', ',', ';', ':', '0') == "o1"),
        Case("Trim of a dollar sign", x => ("$" + x.Code + "'$").Trim('$', '\'') == "o1"),
        Case("TrimEnd of one bracket", x => (x.Code + "]]").TrimEnd(']') == "o1"),
        Case("Trim of no letters, which is of white space", x => x.Name!.Trim(Array.Empty<char>()) == "ab", x => x.Name?.Trim() == "ab"),
        Case("ToUpper of a computed text", x => x.Name!.Trim().ToUpper() == "PORTO", x => x.Name == "porto"),
        Case("StartsWith over a computed text", x => x.Name!.Trim().StartsWith("ab"), x => x.Name?.Trim().StartsWith("ab", StringComparison.Ordinal) == true),
        Case("Contains over a computed text", x => (x.Name + x.Code).Contains("x-"), x => (x.Name + x.Code).Contains("x-")),
        Case("string.IsNullOrEmpty", x => string.IsNullOrEmpty(x.Name)),
        Case("string.IsNullOrEmpty of a computed text", x => string.IsNullOrEmpty(x.Name!.Trim()), x => string.IsNullOrEmpty(x.Name?.Trim())),
        Case("string.IsNullOrWhiteSpace", x => string.IsNullOrWhiteSpace(x.Name)),
        Case("a computed text in a list", x => Trimmed.Contains(x.Name!.Trim()), x => Trimmed.Contains(x.Name?.Trim())),
        Case("string.Equals ignoring case", x => string.Equals(x.Name, "O1", StringComparison.OrdinalIgnoreCase)),
        Case("string.Equals of two members ignoring case", x => string.Equals(x.Name, x.Code, StringComparison.OrdinalIgnoreCase)),
        Case("Contains ignoring case", x => x.Name!.Contains("O", StringComparison.OrdinalIgnoreCase), x => x.Name?.Contains("O", StringComparison.OrdinalIgnoreCase) == true),
        Case("Contains of a computed text ignoring case", x => (x.Name + "!").Contains("O1!", StringComparison.OrdinalIgnoreCase)),
        Case("ToLower().Contains ignoring case", x => x.Name!.ToLower().Contains("PORTO", StringComparison.OrdinalIgnoreCase), x => x.Name == "porto"),
        Case("ToUpper of a computed text, StartsWith ignoring case", x => (x.Name + "!").ToUpper().StartsWith("o1", StringComparison.OrdinalIgnoreCase),
            x => x.Name is "o1" or "O1"),
        Case("StartsWith a text that ends in a space", x => (x.Name + "").StartsWith(x.Code + " ") || x.Quantity == 3),
        Case("EndsWith a text that ends in a space", x => (x.Name + "").EndsWith(x.Code + " ")),
        Case("StartsWith spaces alone", x => (x.Name + "").StartsWith(x.Code.Replace(x.Code, "  "))),
        Case("Contains a member ignoring case", x => (x.Name + "!").Contains(x.Code, StringComparison.OrdinalIgnoreCase)),
        Case("StartsWith a member ignoring case", x => x.Code.StartsWith(x.Name!, StringComparison.OrdinalIgnoreCase),
            x => x.Name is not null && x.Code.StartsWith(x.Name, StringComparison.OrdinalIgnoreCase)),
        Case("ToLower().Contains", x => x.Name!.ToLower().Contains("o1"), x => x.Name?.ToLower().Contains("o1") == true),
        Case("StartsWith a member", x => (x.Code + x.Name).StartsWith(x.Code + "o")),
        Case("EndsWith a member", x => x.Code.EndsWith(x.Name!), x => x.Name is not null && x.Code.EndsWith(x.Name, StringComparison.Ordinal)),
        Case("Contains a member", x => x.Name!.Contains(x.Code), x => x.Name?.Contains(x.Code) == true),
        Case("Contains a member that holds a wildcard", x => "bob%, o1".Contains(x.Name!), x => x.Name is not null && "bob%, o1".Contains(x.Name)),
        Case("the column's collation: Trim", x => x.Note!.Trim() == "south", x => x.Note?.Trim() == "south"),
        Case("the column's collation: Trim to nothing", x => x.Note!.Trim() == "", x => x.Note?.Trim() == ""),
        Case("the column's collation: TrimEnd", x => x.Note!.TrimEnd().Length == 6, x => x.Note?.TrimEnd().Length == 6),
        Case("the column's collation: IsNullOrWhiteSpace", x => string.IsNullOrWhiteSpace(x.Note)),
        Case("the column's collation: IsNullOrEmpty", x => string.IsNullOrEmpty(x.Note)),
        Case("the column's collation: a text added", x => x.Note + x.Quantity == "west-13", x => x.Note + x.Quantity == "west-13"),
        Case("the column's collation: two members added", x => (x.Note + x.Code).EndsWith("5o1")),
        Case("the column's collation: Replace", x => x.Note!.Replace("caf\u00e9", "bar") == "bar 5", x => x.Note?.Replace("caf\u00e9", "bar") == "bar 5"),
        Case("the column's collation: Substring", x => x.Note!.Substring(0) == "north", x => x.Note == "north"),
        Case("the column's collation: ToUpper", x => x.Note!.ToUpper().Contains("OUT"), x => x.Note?.ToUpper().Contains("OUT") == true),
        Case("the column's collation: ToUpper of an accent", x => x.Note!.ToUpper() + "!" == "CAF\u00c9 5!", x => x.Note?.ToUpper() + "!" == "CAF\u00c9 5!"),
        Case("the column's collation: ToLower of an accent", x => (x.Note + "\u00c9").ToLower().EndsWith("5\u00e9")),
        Case("the column's collation: two members equal but for the case of an accent",
            x => string.Equals(x.Note + "\u00c9", x.Note + "\u00e9", StringComparison.OrdinalIgnoreCase) && x.Quantity > 2),
        Case("the column's collation: StartsWith a text that ends in a space", x => x.Note!.StartsWith(x.Note + " ") || x.Quantity == 3, x => x.Quantity == 3),
        Case("the column's collation: EndsWith a text that ends in a space", x => (x.Note + "").EndsWith(x.Code + " ") || x.Quantity == 3),
        Case("the column's collation: equal to a member of another", x => x.Note == x.Code),
        Case("the column's collation: unlike a member of another", x => x.Code != x.Note),
        Case("the column's collation: a default of another", x => (x.Note ?? x.Code) == x.Code),
        Case("the column's collation: Contains a member", x => (x.Note + x.Name).Contains(x.Code), x => (x.Note + x.Name).Contains(x.Code)),
    ];

    /// <summary>What is computed from a date.</summary>
    public static IEnumerable<ComputedCase> Dated() =>
    [
        Case("Year", x => x.PlacedAt.Year == 2026),
        Case("Year unequal", x => x.PlacedAt.Year != 2026),
        Case("Year above", x => x.PlacedAt.Year > 2025),
        Case("Year of a member that may be null", x => x.ShippedAt!.Value.Year == 2026, x => x.ShippedAt?.Year == 2026),
        Case("Year of a member that may be null, from one", x => x.ShippedAt!.Value.Year >= 2026, x => x.ShippedAt?.Year >= 2026),
        Case("Date of a member that may be null, before one", x => x.ShippedAt!.Value.Date < Since.Date, x => x.ShippedAt?.Date < Since.Date),
        Case("Year of a member that may be null, unequal", x => x.ShippedAt!.Value.Year != 2026, x => x.ShippedAt?.Year != 2026),
        Case("Year of two members", x => x.ShippedAt!.Value.Year == x.PlacedAt.Year, x => x.ShippedAt?.Year == x.PlacedAt.Year),
        Case("Month", x => x.PlacedAt.Month == 3),
        Case("Day of the month", x => x.PlacedAt.Day == 31),
        Case("Hour", x => x.PlacedAt.Hour == 1),
        Case("Minute", x => x.PlacedAt.Minute == 30),
        Case("Second", x => x.PlacedAt.Second == 59),
        Case("DayOfYear", x => x.PlacedAt.DayOfYear == 60),
        Case("DayOfWeek", x => x.PlacedAt.DayOfWeek == DayOfWeek.Sunday),
        Case("DayOfWeek of a year's end", x => x.PlacedAt.DayOfWeek == DayOfWeek.Thursday),
        Case("a year divided", x => x.PlacedAt.Year / 2 == 1013),
        Case("Date", x => x.PlacedAt.Date == Day),
        Case("Date unequal", x => x.PlacedAt.Date != Day),
        Case("Date from", x => x.PlacedAt.Date >= Day),
        Case("Date until", x => x.PlacedAt.Date <= Day),
        Case("Date of two members", x => x.ShippedAt!.Value.Date == x.PlacedAt.Date, x => x.ShippedAt?.Date == x.PlacedAt.Date),
        Case("AddDays against a value", x => x.PlacedAt.AddDays(10) > Since),
        Case("AddDays of half a day", x => x.PlacedAt.AddDays(0.5) == Since.AddDays(0.5)),
        Case("AddDays of a member", x => x.PlacedAt.AddDays(x.Quantity) > Day),
        Case("AddDays between members", x => x.ShippedAt > x.PlacedAt.AddDays(1)),
        Case("AddHours between members", x => x.ShippedAt > x.PlacedAt.AddHours(12.5)),
        Case("AddMinutes and AddSeconds", x => x.PlacedAt.AddMinutes(-90).AddSeconds(1) >= x.ReturnedAt),
        Case("AddMonths past a month's end", x => x.PlacedAt.AddMonths(1) == new DateTime(2026, 2, 28, 12, 0, 0, DateTimeKind.Utc)),
        Case("AddYears from a leap day", x => x.PlacedAt.AddYears(1).Day == 28),
        Case("Year in a list", x => Years.Contains(x.PlacedAt.Year)),
        Case("Year in a list, of a member that may be null", x => !Years.Contains(x.ShippedAt!.Value.Year), x => x.ShippedAt is not { } shipped || !Years.Contains(shipped.Year)),
        Case("Date in a list of local days", x => LocalDays.Contains(x.PlacedAt.AddMonths(4).Date)),
        Case("Month in a list", x => new[] { 2, 12 }.Contains(x.PlacedAt.Month)),
        Case("Db.Year", x => Db.Year(x.PlacedAt) == 2026),
        Case("Db.Month and Db.Day", x => Db.Month(x.PlacedAt) == 1 && Db.Day(x.PlacedAt) == 1),
    ];

    /// <summary>
    ///     A date of the application's of each kind, beside a computed date and in the same question asked of the member itself. What
    ///     a store takes one of the machine's own zone for is its own, and is the same in both. No span known beforehand is in the
    ///     second of a pair, so the store computes there what is a range of the member in the first.
    /// </summary>
    /// <param name="kind">The kind of the application's dates.</param>
    public static IEnumerable<(string Text, Expression<Func<Shipment, bool>> Computed, Expression<Func<Shipment, bool>> Plain)> BesideAValue(DateTimeKind kind)
    {
        // A row's date by its clock and as the moment it is, so that a row is on one of the two whichever the store compares; and
        // both 120 days later, on the other side of a change to summer time where the zone has one.
        var (value, moment) = Both(Utc(2026, 3, 8, 1, 30));
        var (laterValue, later) = Both(Utc(2026, 7, 6, 1, 30));
        DateTime[] values = [value, moment];
        // A day is read off a calendar, and is the same day whatever the zone.
        var day = new DateTime(2026, 3, 8, 0, 0, 0, kind);
        DateTime[] days = [day, day.AddDays(1)], either = [day, value, moment];
        return
        [
            ("from a date computed", x => x.PlacedAt.AddDays(x.Quantity - x.Quantity) >= value, x => x.PlacedAt >= value),
            ("before a date computed", x => value > x.PlacedAt.AddDays(x.Quantity - x.Quantity), x => x.PlacedAt < value),
            ("unlike a date computed", x => x.PlacedAt.AddDays(x.Quantity - x.Quantity) != value && x.PlacedAt.AddDays(x.Quantity - x.Quantity) != moment,
                x => x.PlacedAt != value && x.PlacedAt != moment),
            ("from a default", x => (x.ShippedAt ?? x.PlacedAt) >= value, x => (x.ShippedAt != null && x.ShippedAt >= value) || (x.ShippedAt == null && x.PlacedAt >= value)),
            ("as the default", x => (x.ShippedAt ?? value) > x.PlacedAt, x => (x.ShippedAt != null && x.ShippedAt > x.PlacedAt) || (x.ShippedAt == null && x.PlacedAt < value)),
            ("as a choice", x => (x.Quantity > 1 ? value : x.PlacedAt) > x.ShippedAt, x => (x.Quantity > 1 && x.ShippedAt < value) || (x.Quantity <= 1 && x.PlacedAt > x.ShippedAt)),
            ("in a list", x => values.Contains(x.PlacedAt.AddDays(x.Quantity - x.Quantity)), x => values.Contains(x.PlacedAt)),
            ("a day moved by nothing", x => x.PlacedAt.Date.AddDays(x.Quantity - x.Quantity) == day, x => x.PlacedAt.Date == day),
            ("a day after", x => x.PlacedAt.Date.AddDays(1) > day, x => x.PlacedAt.Date >= day),
            ("a day by default", x => ((DateTime?)x.ShippedAt!.Value.Date ?? day) == day, x => x.ShippedAt == null || x.ShippedAt.Value.Date == day),
            ("a date or a day", x => (x.Quantity > 1 ? x.PlacedAt : x.PlacedAt.Date.AddDays(1)) <= value,
                x => (x.Quantity > 1 && x.PlacedAt <= value) || (x.Quantity <= 1 && x.PlacedAt.Date < value.Date)),
            ("a day, or a date by default", x => value > ((DateTime?)x.ShippedAt!.Value.Date ?? x.PlacedAt).AddDays(x.Quantity - x.Quantity),
                x => (x.ShippedAt != null && x.ShippedAt.Value.Date <= value.Date) || (x.ShippedAt == null && x.PlacedAt < value)),
            ("a day or a value, beside a date", x => (x.Quantity > 1 ? value : x.PlacedAt.Date) < x.PlacedAt,
                x => (x.Quantity > 1 && x.PlacedAt > value) || (x.Quantity <= 1 && x.PlacedAt.Date < x.PlacedAt)),
            ("a date or a day, in a list", x => either.Contains(x.Quantity > 1 ? x.PlacedAt : x.PlacedAt.Date),
                x => (x.Quantity > 1 && either.Contains(x.PlacedAt)) || (x.Quantity <= 1 && x.PlacedAt.Date == day)),
            ("a default moved", x => (x.ShippedAt ?? value).AddDays(x.Quantity - x.Quantity) >= value, x => x.ShippedAt == null || x.ShippedAt >= value),
            ("a default in a list", x => values.Contains(x.ShippedAt ?? value), x => x.ShippedAt == null || values.Contains(x.ShippedAt.Value)),
            ("the hour of a default", x => (x.ShippedAt ?? value).Hour == 1, x => x.ShippedAt == null || x.ShippedAt.Value.Hour == 1),
            ("in a list of days", x => days.Contains(x.PlacedAt.Date.AddDays(x.Quantity - x.Quantity)), x => days.Contains(x.PlacedAt.Date)),
            ("from a known span", x => x.PlacedAt.AddDays(120) >= later, x => x.PlacedAt.AddDays(x.Quantity - x.Quantity + 120) >= later),
            ("after known spans", x => x.PlacedAt.AddDays(100).AddDays(20) > later, x => x.PlacedAt.AddDays(x.Quantity - x.Quantity + 120) > later),
            ("a known span away", x => x.PlacedAt.AddDays(120) == later || x.PlacedAt.AddDays(120) == laterValue,
                x => x.PlacedAt.AddDays(x.Quantity - x.Quantity + 120) == later || x.PlacedAt.AddDays(x.Quantity - x.Quantity + 120) == laterValue),
        ];

        (DateTime Clock, DateTime Moment) Both(DateTime date) =>
            (DateTime.SpecifyKind(date, kind), kind == DateTimeKind.Utc ? date : DateTime.SpecifyKind(date.ToLocalTime(), kind));
    }

    /// <summary>A member of a related row beside the row's own.</summary>
    public static IEnumerable<ComputedCase> AcrossAReference() =>
    [
        Case("a reference's member and the row's own", x => x.Carrier!.Name == x.Name, x => x.Carrier is { } carrier && carrier.Name == x.Name),
        Case("a reference's member computed", x => x.Carrier!.Name!.Length == 5, x => x.Carrier?.Name?.Length == 5),
        Case("a reference's member unlike the row's own", x => x.Carrier!.Name != x.Name, x => x.Carrier is { } carrier && carrier.Name != x.Name),
        Case("guarded: a reference tested where there is one", x => x.CarrierId == null ? x.Quantity > 3 : x.Carrier!.Name == "o1"),
        Case("guarded: a reference tested against null", x => x.Carrier == null ? x.Quantity > 3 : x.Carrier.Name == "porto"),
        Case("guarded: a value read where there is one", x => (x.Carrier == null ? x.Quantity : x.Carrier.Name!.Length) > 2,
            x => (x.Carrier is null ? x.Quantity : x.Carrier.Name?.Length) > 2),
        Case("guarded: whether there is a reference, as a value", x => (x.Carrier != null ? 1 : x.Quantity) == 1),
        Case("guarded: whether there are related rows, as a value", x => (x.Legs!.Any(leg => leg.Distance > 2) ? x.Quantity : 5) > 4),
        Case("guarded: a value of its own on one side", x => (x.Carrier == null ? "none" : x.Carrier.Name) == "none"),
        Case("guarded: a value of its own on one side, unequal", x => (x.CarrierId == null ? "none" : x.Carrier!.Name) != "o1"),
        Case("guarded: one choice inside another", x => (x.CarrierId == null ? 0 : x.Quantity > 2 ? x.Carrier!.Name!.Length : x.Quantity) == 2,
            x => (x.CarrierId is null ? 0 : x.Quantity > 2 ? x.Carrier!.Name?.Length : x.Quantity) == 2),
        Case("guarded: a default read off a reference", x => (x.Name ?? x.Carrier!.Name) == "porto", x => (x.Name ?? x.Carrier?.Name) == "porto"),
        Case("guarded: a flag's default read off a reference", x => x.Fragile ?? x.Carrier!.Name == "o1", x => x.Fragile ?? x.Carrier?.Name == "o1"),
        Case("guarded: a test compared with another", x => (x.CarrierId != null && x.Carrier!.Name == "o1") == (x.Quantity > 2)),
        Case("any related row above the row's own", x => x.Legs!.Any(leg => leg.Distance > x.Quantity)),
        Case("every related row above the row's own that may be null", x => x.Legs!.All(leg => leg.Distance >= x.Packs)),
        Case("a related row computed with the row's own", x => x.Legs!.Any(leg => leg.Distance + x.Quantity == 4 && leg.CarrierId == x.CarrierId)),
        Case("a related row's reference beside the outermost row", x => x.Legs!.Any(leg => leg.Carrier!.Name == x.Name),
            x => x.Legs!.Any(leg => leg.Carrier is { } carrier && carrier.Name == x.Name)),
        Case("a related row's reference beside all the rows around it", x => x.Legs!.Any(leg => leg.Carrier!.Name!.Length + leg.Distance > x.Quantity),
            x => x.Legs!.Any(leg => leg.Carrier?.Name?.Length + leg.Distance > x.Quantity)),
    ];

    /// <summary>Predicates of up to four levels of <c>&amp;&amp;</c>, <c>||</c> and <c>!</c> over the shapes, the same on every run.</summary>
    public static IEnumerable<ComputedCase> Drawn(IReadOnlyList<ComputedCase> atoms, int count)
    {
        var random = new Random(20261225);
        return Enumerable.Range(0, count).Select(_ => Draw(atoms, random, depth: 4)).ToList();
    }

    private static ComputedCase Draw(IReadOnlyList<ComputedCase> atoms, Random random, int depth)
    {
        var kind = depth == 0 ? 0 : random.Next(5);
        if (kind == 0)
        {
            return atoms[random.Next(atoms.Count)];
        }

        var left = Draw(atoms, random, depth - 1);
        if (kind <= 2)
        {
            return left.Negated();
        }

        var right = Draw(atoms, random, depth - 1);
        var body = new Reparameterized(right.Filter.Parameters[0], left.Filter.Parameters[0]).Visit(right.Filter.Body);
        return kind == 3
            ? new ComputedCase($"({left.Text} && {right.Text})",
                Expression.Lambda<Func<Shipment, bool>>(Expression.AndAlso(left.Filter.Body, body), left.Filter.Parameters),
                x => left.InMemory(x) && right.InMemory(x))
            : new ComputedCase($"({left.Text} || {right.Text})",
                Expression.Lambda<Func<Shipment, bool>>(Expression.OrElse(left.Filter.Body, body), left.Filter.Parameters),
                x => left.InMemory(x) || right.InMemory(x));
    }

    private sealed class Reparameterized(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
