using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A sort key that says where the rows without one go (<see cref="NullsOrder" />), which <c>OrderBy</c> has no word for.
///     A recorded read carries it to the translator, which renders the placement; run in memory it orders that way itself.
/// </summary>
internal sealed class PlacedKey : IComparable<PlacedKey>, IComparable
{
    private readonly object? _key;
    private readonly bool _missingFirst;

    private PlacedKey(object? key, bool missingFirst)
    {
        _key = key;
        _missingFirst = missingFirst;
    }

    /// <summary>The key placed. The name a translator recognises it by.</summary>
    /// <param name="key">The key.</param>
    /// <param name="nulls">Where a missing key goes.</param>
    /// <param name="descending">Whether the sort is descending: it inverts every comparison, and a placement does not move.</param>
    public static PlacedKey Of(object? key, NullsOrder nulls, bool descending) => new(key, (nulls == NullsOrder.First) != descending);

    /// <summary>The selector with its key placed, or as it is when nulls go where the store puts them.</summary>
    public static LambdaExpression Selector(LambdaExpression selector, NullsOrder nulls, bool descending) =>
        nulls == NullsOrder.Default
            ? selector
            : Expression.Lambda(
                Expression.Call(typeof(PlacedKey), nameof(Of), null, Expression.Convert(selector.Body, typeof(object)),
                    Expression.Constant(nulls), Expression.Constant(descending)),
                selector.Parameters);

    /// <inheritdoc />
    public int CompareTo(PlacedKey? other)
    {
        if (_key is null || other?._key is null)
        {
            return _key is null && other?._key is null ? 0 : (_key is null) == _missingFirst ? -1 : 1;
        }

        return Comparer<object>.Default.Compare(_key, other._key);
    }

    int IComparable.CompareTo(object? obj) => CompareTo(obj as PlacedKey);
}
