using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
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
