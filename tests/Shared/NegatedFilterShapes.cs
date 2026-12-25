using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;

namespace eQuantic.Core.Data.NegatedFilters.Contract;

/// <summary>A parcel whose members are null as often as they hold a value, beside others that never are.</summary>
public sealed class Parcel : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>The partition, where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Category { get; set; } = "";

    [Modeling.Facet(Length = 40)]
    public string? Name { get; set; }

    public int? Weight { get; set; }

    public ParcelGrade? Grade { get; set; }

    public bool? Fragile { get; set; }

    /// <summary>A number with a fraction, which a cast to an integer drops.</summary>
    public double? Volume { get; set; }

    /// <summary>A second text, for a comparison between two members that may be null, compared character by character as C# does.</summary>
    [Modeling.Facet(Length = 40, Comparison = Modeling.TextComparison.Ordinal)]
    public string? Alias { get; set; }

    /// <summary>Never null.</summary>
    public int Kind { get; set; }

    /// <summary>Never null.</summary>
    [Modeling.Facet(Length = 40)]
    public string Code { get; set; } = "";

    /// <summary>What a set-based write marks.</summary>
    public bool Marked { get; set; }

    public List<ParcelItem>? Items { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>Kept as its labels, whose text orders otherwise than the values do (High, Low, Mid).</summary>
[Modeling.EnumType]
public enum ParcelGrade
{
    Low = 1,
    Mid = 2,
    High = 3,
}

/// <summary>What a parcel holds, for a filter across a relation.</summary>
public sealed class ParcelItem : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>The partition, where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Category { get; set; } = "";

    [Modeling.Facet(Length = 40)]
    public string ParcelId { get; set; } = "";

    [Modeling.Facet(Length = 40)]
    public string? Label { get; set; }

    public int Count { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A filter, and what it answers in memory: the same expression, but where C# would throw on a null member.</summary>
/// <param name="Text">The filter as it is written, for the test's name.</param>
/// <param name="Filter">The filter the store runs.</param>
/// <param name="InMemory">What a row answers.</param>
public sealed record NegatedCase(string Text, Expression<Func<Parcel, bool>> Filter, Func<Parcel, bool> InMemory)
{
    public override string ToString() => Text;
}

/// <summary>
///     The filters that negate, and the rows they are asked of, the same for every store. Each is checked against LINQ to
///     Objects over the same rows. A text test over a null throws in C#, and fails in this library
///     (<c>PredicateNormalizer.CompileResidual</c>), so its negation holds.
/// </summary>
public static class NegatedFilterShapes
{
    private static readonly string[] Listed = ["alpha", "beta"];
    private static readonly string?[] ListedOrNull = ["alpha", null];
    private static readonly List<int?> ListedWeights = [3, 5];
    private static readonly ParcelGrade[] Grades = [ParcelGrade.Low, ParcelGrade.High];
    private static readonly ParcelGrade?[] GradesOrNone = [ParcelGrade.Low, null];
    private static readonly List<int> Weights = [3, 5];

    /// <summary>Every combination of the members the filters read, each parcel with up to three items.</summary>
    /// <param name="category">The partition the rows are in, where the store has one.</param>
    public static List<Parcel> Rows(string category = "")
    {
        var rows = (from name in new[] { null, "alpha", "beta", "bravo" }
                    from weight in new int?[] { null, 3, 7 }
                    from grade in new ParcelGrade?[] { null, ParcelGrade.Low, ParcelGrade.High }
                    from kind in new[] { 1, 2 }
                    select new Parcel { Name = name, Weight = weight, Grade = grade, Kind = kind }).ToList();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            row.Id = $"{category}p{index:D3}";
            row.Category = category;
            row.Code = index % 3 == 0 ? "x-1" : "y-2";
            row.Fragile = (index % 5) switch { 0 or 1 => null, 2 or 3 => true, _ => false };
            row.Volume = (index % 5) switch { 0 => null, 1 => 2d, 2 => 2.9d, 3 => 3.1d, _ => 4d };
            row.Alias = (index % 4) switch { 0 => null, 1 => row.Name, 2 => "beta", _ => "BRAVO" };
            row.Items = Enumerable.Range(0, index % 4).Select(item => new ParcelItem
            {
                Id = $"{category}i{index:D3}-{item}",
                Category = category,
                ParcelId = row.Id,
                Count = 1 + (index % 2),
                Label = ((index + item) % 3) switch { 0 => null, 1 => "a", _ => "b" },
            }).ToList();
        }

        return rows;
    }

    /// <summary>A filter over the rows of one partition, for a read that takes a single predicate.</summary>
    public static Expression<Func<Parcel, bool>> Within(string category, Expression<Func<Parcel, bool>> filter)
    {
        Expression<Func<Parcel, bool>> partition = x => x.Category == category;
        return Expression.Lambda<Func<Parcel, bool>>(
            Expression.AndAlso(partition.Body, new Reparameterized(filter.Parameters[0], partition.Parameters[0]).Visit(filter.Body)), partition.Parameters);
    }

    /// <summary>What a filter's rows differ by from LINQ to Objects', or null.</summary>
    public static string? Difference(string filter, IEnumerable<string> actual, IEnumerable<Parcel> expected)
    {
        var found = actual.ToHashSet();
        var wanted = expected.ToDictionary(row => row.Id);
        var missing = wanted.Values.Where(row => !found.Contains(row.Id))
            .Select(row => $"{row.Name ?? "null"}/{row.Weight?.ToString() ?? "null"}/{row.Grade?.ToString() ?? "null"}/{row.Kind}/{row.Code}").ToList();
        var extra = found.Count(id => !wanted.ContainsKey(id));
        return missing.Count == 0 && extra == 0
            ? null
            : $"{filter}: {found.Count} rows for {wanted.Count}, {extra} too many, {missing.Count} left out ({string.Join(", ", missing.Take(3))})";
    }

    private static NegatedCase Case(string text, Expression<Func<Parcel, bool>> filter, Func<Parcel, bool>? inMemory = null) =>
        new(text, filter, inMemory ?? filter.Compile());

    /// <summary>The shapes every store takes.</summary>
    public static IEnumerable<NegatedCase> Everywhere() =>
    [
        Case("!(a && b)", x => !(x.Kind == 1 && x.Name == "beta")),
        Case("!(a || b)", x => !(x.Kind == 1 || x.Name == "beta")),
        Case("!(a || b) over two members that may be null", x => !(x.Weight == 3 || x.Name == "beta")),
        Case("!(a || b) over one member", x => !(x.Name == "alpha" || x.Name == "beta")),
        Case("!(a && !b)", x => !(x.Kind == 1 && !(x.Name == "beta"))),
        Case("!(!(a && b) && c)", x => !(!(x.Kind == 1 && x.Name == "beta") && x.Weight == 3)),
        Case("!(a != v && b)", x => !(x.Name != "beta" && x.Kind == 1)),
        Case("!(a == null && b)", x => !(x.Name == null && x.Kind == 1)),
        Case("!(a != null && b)", x => !(x.Name != null && x.Kind == 1)),
        Case("!(!(a != null && b))", x => !!(x.Weight != null && x.Kind == 1)),
        Case("!list.Contains(member)", x => !Listed.Contains(x.Name)),
        Case("!list.Contains(member) of a number", x => !ListedWeights.Contains(x.Weight)),
        Case("!list.Contains(member) with a null in the list", x => !ListedOrNull.Contains(x.Name)),
        Case("!(list.Contains(member) && b)", x => !(Listed.Contains(x.Name) && x.Kind == 1)),
        Case("!member.StartsWith(v)", x => !x.Name!.StartsWith("b"), x => !(x.Name is { } name && name.StartsWith('b'))),
        Case("!member.EndsWith(v)", x => !x.Name!.EndsWith("a"), x => !(x.Name is { } name && name.EndsWith('a'))),
        Case("!member.Contains(v)", x => !x.Name!.Contains("ra"), x => !(x.Name is { } name && name.Contains("ra"))),
        Case("!(member.StartsWith(v) && b)", x => !(x.Name!.StartsWith("b") && x.Kind == 1),
            x => !(x.Name is { } name && name.StartsWith('b') && x.Kind == 1)),
        Case("!member.StartsWith(v, ignoring case)", x => !x.Name!.StartsWith("B", StringComparison.OrdinalIgnoreCase),
            x => !(x.Name is { } name && name.StartsWith('b'))),
        Case("!member.ToLower().Contains(v)", x => !x.Name!.ToLower().Contains("ra"), x => !(x.Name is { } name && name.Contains("ra"))),
        Case("!(member equals v ignoring case && b)", x => !(string.Equals(x.Name, "BETA", StringComparison.OrdinalIgnoreCase) && x.Kind == 1)),
        Case("!(member.ToUpper() == v && b)", x => !(x.Name!.ToUpper() == "BETA" && x.Kind == 1), x => !(x.Name == "beta" && x.Kind == 1)),
        Case("!(member > v)", x => !(x.Weight > 5)),
        Case("!(member <= v)", x => !(x.Weight <= 5)),
        Case("!(member > v && b)", x => !(x.Weight > 5 && x.Kind == 1)),
        Case("!(member > v || b)", x => !(x.Weight > 5 || x.Kind == 1)),
        Case("!(member of labels >= v)", x => !(x.Grade >= ParcelGrade.Mid)),
        Case("!(member of labels >= v && b)", x => !(x.Grade >= ParcelGrade.Mid && x.Kind == 1)),
        Case("!(member == true)", x => !(x.Fragile == true)),
        Case("!(member == true && b)", x => !(x.Fragile == true && x.Kind == 1)),
        Case("over members that are never null", x => !(x.Kind == 1 && x.Code == "x-1") && !x.Code.StartsWith("z")),
    ];

    /// <summary>The shapes across a relation, <c>All</c> among them: it is asked as "no row fails the test".</summary>
    public static IEnumerable<NegatedCase> AcrossARelation() =>
    [
        Case("x.Items.All(a && b)", x => x.Items!.All(i => i.Count == 1 && i.Label == "a")),
        Case("!x.Items.All(a && b)", x => !x.Items!.All(i => i.Count == 1 && i.Label == "a")),
        Case("x.Items.Any(!(a && b))", x => x.Items!.Any(i => !(i.Count == 1 && i.Label == "a"))),
        Case("x.Items.Any(!list.Contains(member))", x => x.Items!.Any(i => !Listed.Contains(i.Label))),
    ];

    /// <summary>The shapes that compare a member with another one of its row, either of which may be null, and <c>HasValue</c>.</summary>
    public static IEnumerable<NegatedCase> AgainstAnotherMember() =>
    [
        Case("!(member.HasValue && b)", x => !(x.Weight.HasValue && x.Kind == 1)),
        Case("!(a == other)", x => !(x.Name == x.Alias)),
        Case("!(a == other && b)", x => !(x.Name == x.Alias && x.Kind == 1)),
        Case("!(a != other && b)", x => !(x.Name != x.Alias && x.Kind == 1)),
        Case("!(a == other, never null, && b)", x => !(x.Name == x.Code && x.Kind == 1)),
        Case("!(a equals other ignoring case && b)", x => !(string.Equals(x.Name, x.Alias, StringComparison.OrdinalIgnoreCase) && x.Kind == 1)),
    ];

    /// <summary>
    ///     The tests that hold for a null with no negation around them. Cosmos DB takes them apart from the others: they leave out
    ///     a document that does not have the member there, as its guide says.
    /// </summary>
    public static IEnumerable<NegatedCase> ThatHoldForANull() =>
    [
        Case("a == null", x => x.Name == null),
        Case("a != null", x => x.Name != null),
        Case("a != v", x => x.Name != "beta"),
        Case("weight != v", x => x.Weight != 3),
        Case("label != v", x => x.Grade != ParcelGrade.Low),
        Case("flag != v", x => x.Fragile != true),
        Case("a == other", x => x.Name == x.Alias),
        Case("a != other", x => x.Name != x.Alias),
        Case("list.Contains(member) with a null in the list", x => ListedOrNull.Contains(x.Name)),
        Case("list.Contains(label)", x => GradesOrNone.Contains(x.Grade)),
    ];

    /// <summary>
    ///     The shapes over a cast that drops a fraction, which a store's own cast may round: a comparison of the column in its
    ///     place would answer for 2.9 as if it were not 2.
    /// </summary>
    public static IEnumerable<NegatedCase> OverALossyCast() =>
    [
        Case("!((int)member == v)", x => !((int?)x.Volume == 2)),
        Case("!((int)member != v)", x => !((int?)x.Volume != 2)),
        Case("!((int)member > v)", x => !((int?)x.Volume > 2)),
        Case("!((int)member > v && b)", x => !((int?)x.Volume > 2 && x.Kind == 1)),
        Case("!((int)member == v || b)", x => !((int?)x.Volume == 2 || x.Kind == 1)),
    ];

    /// <summary>The shapes that read a member through <c>Value</c>, where C# throws for a null and a document store fails the test.</summary>
    public static IEnumerable<NegatedCase> ThroughValue() =>
    [
        Case("!(member.Value > v && b)", x => !(x.Weight!.Value > 5 && x.Kind == 1), x => !(x.Weight > 5 && x.Kind == 1)),
        Case("!(flag.Value && b)", x => !(x.Fragile!.Value && x.Kind == 1), x => !(x.Fragile == true && x.Kind == 1)),
        Case("!flag.Value", x => !x.Fragile!.Value, x => x.Fragile != true),
        Case("!(flag.Value || b)", x => !(x.Fragile!.Value || x.Kind == 1), x => !(x.Fragile == true || x.Kind == 1)),
        Case("!(flag.Value == false && b)", x => !(x.Fragile!.Value == false && x.Kind == 1), x => !(x.Fragile == false && x.Kind == 1)),
    ];

    /// <summary>
    ///     The shapes that read a member that may be null through <c>Value</c>, <c>HasValue</c> or a default, negated or not. C#
    ///     throws for the <c>Value</c> of a null: a test through it reads as the same test of the member.
    /// </summary>
    public static IEnumerable<NegatedCase> Nullables() =>
    [
        .. ThroughValue(),
        Case("member.Value > v", x => x.Weight!.Value > 5, x => x.Weight > 5),
        Case("member.Value == v", x => x.Weight!.Value == 3, x => x.Weight == 3),
        Case("v < member.Value", x => 5 < x.Weight!.Value, x => 5 < x.Weight),
        Case("member.Value + v > w", x => x.Weight!.Value + 1 > 5, x => x.Weight + 1 > 5),
        Case("member.Value > other", x => x.Weight!.Value > x.Kind, x => x.Weight > x.Kind),
        Case("list.Contains(member.Value)", x => Weights.Contains(x.Weight!.Value), x => x.Weight is 3 or 5),
        Case("!list.Contains(member.Value)", x => !Weights.Contains(x.Weight!.Value), x => x.Weight is not (3 or 5)),
        Case("label.Value == v", x => x.Grade!.Value == ParcelGrade.Low, x => x.Grade == ParcelGrade.Low),
        Case("label.Value >= v", x => x.Grade!.Value >= ParcelGrade.Mid, x => x.Grade >= ParcelGrade.Mid),
        Case("!(label.Value >= v && b)", x => !(x.Grade!.Value >= ParcelGrade.Mid && x.Kind == 1), x => !(x.Grade >= ParcelGrade.Mid && x.Kind == 1)),
        Case("flag.Value", x => x.Fragile!.Value, x => x.Fragile == true),
        Case("flag.Value && b", x => x.Fragile!.Value && x.Kind == 1, x => x.Fragile == true && x.Kind == 1),
        Case("flag.Value || b", x => x.Fragile!.Value || x.Kind == 1, x => x.Fragile == true || x.Kind == 1),
        Case("flag.Value == false", x => x.Fragile!.Value == false, x => x.Fragile == false),
        Case("!((bool)flag && b)", x => !((bool)x.Fragile! && x.Kind == 1), x => !(x.Fragile == true && x.Kind == 1)),
        Case("member.HasValue", x => x.Weight.HasValue),
        Case("!member.HasValue", x => !x.Weight.HasValue),
        Case("member.HasValue == false", x => x.Weight.HasValue == false),
        Case("member.HasValue && b", x => x.Weight.HasValue && x.Kind == 1),
        Case("member.HasValue && member.Value > v", x => x.Weight.HasValue && x.Weight.Value > 5),
        Case("!(member.HasValue && member.Value > v)", x => !(x.Weight.HasValue && x.Weight.Value > 5)),
        Case("(member.HasValue ? member.Value : v) < w", x => (x.Weight.HasValue ? x.Weight.Value : 0) < 5),
        Case("(member ?? v) < w", x => (x.Weight ?? 0) < 3),
        Case("(member ?? v) != w", x => (x.Weight ?? 0) != 3),
        Case("!((member ?? v) < w)", x => !((x.Weight ?? 0) < 3)),
        Case("!((member ?? v) < w && b)", x => !((x.Weight ?? 0) < 3 && x.Kind == 1)),
        Case("(member ?? v) + other > w", x => (x.Weight ?? 0) + x.Kind > 4),
        Case("(text ?? v) == w", x => (x.Name ?? "z") == "z"),
        Case("(text ?? other ?? v) == w", x => (x.Name ?? x.Alias ?? "z") == "z"),
        Case("(text ?? other) == v", x => (x.Name ?? x.Alias) == "beta"),
        Case("!((text ?? other) == v)", x => !((x.Name ?? x.Alias) == "beta")),
        Case("(text ?? v).StartsWith(w)", x => (x.Name ?? "bee").StartsWith("b")),
        Case("!(text ?? other).StartsWith(v)", x => !(x.Name ?? x.Alias)!.StartsWith("b"), x => !((x.Name ?? x.Alias) is { } text && text.StartsWith('b'))),
        Case("list.Contains(text ?? v)", x => Listed.Contains(x.Name ?? "alpha")),
        Case("!list.Contains(text ?? other)", x => !Listed.Contains(x.Name ?? x.Alias)),
        Case("flag ?? v", x => x.Fragile ?? true),
        Case("!(flag ?? v)", x => !(x.Fragile ?? false)),
        Case("(flag ?? v) && b", x => (x.Fragile ?? true) && x.Kind == 1),
        Case("!((flag ?? v) && b)", x => !((x.Fragile ?? true) && x.Kind == 1)),
        Case("(label ?? v) == w", x => (x.Grade ?? ParcelGrade.Low) == ParcelGrade.Low),
        Case("(label ?? v) >= w", x => (x.Grade ?? ParcelGrade.High) >= ParcelGrade.Mid),
        Case("(label >= v ? label.Value : w) >= z", x => (x.Grade >= ParcelGrade.Mid ? x.Grade.Value : ParcelGrade.Low) >= ParcelGrade.High),
        Case("z <= (label >= v ? z : w)", x => ParcelGrade.High <= (x.Grade >= ParcelGrade.Mid ? ParcelGrade.High : ParcelGrade.Low)),
        Case("!((label ?? v) >= w)", x => !((x.Grade ?? ParcelGrade.High) >= ParcelGrade.Mid)),
        Case("(label ?? v) != w && b", x => (x.Grade ?? ParcelGrade.Low) != ParcelGrade.Low && x.Kind == 1),
        Case("v < (label ?? w)", x => ParcelGrade.Low < (x.Grade ?? ParcelGrade.Mid)),
        Case("!((b ? label : v) < w)", x => !((x.Kind == 1 ? x.Grade : ParcelGrade.Low) < ParcelGrade.Mid)),
        Case("!list.Contains(label)", x => !GradesOrNone.Contains(x.Grade)),
        Case("list.Contains(label.Value)", x => Grades.Contains(x.Grade!.Value), x => x.Grade is ParcelGrade.Low or ParcelGrade.High),
        Case("list.Contains(label ?? v)", x => Grades.Contains(x.Grade ?? ParcelGrade.High)),
        Case("!list.Contains(label ?? v)", x => !Grades.Contains(x.Grade ?? ParcelGrade.High)),
        Case("x.Items.Any((text ?? v) == w)", x => x.Items!.Any(i => (i.Label ?? "a") == "a")),
        Case("x.Items.All((text ?? v) == w)", x => x.Items!.All(i => (i.Label ?? "a") == "a")),
    ];

    /// <summary>
    ///     <c>HasValue</c> as a value of its own, compared or chosen by: MongoDB's driver holds a member the document does not
    ///     have unequal to null, and so answers wrong when the test is left to it.
    /// </summary>
    public static IEnumerable<NegatedCase> ComputedPresence() =>
    [
        Case("member.HasValue == other.HasValue", x => x.Weight.HasValue == x.Fragile.HasValue),
        Case("(label.HasValue ? label.Value : v) >= w", x => (x.Grade.HasValue ? x.Grade.Value : ParcelGrade.High) >= ParcelGrade.Mid),
        Case("(label.HasValue ? label.Value : v) == w", x => (x.Grade.HasValue ? x.Grade.Value : ParcelGrade.High) == ParcelGrade.High),
    ];

    /// <summary>
    ///     The functions and the order of a text, which the relational engines translate. A function answers null for a null
    ///     where C# throws: a comparison with it reads as one with a null member does.
    /// </summary>
    public static IEnumerable<NegatedCase> Functions() =>
    [
        Case("!Db.Like(member, pattern)", x => !Db.Like(x.Name, "b%")),
        Case("!(Db.Like(member, pattern) && b)", x => !(Db.Like(x.Name, "b%") && x.Kind == 1)),
        Case("!string.IsNullOrEmpty(member)", x => !string.IsNullOrEmpty(x.Name)),
        Case("!(string.IsNullOrEmpty(member) && b)", x => !(string.IsNullOrEmpty(x.Name) && x.Kind == 1)),
        Case("!(member.Trim() == v)", x => !(x.Name!.Trim() == "beta"), x => x.Name != "beta"),
        Case("member.Trim() != v", x => x.Name!.Trim() != "beta", x => x.Name != "beta"),
        Case("!(member.Trim() == v && b)", x => !(x.Name!.Trim() == "beta" && x.Kind == 1), x => !(x.Name == "beta" && x.Kind == 1)),
        Case("!(member.Trim() != v && b)", x => !(x.Name!.Trim() != "beta" && x.Kind == 1), x => !(x.Name != "beta" && x.Kind == 1)),
        Case("!(member.CompareTo(v) > 0 && b)", x => !(x.Name!.CompareTo("beta") > 0 && x.Kind == 1), x => !(x.Name == "bravo" && x.Kind == 1)),
    ];

    // ---------------------------------------------------------------- drawn from a seed

    /// <summary>What a drawn predicate tests in any store.</summary>
    public static readonly IReadOnlyList<NegatedCase> Atoms =
    [
        Case("Kind == 1", x => x.Kind == 1),
        Case("Code == x-1", x => x.Code == "x-1"),
        Case("Name == beta", x => x.Name == "beta"),
        Case("Name != beta", x => x.Name != "beta"),
        Case("Name == null", x => x.Name == null),
        Case("Weight > 5", x => x.Weight > 5),
        Case("Weight != 3", x => x.Weight != 3),
        Case("Grade >= Mid", x => x.Grade >= ParcelGrade.Mid),
        Case("Grade == Low", x => x.Grade == ParcelGrade.Low),
        Case("listed Name", x => Listed.Contains(x.Name)),
        Case("listed Name or null", x => ListedOrNull.Contains(x.Name)),
        Case("Name.StartsWith(b)", x => x.Name!.StartsWith("b"), x => x.Name is { } name && name.StartsWith('b')),
        Case("Name.ToUpper() == BETA", x => x.Name!.ToUpper() == "BETA", x => x.Name == "beta"),
    ];

    /// <summary>What a drawn predicate tests beside them on the document stores.</summary>
    public static readonly IReadOnlyList<NegatedCase> DocumentAtoms =
    [
        .. Atoms,
        Case("Weight.Value > 5", x => x.Weight!.Value > 5, x => x.Weight > 5),
        Case("Weight.HasValue", x => x.Weight.HasValue),
        Case("(Weight ?? 0) < 3", x => (x.Weight ?? 0) < 3),
        Case("Fragile.Value", x => x.Fragile!.Value, x => x.Fragile == true),
        Case("Fragile ?? true", x => x.Fragile ?? true),
        Case("(Name ?? Alias) == beta", x => (x.Name ?? x.Alias) == "beta"),
    ];

    /// <summary>What a drawn predicate tests beside them on the relational engines.</summary>
    public static readonly IReadOnlyList<NegatedCase> RelationalAtoms =
    [
        .. Atoms,
        Case("Like(Name, b%)", x => Db.Like(x.Name, "b%")),
        Case("IsNullOrEmpty(Name)", x => string.IsNullOrEmpty(x.Name)),
        Case("Name.Trim() == beta", x => x.Name!.Trim() == "beta", x => x.Name == "beta"),
        Case("Items.Any(Label == a)", x => x.Items!.Any(i => i.Label == "a")),
        Case("Items.All(Label == a && Count == 1)", x => x.Items!.All(i => i.Label == "a" && i.Count == 1)),
    ];

    /// <summary>
    ///     Predicates of up to four levels of <c>&amp;&amp;</c>, <c>||</c> and <c>!</c>, the same on every run: what the shapes
    ///     do together, which a test per shape does not say.
    /// </summary>
    public static IEnumerable<NegatedCase> Drawn(IReadOnlyList<NegatedCase> atoms, int count)
    {
        var random = new Random(20261225);
        return Enumerable.Range(0, count).Select(_ => Draw(atoms, random, depth: 4)).ToList();
    }

    private static NegatedCase Draw(IReadOnlyList<NegatedCase> atoms, Random random, int depth)
    {
        var kind = depth == 0 ? 0 : random.Next(5);
        if (kind == 0)
        {
            return atoms[random.Next(atoms.Count)];
        }

        var left = Draw(atoms, random, depth - 1);
        if (kind <= 2)
        {
            return new NegatedCase($"!({left.Text})", Expression.Lambda<Func<Parcel, bool>>(Expression.Not(left.Filter.Body), left.Filter.Parameters),
                x => !left.InMemory(x));
        }

        var right = Draw(atoms, random, depth - 1);
        var body = new Reparameterized(right.Filter.Parameters[0], left.Filter.Parameters[0]).Visit(right.Filter.Body);
        return kind == 3
            ? new NegatedCase($"({left.Text} && {right.Text})",
                Expression.Lambda<Func<Parcel, bool>>(Expression.AndAlso(left.Filter.Body, body), left.Filter.Parameters),
                x => left.InMemory(x) && right.InMemory(x))
            : new NegatedCase($"({left.Text} || {right.Text})",
                Expression.Lambda<Func<Parcel, bool>>(Expression.OrElse(left.Filter.Body, body), left.Filter.Parameters),
                x => left.InMemory(x) || right.InMemory(x));
    }

    private sealed class Reparameterized(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
