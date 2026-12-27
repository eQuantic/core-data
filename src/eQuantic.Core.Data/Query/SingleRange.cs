using System;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     The doubles that read as a float: every one up to halfway to the next float on either side. A double a filter casts to a float
///     and compares with a constant is asked by them of the member itself, as <see cref="DateRanges" /> asks a date: the store reads
///     the range off an index of the member, and casts nothing.
/// </summary>
/// <param name="From">The least; an infinity where there is none.</param>
/// <param name="To">The greatest; an infinity where there is none.</param>
/// <param name="HoldsItsEnds">Whether the ends read as it too: halfway between two floats is the one whose last binary digit is zero.</param>
internal readonly record struct SingleRange(double From, double To, bool HoldsItsEnds)
{
    /// <summary>The doubles that read as a float.</summary>
    /// <param name="value">The float, which is a number.</param>
    public static SingleRange Of(float value) => new(
        float.IsNegativeInfinity(value) ? double.NegativeInfinity : (Whole(MathF.BitDecrement(value)) + Whole(value)) / 2,
        float.IsPositiveInfinity(value) ? double.PositiveInfinity : (Whole(MathF.BitIncrement(value)) + Whole(value)) / 2,
        (BitConverter.SingleToInt32Bits(value) & 1) == 0);

    /// <summary>The filter over the member itself, or <c>null</c> when it has no such form.</summary>
    /// <param name="filter">The comparison.</param>
    /// <param name="isHeldOtherwise">Whether the store holds a member as something else than its number, which orders in its own way.</param>
    /// <param name="hasInfinities">Whether the store has infinities. In one that has none, no number is past the largest double.</param>
    public static QueryFilter? Over(ValueFilter filter, Func<ColumnValue, bool> isHeldOtherwise, bool hasInfinities) => (Rounded(filter.Left), Rounded(filter.Right)) switch
    {
        ({ } column, null) when filter.Right is ConstantValue right && !isHeldOtherwise(column) => Beside(column, filter.Operator, right.Value, hasInfinities),
        (null, { } column) when filter.Left is ConstantValue left && !isHeldOtherwise(column) => Beside(column, filter.Operator switch
        {
            ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
            ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
            ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
            ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
            var same => same,
        }, left.Value, hasInfinities),
        _ => null,
    };

    /// <summary>The double a filter casts to a float, which C# makes a double again beside one; <c>null</c> for anything else.</summary>
    private static ColumnValue? Rounded(QueryValue value)
    {
        while (value is WidenedValue { Rounds: false } kept && Bare(kept.Type) == typeof(double) && Bare(kept.Operand.Type) == typeof(float))
        {
            value = kept.Operand;
        }

        return value is WidenedValue { Rounds: true, Operand: ColumnValue column } cast && Bare(cast.Type) == typeof(float) && Bare(column.Type) == typeof(double) ? column : null;
    }

    private static Type Bare(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static QueryFilter? Beside(ColumnValue column, ComparisonOperator op, object? value, bool hasInfinities)
    {
        switch (op)
        {
            case ComparisonOperator.Equal or ComparisonOperator.NotEqual when value is null:
                // What is cast is null where the member is.
                return column.TakesNull ? new ComparisonFilter(column.Path, op, null) : new ConstantFilter(op == ComparisonOperator.NotEqual);
            case ComparisonOperator.NotEqual:
                // C# finds a null unequal to any number: what the first bound says of a null is that it holds.
                return Asked(ComparisonOperator.LessThan) is { } below && Asked(ComparisonOperator.GreaterThan) is { } above
                    ? new LogicalFilter(LogicalOperator.Or, [new NegatedOrderFilter(below), above])
                    : null;
            default:
                return Asked(op);
        }

        QueryFilter? Asked(ComparisonOperator asked) => Of(asked, value, hasInfinities,
            QueryFilter (ordered, bound) => new ComparisonFilter(column.Path, ordered, bound),
            (from, to) => new LogicalFilter(LogicalOperator.And, [from, to]));
    }

    /// <summary>What a double, cast to a float, is asked of itself; <c>null</c> for what is no number, or <c>!=</c>.</summary>
    /// <param name="op">The comparison.</param>
    /// <param name="value">The float it is compared with, or the double C# compares it with as one.</param>
    /// <param name="hasInfinities">Whether the store has infinities.</param>
    /// <param name="bound">The double compared with one end of the range.</param>
    /// <param name="both">Two such comparisons.</param>
    public static T? Of<T>(ComparisonOperator op, object? value, bool hasInfinities, Func<ComparisonOperator, double, T> bound, Func<T, T, T> both) where T : class
    {
        if (op == ComparisonOperator.Equal)
        {
            return Of(ComparisonOperator.GreaterThanOrEqual, value, hasInfinities, bound, both) is { } least
                   && Of(ComparisonOperator.LessThanOrEqual, value, hasInfinities, bound, both) is { } greatest
                ? both(least, greatest)
                : null;
        }

        // No float is a double between two of them, and each is on one side of it.
        var (nearest, number) = value switch
        {
            float single => (single, single),
            double given => ((float)given, given),
            _ => (float.NaN, double.NaN),
        };
        if (float.IsNaN(nearest))
        {
            return null;
        }

        var (from, to, holdsItsEnds) = Of(nearest);
        return op switch
        {
            ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual => nearest > number || (nearest == number && op == ComparisonOperator.GreaterThanOrEqual)
                ? Bound(holdsItsEnds ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, from)
                : Bound(holdsItsEnds ? ComparisonOperator.GreaterThan : ComparisonOperator.GreaterThanOrEqual, to),
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual => nearest < number || (nearest == number && op == ComparisonOperator.LessThanOrEqual)
                ? Bound(holdsItsEnds ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, to)
                : Bound(holdsItsEnds ? ComparisonOperator.LessThan : ComparisonOperator.LessThanOrEqual, from),
            _ => null,
        };

        T Bound(ComparisonOperator ordered, double end) => bound(ordered, hasInfinities ? end : Math.Clamp(end, double.MinValue, double.MaxValue));
    }

    /// <summary>Past the largest float comes the one it would be with a digit more.</summary>
    private static double Whole(float value) => float.IsInfinity(value) ? Math.CopySign(Math.ScaleB(1, 128), value) : value;
}
