using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>One sort a provider applies in memory: the key, its direction and where nulls go.</summary>
/// <param name="Key">The member selector over the sorted type.</param>
/// <param name="Descending">Whether the sort is descending.</param>
/// <param name="Nulls">Where the rows whose key is null go.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record MemorySort(LambdaExpression Key, bool Descending, NullsOrder Nulls);

/// <summary>
///     The rules every provider applies to the read shapes the same way, so that what a read means does not depend
///     on the store: which reads take <c>Skip</c>/<c>Take</c>, how they combine with a read's own limit, and how a
///     store that has to order rows itself (a related collection gathered from a second query, a Cassandra column
///     that is not a clustering key) orders them as the stores do.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class ReadShapes
{
    /// <summary>
    ///     Refuses <c>Skip</c>/<c>Take</c> on a read that works over every matching row (a count, a sum, a group) or
    ///     that pages by itself: silently counting a page, or paging twice, would answer another question.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The read's options.</param>
    /// <param name="read">The read, as the message names it (<c>CountAsync</c>).</param>
    public static void RefuseRowWindow<TEntity>(QueryOptions<TEntity>? options, string read) where TEntity : class
    {
        if (options is { SkipCount: not null } or { TakeCount: not null })
        {
            throw new NotSupportedException(
                $"Skip and Take shape the rows a read returns, and {read} does not return them that way; drop them from " +
                "the options (GetPagedAsync reads a page with its total, GetPageAsync pages by continuation).");
        }
    }

    /// <summary>
    ///     Refuses a row lock (<c>ForUpdate</c>) on a read that returns no rows to lock: a count, an aggregate, a
    ///     grouping or a distinct read. Without it, the read would run and lock nothing.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The read's options.</param>
    /// <param name="read">The read, for the message.</param>
    public static void RefuseRowLocks<TEntity>(QueryOptions<TEntity>? options, string read) where TEntity : class
    {
        if (options is { LocksRows: true })
        {
            throw new NotSupportedException(
                $"ForUpdate locks the rows a read returns, and {read} returns none, so it would lock nothing. Claim the " +
                "rows with a locking read (GetAllAsync with ForUpdate) inside the transaction instead.");
        }
    }

    /// <summary>Refuses what a distinct read cannot honour: an order, a skip or a limit.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The read's options.</param>
    public static void RefuseForDistinct<TEntity>(QueryOptions<TEntity>? options) where TEntity : class
    {
        if (options is { Sortings.Count: > 0 })
        {
            throw new NotSupportedException(
                "GetDistinctAsync returns the distinct values in no particular order; drop the sorting and order the values client-side.");
        }

        RefuseRowWindow(options, "GetDistinctAsync");

        if (options is { IncludePaths.Count: > 0 })
        {
            throw new NotSupportedException("Include does not apply to distinct values; drop the includes.");
        }
    }

    /// <summary>
    ///     The window a read returns: the options' <c>Skip</c> as the offset, and the smaller of the options'
    ///     <c>Take</c> and the read's own limit (one row for a first, two for a single) as the limit.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The read's options.</param>
    /// <param name="limit">The read's own limit, or <c>null</c>.</param>
    /// <returns>The offset and the limit, each <c>null</c> when absent.</returns>
    public static (int? Offset, int? Limit) Window<TEntity>(QueryOptions<TEntity>? options, int? limit) where TEntity : class
    {
        var take = options?.TakeCount;
        var effective = take is null ? limit : limit is null ? take : Math.Min(take.Value, limit.Value);
        var skip = options?.SkipCount is > 0 ? options.SkipCount : null;
        return (skip, effective);
    }

    /// <summary>
    ///     The sorts of the options with where each places its nulls, each key as the application settled it
    ///     (<c>x =&gt; byName ? x.Name : x.Code</c> is the member chosen) and without any that is one for every row.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="options">The read's options.</param>
    public static IReadOnlyList<MemorySort> Sorts<TEntity>(QueryOptions<TEntity>? options) where TEntity : class =>
        options is null
            ? []
            : Settled(options.Sortings.Where(sort => sort is not null)
                .Select(sort => new MemorySort(sort.KeySelector, sort.Direction == eQuantic.Linq.Web.SortDirection.Descending,
                    options.NullsOrderOf(sort))), last: options.AfterCustomization is null);

    /// <summary>The sorts of an include's shape, settled as those of a read's options are.</summary>
    /// <param name="shape">The include's shape.</param>
    public static IReadOnlyList<MemorySort> Sorts(IncludeShape shape) => Settled(Written(shape), last: true);

    private static IEnumerable<MemorySort> Written(IncludeShape shape) =>
        shape.Sortings.Select(sort => new MemorySort(sort.KeySelector, sort.Descending, sort.Nulls));

    // A customization that follows the sorts may order by more: only without one is the last of them the read's last.
    private static List<MemorySort> Settled(IEnumerable<MemorySort> sorts, bool last)
    {
        var settled = new List<MemorySort>();
        foreach (var sort in sorts)
        {
            if (SortKey.Settled(sort.Key) is { } key)
            {
                settled.Add(sort with { Key = key });
            }
        }

        if (last && settled is [.., var sorted])
        {
            settled[^1] = sorted with { Key = SortKey.WithoutCast(sorted.Key) };
        }

        return settled;
    }

    /// <summary>
    ///     Whether a placement is the one a store whose nulls sort as the smallest value gives anyway (MongoDB and
    ///     Cosmos DB: first ascending, last descending).
    /// </summary>
    /// <param name="nulls">The placement asked for.</param>
    /// <param name="descending">The direction of the sort.</param>
    public static bool IsNullsSmallest(NullsOrder nulls, bool descending) =>
        nulls == NullsOrder.Default || nulls == (descending ? NullsOrder.Last : NullsOrder.First);

    /// <summary>
    ///     Orders rows in memory as a store does: text by code point (UTF-8's byte order, which is how Cassandra clusters
    ///     text and MongoDB compares it; ordinal UTF-16 would put a character past U+FFFF, a surrogate pair, before
    ///     U+E000–U+FFFF), the rest by its own ordering, and nulls go
    ///     where each sort says (first when ascending and last when descending by default, as nulls sort as the
    ///     smallest value). The member marked <c>[UnknownLabel]</c>, which reads a label this version does not declare,
    ///     has no value to be ordered by and sorts where null sorts, as an <c>ORDER BY</c> of the labels' ranks places it.
    ///     The sort is stable.
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <param name="rows">The rows.</param>
    /// <param name="sorts">The sorts, primary first.</param>
    public static IEnumerable<T> Order<T>(IEnumerable<T> rows, IReadOnlyList<MemorySort> sorts)
    {
        if (sorts.Count == 0)
        {
            return rows;
        }

        var keys = sorts.Select(sort => Boxed<T>(sort.Key)).ToArray();
        return rows
            .Select(row => (Row: row, Keys: keys.Select(key => key(row)).ToArray()))
            .OrderBy(entry => entry.Keys, new KeysComparer(sorts))
            .Select(entry => entry.Row);
    }

    private static object? Ranked(object? key) =>
        key is Enum member && Modeling.EnumLabels.IsUnknown(member) ? null : key;

    /// <summary>Applies an include's order, skip and limit to one parent's related rows (already filtered).</summary>
    /// <typeparam name="T">The related row type.</typeparam>
    /// <param name="rows">One parent's related rows.</param>
    /// <param name="shape">The include's shape.</param>
    public static List<T> Page<T>(IEnumerable<T> rows, IncludeShape shape)
    {
        // As they are written: each key compiles once for the shape, and one that is the same for every row moves none here.
        var ordered = Order(rows, Written(shape).ToList());
        if (shape.SkipCount is > 0)
        {
            ordered = ordered.Skip(shape.SkipCount.Value);
        }

        if (shape.TakeCount is { } take)
        {
            ordered = ordered.Take(take);
        }

        return ordered.ToList();
    }

    // A sort key compiles once per key expression (once per shape, however many parents it pages), not once per call.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LambdaExpression,
        System.Collections.Concurrent.ConcurrentDictionary<Type, Delegate>> Compiled = new();

    private static Func<T, object?> Boxed<T>(LambdaExpression key) =>
        (Func<T, object?>)Compiled.GetValue(key, static _ => new System.Collections.Concurrent.ConcurrentDictionary<Type, Delegate>())
            .GetOrAdd(typeof(T), static (_, key) => Compile<T>(key), key);

    private static Func<T, object?> Compile<T>(LambdaExpression key)
    {
        var parameter = Expression.Parameter(typeof(T), "row");
        var body = key.Inline(parameter.Type == key.Parameters[0].Type ? parameter : Expression.Convert(parameter, key.Parameters[0].Type));

        // What a store computes from a null is null, where C# would throw on the row.
        var boxed = Expression.Lambda<Func<T, object?>>(Expression.Convert(body, typeof(object)), parameter);
        return ((Expression<Func<T, object?>>)PredicateNormalizer.NullSafe(boxed)).Compile();
    }

    /// <summary>
    ///     Text in code point order: UTF-16 compared unit by unit, with the surrogates moved above U+E000–U+FFFF, which is
    ///     the order of the code points and of their UTF-8 bytes.
    /// </summary>
    private static int CompareCodePoints(string left, string right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var index = 0; index < length; index++)
        {
            if (left[index] != right[index])
            {
                return InCodePointOrder(left[index]) - InCodePointOrder(right[index]);
            }
        }

        return left.Length - right.Length;

        static int InCodePointOrder(char unit) => unit >= 0xD800 ? (unit >= 0xE000 ? unit - 0x800 : unit + 0x2000) : unit;
    }

    /// <summary>
    ///     Two keys in the order <see cref="Order{T}" /> puts them: text by code point, the member marked
    ///     <c>[UnknownLabel]</c> where null goes, the rest by its own ordering.
    /// </summary>
    /// <param name="left">A key.</param>
    /// <param name="right">Another key.</param>
    /// <param name="nullsFirst">Whether a key without a value comes before every other.</param>
    internal static int CompareKeys(object? left, object? right, bool nullsFirst)
    {
        left = Ranked(left);
        right = Ranked(right);
        if (left is null || right is null)
        {
            return left is null && right is null ? 0 : (left is null) == nullsFirst ? -1 : 1;
        }

        return left is string text && right is string other
            ? CompareCodePoints(text, other)
            : Comparer<object>.Default.Compare(left, right);
    }

    private sealed class KeysComparer(IReadOnlyList<MemorySort> sorts) : IComparer<object?[]>
    {
        public int Compare(object?[]? x, object?[]? y)
        {
            for (var index = 0; index < sorts.Count; index++)
            {
                var sort = sorts[index];

                // Nulls are placed independently of the direction, which inverts what is answered here.
                var nullsFirst = sort.Nulls switch
                {
                    NullsOrder.First => true,
                    NullsOrder.Last => false,
                    _ => !sort.Descending,
                };
                var compared = CompareKeys(x![index], y![index], nullsFirst != sort.Descending);
                if (compared != 0)
                {
                    return sort.Descending ? -compared : compared;
                }
            }

            return 0;
        }
    }
}
