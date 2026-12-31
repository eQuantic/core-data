using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.ComputedFilters.Contract;

/// <summary>An order by a computed key, and the key each row has in memory.</summary>
public sealed class ComputedSort
{
    private readonly Func<QueryOptions<Shipment>, bool, NullsOrder, QueryOptions<Shipment>> _apply;

    private ComputedSort(string text, Func<QueryOptions<Shipment>, bool, NullsOrder, QueryOptions<Shipment>> apply, Func<Shipment, object?> inMemory) =>
        (Text, _apply, InMemory) = (text, apply, inMemory);

    /// <summary>The key as it is written, for the test's name.</summary>
    public string Text { get; }

    /// <summary>The key of a row, null where C# would throw on a null member.</summary>
    public Func<Shipment, object?> InMemory { get; }

    /// <summary>An order by a key.</summary>
    /// <param name="text">The key as it is written.</param>
    /// <param name="key">The key the store computes.</param>
    /// <param name="inMemory">The key in memory, where C# would throw on a null member.</param>
    public static ComputedSort By<TKey>(string text, Expression<Func<Shipment, TKey>> key, Func<Shipment, object?>? inMemory = null)
    {
        var compiled = inMemory is null ? key.Compile() : null;
        return new ComputedSort(text, (options, descending, nulls) => (descending, nulls) switch
        {
            (true, NullsOrder.Default) => options.ThenByDescending(key),
            (true, _) => options.ThenByDescending(key, nulls),
            (false, NullsOrder.Default) => options.ThenBy(key),
            _ => options.ThenBy(key, nulls),
        }, inMemory ?? (row => compiled!(row)));
    }

    /// <summary>Adds the order to a read's.</summary>
    public QueryOptions<Shipment> AddTo(QueryOptions<Shipment> options, bool descending = false, NullsOrder nulls = NullsOrder.Default) =>
        _apply(options, descending, nulls);

    /// <summary>The rows in the order C# gives the keys, a text as the store orders texts.</summary>
    /// <param name="rows">The rows, in the order the ones that tie keep.</param>
    /// <param name="descending">Whether the largest key is first.</param>
    /// <param name="nullsFirst">Whether a row whose key is null is before the others.</param>
    /// <param name="texts">How the store orders two texts; by their characters' codes when omitted.</param>
    public IOrderedEnumerable<Shipment> Order(IEnumerable<Shipment> rows, bool descending, bool nullsFirst, IComparer<string>? texts = null)
    {
        var keys = new Keys(texts ?? StringComparer.Ordinal);
        var placed = rows.OrderBy(row => InMemory(row) is null == nullsFirst ? 0 : 1);
        return descending ? placed.ThenByDescending(InMemory, keys) : placed.ThenBy(InMemory, keys);
    }

    public override string ToString() => Text;

    private sealed class Keys(IComparer<string> texts) : IComparer<object?>
    {
        public int Compare(object? left, object? right) =>
            left is string one && right is string other ? texts.Compare(one, other) : Comparer<object?>.Default.Compare(left, right);
    }
}

/// <summary>The orders whose key is computed, the same for every store, each checked against LINQ to Objects over the same rows.</summary>
public static class ComputedSortShapes
{
    private static readonly decimal Tax = 1.21m;
    private static readonly string[] Codes = ["o1", "x-2"];
    private static readonly List<int> Quantities = [1, 3];
    private static readonly string?[] Carriers = [null, "c1"];

    /// <summary>Every shape over the row's own members.</summary>
    public static IEnumerable<ComputedSort> OwnMembers() => [.. Numbers(), .. Texts(), .. Dated()];

    /// <summary>Arithmetic, defaults, choices, casts and <c>Math</c>.</summary>
    public static IEnumerable<ComputedSort> Numbers() =>
    [
        ComputedSort.By("a product", x => x.Total * x.Quantity),
        ComputedSort.By("a product with a captured value", x => x.Total * Tax),
        ComputedSort.By("a sum of doubles", x => x.Weight + x.Quantity),
        ComputedSort.By("a difference that may be null", x => x.Discount - x.Total),
        ComputedSort.By("a whole quotient", x => x.Quantity / 2),
        ComputedSort.By("a remainder", x => x.Quantity % 3),
        ComputedSort.By("a negation", x => -x.Quantity),
        ComputedSort.By("a negation that may be null", x => -x.Packs),
        ComputedSort.By("a default", x => x.Discount ?? 0),
        ComputedSort.By("a default of another member", x => x.Discount ?? x.Total),
        ComputedSort.By("a choice", x => x.State == ShipmentState.Paid ? 1 : 0),
        ComputedSort.By("a choice between members", x => x.Quantity > 2 ? x.Total : -x.Total),
        ComputedSort.By("a choice by a null", x => x.Packs == null ? 100 : x.Packs.Value),
        ComputedSort.By("a rank of states", x => x.State == ShipmentState.Open ? 0 : x.State == ShipmentState.Draft ? 1 : 2),
        ComputedSort.By("a cast that drops a fraction", x => (int)x.Total),
        ComputedSort.By("a cast of a double that drops a fraction", x => (long)x.Weight),
        ComputedSort.By("a cast of a null that drops a fraction", x => (int?)x.Volume),
        ComputedSort.By("a cast to a float", x => (float)x.Weight),
        ComputedSort.By("a cast before a sum", x => (int)x.Total + x.Quantity),
        ComputedSort.By("a test", x => x.Total > 1),
        ComputedSort.By("a test of two members", x => x.Quantity > 0 && x.Discount != null),
        ComputedSort.By("whether there is a value", x => x.Packs.HasValue),
        ComputedSort.By("a flag turned", x => !x.Marked && x.Quantity > 1),
        ComputedSort.By("a flag by default", x => x.Fragile ?? false),
        ComputedSort.By("the value of a nullable computed", x => x.Packs!.Value * 2, x => x.Packs * 2),
        ComputedSort.By("Math.Abs", x => Math.Abs(x.Total)),
        ComputedSort.By("Math.Round", x => Math.Round(x.Total)),
        ComputedSort.By("Math.Round to digits", x => Math.Round(x.Total / 3, 1)),
        ComputedSort.By("Math.Floor", x => Math.Floor(x.Total)),
        ComputedSort.By("Math.Max", x => Math.Max(x.Quantity, 1)),
    ];

    /// <summary>What is computed from a text, and texts computed.</summary>
    public static IEnumerable<ComputedSort> Texts() =>
    [
        ComputedSort.By("Length", x => x.Code.Length),
        ComputedSort.By("Length of a text that may be null", x => x.Name!.Length, x => x.Name?.Length),
        ComputedSort.By("a letter case", x => x.Code.ToUpper()),
        ComputedSort.By("a part of a text", x => x.Code.Substring(1)),
        ComputedSort.By("a text trimmed", x => x.Name!.Trim(), x => x.Name?.Trim()),
        ComputedSort.By("a text added", x => x.Code + "/" + x.Quantity),
        ComputedSort.By("a default for a text", x => x.CarrierId ?? "none"),
        ComputedSort.By("whether a text begins with another", x => x.Code.StartsWith("x")),
        ComputedSort.By("a choice by a part of a text", x => x.Code.Contains("1") ? 0 : x.Code.EndsWith("2") ? 1 : 2),
        ComputedSort.By("a choice by a text whatever its case", x => x.Code.StartsWith("O", StringComparison.OrdinalIgnoreCase) ? 0 : x.Code.ToLower() == "x-2" ? 1 : 2),
        ComputedSort.By("a choice by a list", x => Codes.Contains(x.Code) ? 0 : Quantities.Contains(x.Quantity) ? 1 : 2),
        ComputedSort.By("a choice by a list that holds a null", x => Carriers.Contains(x.CarrierId) ? 0 : 1),
    ];

    /// <summary>Parts of a date, and dates computed.</summary>
    public static IEnumerable<ComputedSort> Dated() =>
    [
        ComputedSort.By("Year", x => x.PlacedAt.Year),
        ComputedSort.By("Month", x => x.PlacedAt.Month),
        ComputedSort.By("Hour", x => x.PlacedAt.Hour),
        ComputedSort.By("DayOfWeek", x => x.PlacedAt.DayOfWeek),
        ComputedSort.By("Date", x => x.PlacedAt.Date),
        ComputedSort.By("Year of a date that may be null", x => x.ShippedAt!.Value.Year, x => x.ShippedAt?.Year),
        ComputedSort.By("a default for a date", x => x.ShippedAt ?? x.PlacedAt),
        ComputedSort.By("AddDays of a member", x => x.PlacedAt.AddDays(x.Quantity)),
    ];

    /// <summary>Keys computed with the members of a referenced row, a missing one read as null.</summary>
    public static IEnumerable<ComputedSort> AcrossAReference() =>
    [
        ComputedSort.By("a referenced text's length", x => x.Carrier!.Name!.Length, x => x.Carrier?.Name?.Length),
        ComputedSort.By("a referenced member's length and the row's own", x => x.Carrier!.Name!.Length + x.Quantity, x => x.Carrier?.Name?.Length + x.Quantity),
        ComputedSort.By("a default for a referenced text", x => x.Carrier!.Name ?? "none", x => x.Carrier?.Name ?? "none"),
        ComputedSort.By("whether there is a reference", x => x.Carrier == null ? 0 : 1),
        ComputedSort.By("a referenced text where there is one", x => x.Carrier != null ? x.Carrier.Name : x.Code),
        ComputedSort.By("a test of a referenced text", x => x.Carrier!.Name == "porto", x => x.Carrier?.Name == "porto"),
    ];

    /// <summary>What the order of the rows read differs from the one expected by, or null.</summary>
    public static string? Difference(string order, IEnumerable<Shipment> actual, IEnumerable<Shipment> expected, Func<Shipment, object?> key)
    {
        var (found, wanted) = (actual.ToList(), expected.ToList());
        for (var index = 0; index < Math.Max(found.Count, wanted.Count); index++)
        {
            if (index >= found.Count || index >= wanted.Count || found[index].Id != wanted[index].Id)
            {
                return $"{order}: {found.Count} rows for {wanted.Count}, the first apart at {index}\n  expected: {Sample(wanted)}\n  read:     {Sample(found)}";

                string Sample(List<Shipment> rows) => string.Join(", ", rows.Skip(Math.Max(index - 1, 0)).Take(5).Select(row => $"{row.Id}={Known(row) ?? "null"}"));
            }
        }

        return null;

        object? Known(Shipment row) => wanted.FirstOrDefault(other => other.Id == row.Id) is { } same ? key(same) : "?";
    }
}

/// <summary>What a store's reads by a computed key are held to, whatever the store: the order LINQ to Objects gives the same rows.</summary>
/// <param name="Shipments">The repository.</param>
/// <param name="Rows">The rows in memory, their relations loaded.</param>
/// <param name="Options">A read of the rows a filter keeps, all of them when null, with the opt-ins the store asks for.</param>
public sealed record ComputedSortReads(IAsyncRepository<Shipment, string> Shipments, IReadOnlyList<Shipment> Rows,
    Func<Expression<Func<Shipment, bool>>?, QueryOptions<Shipment>> Options)
{
    /// <summary>Whether the store puts a null after every value when it orders by one, ascending.</summary>
    public bool SortsNullsLast { get; init; }

    /// <summary>How the store orders these texts; by their characters' codes when it is not said.</summary>
    public Func<IReadOnlyCollection<string>, Task<IComparer<string>>> Texts { get; init; } = _ => Task.FromResult<IComparer<string>>(StringComparer.Ordinal);

    private Task<IComparer<string>> TextsOf(ComputedSort sort) => Texts(Rows.Select(sort.InMemory).OfType<string>().Distinct().ToList());

    /// <summary>Reads by the key both ways, nulls where the store puts them.</summary>
    public async Task AreOrderedAsync(ComputedSort sort)
    {
        Assert.That(Rows.Select(sort.InMemory).Distinct().Count(), Is.InRange(2, Rows.Count - 1), "a key that is one for every row, or another for each, proves nothing");
        var texts = await TextsOf(sort);
        foreach (var descending in new[] { false, true })
        {
            var read = await Shipments.GetAllAsync(sort.AddTo(Options(null), descending).ThenBy(x => x.Id));

            var expected = sort.Order(Rows, descending, SortsNullsLast == descending, texts).ThenBy(row => row.Id, StringComparer.Ordinal);
            Assert.That(ComputedSortShapes.Difference(sort.Text + (descending ? ", descending" : ""), read, expected, sort.InMemory), Is.Null);
        }
    }

    /// <summary>Reads by each key that may be null, the nulls where the read says.</summary>
    public async Task PlaceNullsAsync(IEnumerable<ComputedSort> sorts, bool descending, NullsOrder nulls)
    {
        var placed = 0;
        foreach (var sort in sorts.Where(sort => Rows.Any(row => sort.InMemory(row) is null)))
        {
            var read = await Shipments.GetAllAsync(sort.AddTo(Options(null), descending, nulls).ThenBy(x => x.Id));

            var expected = sort.Order(Rows, descending, nulls == NullsOrder.First, await TextsOf(sort)).ThenBy(row => row.Id, StringComparer.Ordinal);
            Assert.That(ComputedSortShapes.Difference(sort.Text, read, expected, sort.InMemory), Is.Null);
            placed++;
        }

        Assert.That(placed, Is.GreaterThan(3), "a key that is never null proves nothing");
    }

    /// <summary>Cuts a window, a page, the first row and a projection from a computed order.</summary>
    public async Task CutTheOrderAsync()
    {
        QueryOptions<Shipment> Ordered(Expression<Func<Shipment, bool>>? filter = null) =>
            Options(filter).OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Code.Length).ThenBy(x => x.Id);
        List<Shipment> Expected(Func<Shipment, bool> filter) =>
            [.. Rows.Where(filter).OrderByDescending(x => x.Total * x.Quantity).ThenBy(x => x.Code.Length).ThenBy(x => x.Id, StringComparer.Ordinal)];
        var expected = Expected(_ => true).Select(x => x.Id).ToList();
        var kept = Expected(x => x.Quantity > 0);

        var window = await Shipments.GetAllAsync(Ordered().Skip(5).Take(7));
        Assert.That(window.Select(x => x.Id), Is.EqualTo(expected.Skip(5).Take(7)));

        var skipped = await Shipments.GetAllAsync(Ordered().Skip(150));
        Assert.That(skipped.Select(x => x.Id), Is.EqualTo(expected.Skip(150)));

        var page = await Shipments.GetPagedAsync(new PageRequest(3, 10), Ordered(x => x.Quantity > 0));
        Assert.That(page.Items.Select(x => x.Id), Is.EqualTo(kept.Skip(20).Take(10).Select(x => x.Id)));
        Assert.That(page.TotalCount, Is.EqualTo(kept.Count));

        var first = await Shipments.GetFirstAsync(Ordered(x => x.Quantity > 0));
        Assert.That(first?.Id, Is.EqualTo(kept[0].Id));

        var mapped = await Shipments.GetMappedAsync(x => x.Id, Ordered().Take(4));
        Assert.That(mapped, Is.EqualTo(expected.Take(4)));
    }

    /// <summary>Orders by keys that are one for every row beside one that is not, and by nothing else.</summary>
    public async Task OrderByNothingAsync()
    {
        var none = 1;
        var expected = Rows.OrderByDescending(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();

        var read = await Shipments.GetAllAsync(Options(null).OrderBy(x => 1).ThenByDescending(x => none + 1).ThenByDescending(x => x.Id).ThenBy(x => "same").Take(9));
        Assert.That(read.Select(x => x.Id), Is.EqualTo(expected.Take(9)));

        // Nothing is left to order by, which an engine that pages by an order alone needs.
        Assert.That(await Shipments.GetAllAsync(Options(null).OrderBy(x => 1).Take(3)), Has.Exactly(3).Items);
        Assert.That(await Shipments.GetAllAsync(Options(null).OrderBy(x => 1).Skip(2).Take(3)), Has.Exactly(3).Items);
    }

    /// <summary>Orders by a key the application chooses, which leaves a member or nothing: neither is computed by the store.</summary>
    public async Task OrderByWhatTheApplicationChoosesAsync()
    {
        var (byId, prioritize, none, given) = (true, false, (string?)null, (string?)"given");
        var backwards = Rows.OrderByDescending(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).Take(9).ToList();
        foreach (var (text, order) in new (string, Func<QueryOptions<Shipment>, QueryOptions<Shipment>>)[]
                 {
                     ("the member chosen", options => options.OrderByDescending(x => byId ? x.Id : x.Code)),
                     ("the member left", options => options.OrderByDescending(x => prioritize ? x.Quantity.ToString() : x.Id)),
                     ("a default for nothing", options => options.OrderByDescending(x => none ?? x.Id)),
                     ("a default never asked for", options => options.OrderBy(x => given ?? x.Code).ThenByDescending(x => x.Id)),
                     ("a test already false", options => options.OrderBy(x => prioritize && x.Marked).ThenByDescending(x => x.Id)),
                     ("a test already true", options => options.OrderBy(x => byId || x.Quantity > 1).ThenByDescending(x => x.Id)),
                     ("a choice by a test already false", options => options.OrderBy(x => prioritize && x.Quantity > 1 ? 1 : 0).ThenByDescending(x => x.Id)),
                     ("a value that is one for every row", options => options.OrderByDescending(x => prioritize ? x.Total : 0).ThenByDescending(x => x.Id)),
                 })
        {
            var read = await Shipments.GetAllAsync(order(Options(null)).Take(9));
            Assert.That(read.Select(x => x.Id), Is.EqualTo(backwards), text);
        }
    }

    /// <summary>Orders by a cast of a member alone, which ties rows no other order follows: the rows are in the order of what the cast gives.</summary>
    public async Task OrderByACastAloneAsync()
    {
        foreach (var sort in new[]
                 {
                     ComputedSort.By("(int)x.Total", x => (int)x.Total), ComputedSort.By("(double)x.Total", x => (double)x.Total), ComputedSort.By("(float)x.Weight", x => (float)x.Weight),
                     ComputedSort.By("(long)x.Weight", x => (long)x.Weight), ComputedSort.By("(decimal)x.Weight", x => (decimal)x.Weight),
                 })
        {
            foreach (var descending in new[] { false, true })
            {
                var read = await Shipments.GetAllAsync(sort.AddTo(Options(null), descending));
                Assert.That(read.Select(sort.InMemory), Is.EqualTo(sort.Order(Rows, descending, nullsFirst: false).Select(sort.InMemory)), sort.Text + (descending ? ", descending" : ""));
            }
        }
    }

    /// <summary>Orders and cuts the related rows of an include by computed keys.</summary>
    public async Task OrderAnIncludeAsync()
    {
        var ordered = await Shipments.GetAllAsync(Options(null).Include(x => x.Legs, legs => legs.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id)));
        var cut = await Shipments.GetAllAsync(Options(null).Include(x => x.Legs, legs => legs.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id).Take(2)));
        var skipped = await Shipments.GetAllAsync(Options(null).Include(x => x.Legs, legs => legs.OrderBy(leg => leg.CarrierId ?? "z").ThenBy(leg => -leg.Distance).ThenBy(leg => 1).ThenBy(leg => leg.Id).Skip(1)));

        var farthest = Rows.ToDictionary(row => row.Id, row => row.Legs!.OrderByDescending(leg => leg.Distance * leg.Distance).ThenBy(leg => leg.Id, StringComparer.Ordinal).Select(leg => leg.Id).ToList());
        var byCarrier = Rows.ToDictionary(row => row.Id, row => row.Legs!.OrderBy(leg => leg.CarrierId ?? "z", StringComparer.Ordinal).ThenBy(leg => -leg.Distance).ThenBy(leg => leg.Id, StringComparer.Ordinal).Select(leg => leg.Id).ToList());
        Assert.That(farthest.Values.Any(legs => !legs.SequenceEqual(legs.Order(StringComparer.Ordinal))), Is.True, "legs already in the order of their ids prove nothing");
        Assert.That(new[] { ordered.Count(), cut.Count(), skipped.Count() }, Is.All.EqualTo(Rows.Count));
        Assert.Multiple(() =>
        {
            foreach (var (read, expected) in new[]
                     {
                         (ordered, farthest), (cut, farthest.ToDictionary(row => row.Key, row => row.Value.Take(2).ToList())),
                         (skipped, byCarrier.ToDictionary(row => row.Key, row => row.Value.Skip(1).ToList())),
                     })
            {
                foreach (var row in read)
                {
                    Assert.That((row.Legs ?? []).Select(leg => leg.Id), Is.EqualTo(expected[row.Id]), row.Id);
                }
            }
        });
    }
}
