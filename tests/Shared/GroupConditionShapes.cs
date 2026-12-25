using System.Globalization;
using System.Linq.Expressions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;

namespace eQuantic.Core.Data.GroupConditions.Contract;

/// <summary>A load of a route. Some routes hold no weight, no price and no note at all, so what a group makes of them is null.</summary>
public sealed class Load : IEntity<string>
{
    [Modeling.Facet(Length = 40)]
    public string Id { get; set; } = "";

    /// <summary>Never null, and the partition where the store has one.</summary>
    [Modeling.Facet(Length = 40)]
    public string Route { get; set; } = "";

    [Modeling.Facet(Length = 40)]
    public string? Zone { get; set; }

    public LoadGrade? Grade { get; set; }

    public LoadPriority? Priority { get; set; }

    public DateTime? SentAt { get; set; }

    public bool? Fragile { get; set; }

    public int? Weight { get; set; }

    public decimal? Price { get; set; }

    public float? Volume { get; set; }

    [Modeling.Facet(Length = 40)]
    public string? Note { get; set; }

    /// <summary>Never null.</summary>
    public int Units { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>Kept as its labels, whose text orders otherwise than the values do (High, Low, Mid).</summary>
[Modeling.EnumType]
public enum LoadGrade
{
    Low = 1,
    Mid = 2,
    High = 3,
}

/// <summary>Kept as its number.</summary>
public enum LoadPriority
{
    Low = 1,
    Mid = 2,
    High = 3,
}

/// <summary>A condition over the groups of a key: what the store keeps of them, and what LINQ to Objects does.</summary>
/// <param name="Text">The condition as it is written, for the test's name.</param>
/// <param name="InStore">The groups the store keeps, each as its key and its number of rows.</param>
/// <param name="InMemory">The groups C# keeps of the same rows.</param>
public sealed record GroupCase(string Text, Func<IGroupedReadRepository<Load>, QueryOptions<Load>?, Task<List<string>>> InStore,
    Func<IEnumerable<Load>, List<string>> InMemory)
{
    public override string ToString() => Text;

    /// <summary>What the store's groups differ by from LINQ to Objects', or null.</summary>
    public async Task<string?> DifferenceAsync(IGroupedReadRepository<Load> store, QueryOptions<Load>? options = null)
    {
        var found = await InStore(store, options);
        var wanted = InMemory(GroupConditionShapes.Rows());
        var missing = wanted.Except(found).ToList();
        var extra = found.Except(wanted).ToList();
        return missing.Count == 0 && extra.Count == 0 && found.Count == wanted.Count
            ? null
            : $"{Text}: {found.Count} groups for {wanted.Count}, left out [{string.Join(", ", missing)}], too many [{string.Join(", ", extra)}]";
    }
}

/// <summary>
///     The conditions over a group (<c>having</c>), and the rows they are asked of, the same for every store. Each is checked
///     against LINQ to Objects over the same rows.
/// </summary>
public static class GroupConditionShapes
{
    private static readonly DateTime Noon = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    ///     Two routes without a weight in any row, one with a weight in some, one whose weights add up to zero, and others. The
    ///     rows without a grade are those of a route without a weight: a group whose key and whose maximum are both null.
    /// </summary>
    public static List<Load> Rows()
    {
        var rows = new List<Load>();
        void Add(string route, string? zone, LoadGrade? grade, bool? fragile, int? weight, string? note, int units) => rows.Add(new Load
        {
            Id = $"{route}-{rows.Count:D2}", Route = route, Zone = zone, Grade = grade, Fragile = fragile, Weight = weight,
            Price = weight * 1.5m, Volume = weight * 0.5f, Note = note, Units = units, Priority = (LoadPriority?)grade, SentAt = weight is { } hours ? Noon.AddHours(hours) : null,
        });

        Add("none", null, null, null, null, null, 1);
        Add("none", null, null, null, null, null, 2);
        Add("bare", "south", LoadGrade.Low, null, null, null, 4);
        Add("bare", "south", LoadGrade.Low, true, null, null, 5);
        Add("bare", "south", LoadGrade.Low, false, null, null, 6);
        Add("some", "north", LoadGrade.Mid, true, null, null, 1);
        Add("some", null, LoadGrade.Mid, false, 3, "beta", 3);
        Add("light", "north", LoadGrade.High, null, 1, "alpha", 1);
        Add("light", "east", LoadGrade.High, true, 3, "beta", 1);
        Add("heavy", "east", LoadGrade.Low, false, 5, null, 7);
        Add("heavy", null, LoadGrade.Mid, false, 7, "gamma", 8);
        Add("even", "north", LoadGrade.High, true, -2, "alpha", 2);
        Add("even", "north", LoadGrade.High, true, 2, "alpha", 2);
        Add("three", "east", LoadGrade.Mid, false, 3, "gamma", 3);
        return rows;
    }

    private static GroupCase Case<TKey>(string text, Expression<Func<Load, TKey>> key, Expression<Func<IGrouping<TKey, Load>, bool>> having) => new(text,
        async (store, options) => (await store.GroupByAsync(key, g => new { g.Key, Rows = g.Count() }, having, options))
            .Select(group => Text(group.Key, group.Rows)).ToList(),
        rows => rows.GroupBy(key.Compile()).Where(having.Compile()).Select(group => Text(group.Key, group.Count())).ToList());

    private static string Text(object? key, int rows) => string.Create(CultureInfo.InvariantCulture, $"{key ?? "null"} x{rows}");

    /// <summary>A condition over the routes.</summary>
    private static GroupCase Routes(string text, Expression<Func<IGrouping<string, Load>, bool>> having) => Case(text, x => x.Route, having);

    /// <summary>A minimum, a maximum or an average that may be null: no row of the group holds a value.</summary>
    public static IEnumerable<GroupCase> Aggregates() =>
    [
        Routes("!(max > v)", g => !(g.Max(x => x.Weight) > 3)),
        Routes("!(v < max)", g => !(3 < g.Max(x => x.Weight))),
        Routes("!(max <= v)", g => !(g.Max(x => x.Weight) <= 3)),
        Routes("!!(max > v)", g => !!(g.Max(x => x.Weight) > 3)),
        Routes("!!!(max > v)", g => !!!(g.Max(x => x.Weight) > 3)),
        Routes("max > v", g => g.Max(x => x.Weight) > 3),
        Routes("max <= v", g => g.Max(x => x.Weight) <= 3),
        Routes("max == v", g => g.Max(x => x.Weight) == 3),
        Routes("max != v", g => g.Max(x => x.Weight) != 3),
        Routes("v != max", g => 3 != g.Max(x => x.Weight)),
        Routes("!(max == v)", g => !(g.Max(x => x.Weight) == 3)),
        Routes("!(max != v)", g => !(g.Max(x => x.Weight) != 3)),
        Routes("max == null", g => g.Max(x => x.Weight) == null),
        Routes("!(max == null)", g => !(g.Max(x => x.Weight) == null)),
        Routes("!(max != null && b)", g => !(g.Max(x => x.Weight) != null && g.Count() > 1)),
        Routes("!(max == v && b)", g => !(g.Max(x => x.Weight) == 3 && g.Count() > 0)),
        Routes("!(max > v && b)", g => !(g.Max(x => x.Weight) > 3 && g.Count() > 0)),
        Routes("!(max > v || b)", g => !(g.Max(x => x.Weight) > 3 || g.Count() > 2)),
        Routes("!(!(max > v) && b)", g => !(!(g.Max(x => x.Weight) > 3) && g.Count() > 0)),
        Routes("!(max > v) && max <= v", g => !(g.Max(x => x.Weight) > 3) && g.Max(x => x.Weight) <= 3),
        Routes("!(min >= v)", g => !(g.Min(x => x.Weight) >= 3)),
        Routes("min != v", g => g.Min(x => x.Weight) != 3),
        Routes("min < v", g => g.Min(x => x.Weight) < 3),
        Routes("!(average > v)", g => !(g.Average(x => x.Weight) > 3)),
        Routes("average != v", g => g.Average(x => x.Weight) != 3),
        Routes("average != 0", g => g.Average(x => x.Weight) != 0),
        Routes("average == 0", g => g.Average(x => x.Weight) == 0),
        Routes("average < v", g => g.Average(x => x.Weight) < 3),
        Routes("!(average >= 0)", g => !(g.Average(x => x.Weight) >= 0)),
        Routes("average == null", g => g.Average(x => x.Weight) == null),
        Routes("average != null", g => g.Average(x => x.Weight) != null),
        Routes("!(max of a decimal > v)", g => !(g.Max(x => x.Price) > 4.5m)),
        Routes("average of a decimal != v", g => g.Average(x => x.Price) != 4.5m),
        Routes("max of a float != v", g => g.Max(x => x.Volume) != 1.5f),
        Routes("!(average of a float > v)", g => !(g.Average(x => x.Volume) > 1.5f)),
        Routes("max of a numbered enum <= v", g => g.Max(x => x.Priority) <= LoadPriority.Mid),
        Routes("!(max of a numbered enum <= v)", g => !(g.Max(x => x.Priority) <= LoadPriority.Mid)),
        Routes("max of a numbered enum != v", g => g.Max(x => x.Priority) != LoadPriority.Mid),
        Routes("max of a date <= v", g => g.Max(x => x.SentAt) <= Noon.AddHours(3)),
        Routes("!(max of a date <= v)", g => !(g.Max(x => x.SentAt) <= Noon.AddHours(3))),
        Routes("max of a date != v", g => g.Max(x => x.SentAt) != Noon.AddHours(3)),
        Routes("max of a text != v", g => g.Max(x => x.Note) != "beta"),
        Routes("!(min of a text == v && b)", g => !(g.Min(x => x.Note) == "alpha" && g.Count() > 0)),
    ];

    /// <summary>A sum, which is zero in C# and never null when no row of the group holds a value.</summary>
    public static IEnumerable<GroupCase> Sums() =>
    [
        Routes("sum == 0", g => g.Sum(x => x.Weight) == 0),
        Routes("sum != 0", g => g.Sum(x => x.Weight) != 0),
        Routes("sum <= 0", g => g.Sum(x => x.Weight) <= 0),
        Routes("sum < v", g => g.Sum(x => x.Weight) < 4),
        Routes("sum != v", g => g.Sum(x => x.Weight) != 3),
        Routes("!(sum == 0)", g => !(g.Sum(x => x.Weight) == 0)),
        Routes("!(sum > 0)", g => !(g.Sum(x => x.Weight) > 0)),
        Routes("!(sum >= 0)", g => !(g.Sum(x => x.Weight) >= 0)),
        Routes("!(sum == v && b)", g => !(g.Sum(x => x.Weight) == 3 && g.Count() > 0)),
        Routes("sum == null", g => g.Sum(x => x.Weight) == null),
        Routes("sum != null", g => g.Sum(x => x.Weight) != null),
        Routes("sum of a decimal == 0", g => g.Sum(x => x.Price) == 0m),
        Routes("!(sum of a decimal > v)", g => !(g.Sum(x => x.Price) > 4.5m)),
        Routes("sum of a float == 0", g => g.Sum(x => x.Volume) == 0),
        Routes("!(sum of a float > v)", g => !(g.Sum(x => x.Volume) > 1.5f)),
    ];

    /// <summary>What is never null: a count, and an aggregate of a member that is not.</summary>
    public static IEnumerable<GroupCase> NeverNull() =>
    [
        Routes("!(count > v)", g => !(g.Count() > 2)),
        Routes("count != v", g => g.Count() != 2),
        Routes("!(max of a member never null > v)", g => !(g.Max(x => x.Units) > 3)),
        Routes("average of a member never null != v", g => g.Average(x => x.Units) != 5),
        Routes("sum of a member never null != v", g => g.Sum(x => x.Units) != 3),
        Routes("a key never null != v", g => g.Key != "none"),
        Routes("!(a key never null == v && b)", g => !(g.Key == "none" && g.Count() > 0)),
    ];

    /// <summary>A key that may be null, which Cassandra has none of: its groups are of the primary key.</summary>
    public static IEnumerable<GroupCase> Keys() =>
    [
        Case("key != v", x => x.Zone, g => g.Key != "north"),
        Case("!(key == v)", x => x.Zone, g => !(g.Key == "north")),
        Case("!(key != v)", x => x.Zone, g => !(g.Key != "north")),
        Case("key == v", x => x.Zone, g => g.Key == "north"),
        Case("key == null", x => x.Zone, g => g.Key == null),
        Case("!(key == null)", x => x.Zone, g => !(g.Key == null)),
        Case("!(key == v && b)", x => x.Zone, g => !(g.Key == "north" && g.Count() > 0)),
        Case("!(key == v || b)", x => x.Zone, g => !(g.Key == "north" || g.Count() > 3)),
        Case("!(key == v || max > w)", x => x.Zone, g => !(g.Key == "north" || g.Max(x => x.Weight) > 5)),
        Case("a number: key != v", x => x.Weight, g => g.Key != 3),
        Case("a number: !(key > v)", x => x.Weight, g => !(g.Key > 3)),
        Case("a number: key <= v", x => x.Weight, g => g.Key <= 3),
        Case("a number: !(key <= v || max of another > w)", x => x.Weight, g => !(g.Key <= 3 || g.Max(x => x.Units) > 7)),
        Case("a numbered enum: key <= v", x => x.Priority, g => g.Key <= LoadPriority.Mid),
        Case("a numbered enum: !(key <= v && b)", x => x.Priority, g => !(g.Key <= LoadPriority.Mid && g.Count() > 0)),
        Case("a date: key < v", x => x.SentAt, g => g.Key < Noon.AddHours(3)),
        Case("a date: !(key < v)", x => x.SentAt, g => !(g.Key < Noon.AddHours(3))),
        Case("a flag: key != v", x => x.Fragile, g => g.Key != true),
        Case("a flag: !(key == v && b)", x => x.Fragile, g => !(g.Key == false && g.Count() > 0)),
        Case("labels: key != v", x => x.Grade, g => g.Key != LoadGrade.Mid),
        Case("labels: !(key == v && b)", x => x.Grade, g => !(g.Key == LoadGrade.Mid && g.Count() > 0)),
        Case("labels: key >= v", x => x.Grade, g => g.Key >= LoadGrade.Mid),
        Case("labels: !(key >= v)", x => x.Grade, g => !(g.Key >= LoadGrade.Mid)),
        Case("labels: !(key <= the last)", x => x.Grade, g => !(g.Key <= LoadGrade.High)),
        Case("labels: !(key > v) and a null maximum", x => x.Grade, g => !(g.Key > LoadGrade.Low) && !(g.Max(x => x.Weight) > 0)),
        Case("two members: !(a == v && b == w)", x => new { x.Zone, x.Weight }, g => !(g.Key.Zone == "north" && g.Key.Weight == 1)),
        Case("two members: a != v", x => new { x.Zone, x.Weight }, g => g.Key.Zone != "north"),
        Case("two members: !(b > w)", x => new { x.Zone, x.Weight }, g => !(g.Key.Weight > 3)),
    ];

    // ---------------------------------------------------------------- drawn from a seed

    private static readonly IReadOnlyList<(string Text, Expression<Func<IGrouping<string, Load>, bool>> Having)> Atoms =
    [
        ("max > 3", g => g.Max(x => x.Weight) > 3),
        ("max == 3", g => g.Max(x => x.Weight) == 3),
        ("max != 3", g => g.Max(x => x.Weight) != 3),
        ("max == null", g => g.Max(x => x.Weight) == null),
        ("2 >= min", g => 2 >= g.Min(x => x.Weight)),
        ("average < 3", g => g.Average(x => x.Weight) < 3),
        ("average != 0", g => g.Average(x => x.Weight) != 0),
        ("sum == 0", g => g.Sum(x => x.Weight) == 0),
        ("sum > 3", g => g.Sum(x => x.Weight) > 3),
        ("sum != 3", g => g.Sum(x => x.Weight) != 3),
        ("max of a text != beta", g => g.Max(x => x.Note) != "beta"),
        ("count > 2", g => g.Count() > 2),
        ("sum of units <= 4", g => g.Sum(x => x.Units) <= 4),
        ("key != light", g => g.Key != "light"),
        ("key == north", g => g.Key == "north"),
    ];

    /// <summary>
    ///     Conditions of up to four levels of <c>&amp;&amp;</c>, <c>||</c> and <c>!</c>, the same on every run, over the routes
    ///     or over the zones, whose key may be null.
    /// </summary>
    public static IEnumerable<GroupCase> Drawn(int count, bool zones)
    {
        var random = new Random(20261225);
        return Enumerable.Range(0, count).Select(_ =>
        {
            var (text, having) = Draw(random, depth: 4);
            return zones ? Case(text, x => x.Zone!, having) : Routes(text, having);
        }).ToList();
    }

    private static (string Text, Expression<Func<IGrouping<string, Load>, bool>> Having) Draw(Random random, int depth)
    {
        var kind = depth == 0 ? 0 : random.Next(5);
        if (kind == 0)
        {
            return Atoms[random.Next(Atoms.Count)];
        }

        var left = Draw(random, depth - 1);
        var parameters = left.Having.Parameters;
        if (kind <= 2)
        {
            return ($"!({left.Text})", Expression.Lambda<Func<IGrouping<string, Load>, bool>>(Expression.Not(left.Having.Body), parameters));
        }

        var right = Draw(random, depth - 1);
        var body = new Reparameterized(right.Having.Parameters[0], parameters[0]).Visit(right.Having.Body);
        return kind == 3
            ? ($"({left.Text} && {right.Text})", Expression.Lambda<Func<IGrouping<string, Load>, bool>>(Expression.AndAlso(left.Having.Body, body), parameters))
            : ($"({left.Text} || {right.Text})", Expression.Lambda<Func<IGrouping<string, Load>, bool>>(Expression.OrElse(left.Having.Body, body), parameters));
    }

    /// <summary>Runs drawn conditions, and fails with the ones that differ.</summary>
    public static async Task AssertDrawnAsync(IGroupedReadRepository<Load> store, int count, bool zones, QueryOptions<Load>? options = null)
    {
        var wrong = new List<string>();
        foreach (var condition in Drawn(count, zones))
        {
            if (await condition.DifferenceAsync(store, options) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of {count} differ:\n{string.Join("\n", wrong.Take(10))}");
    }

    // ---------------------------------------------------------------- what a group projects

    /// <summary>What each route's aggregates are, as the store projects them and as LINQ to Objects does.</summary>
    public static async Task AssertProjectedAsync(IGroupedReadRepository<Load> store)
    {
        var found = await store.GroupByAsync(x => x.Route, g => new
        {
            g.Key, Sum = g.Sum(x => x.Weight), Priced = g.Sum(x => x.Price), Volume = g.Sum(x => x.Volume), Units = g.Sum(x => x.Units),
            Max = g.Max(x => x.Weight), Mean = g.Average(x => x.Weight),
        });

        var wanted = Rows().GroupBy(x => x.Route).Select(g => new
        {
            g.Key, Sum = g.Sum(x => x.Weight), Priced = g.Sum(x => x.Price), Volume = g.Sum(x => x.Volume), Units = g.Sum(x => x.Units),
            Max = g.Max(x => x.Weight), Mean = g.Average(x => x.Weight),
        });
        Assert.That(found, Is.EquivalentTo(wanted));
    }

    private sealed class Reparameterized(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }
}
