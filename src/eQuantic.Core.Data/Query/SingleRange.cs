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
        switch (value)
        {
            case float single when !float.IsNaN(single):
                return Over(column, op, single, hasInfinities);
            case double number when !double.IsNaN(number):
                // No float is a double between two of them, and each is on one side of it.
                var nearest = (float)number;
                return nearest == number ? Over(column, op, nearest, hasInfinities) : op switch
                {
                    ComparisonOperator.Equal => new ConstantFilter(false),
                    ComparisonOperator.NotEqual => new ConstantFilter(true),
                    ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual =>
                        Over(column, nearest > number ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, nearest, hasInfinities),
                    _ => Over(column, nearest < number ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, nearest, hasInfinities),
                };
            default:
                return null;
        }
    }

    private static QueryFilter Over(ColumnValue column, ComparisonOperator op, float value, bool hasInfinities)
    {
        var (from, to, holdsItsEnds) = Of(value);
        return op switch
        {
            ComparisonOperator.Equal when double.IsInfinity(from) => AtMost(),
            ComparisonOperator.Equal when double.IsInfinity(to) => AtLeast(),
            ComparisonOperator.Equal => new LogicalFilter(LogicalOperator.And, [AtLeast(), AtMost()]),
            // C# finds a null unequal to any number: what the first bound says of a null is that it holds.
            ComparisonOperator.NotEqual when double.IsInfinity(from) => new NegatedOrderFilter(Above()),
            ComparisonOperator.NotEqual when double.IsInfinity(to) => new NegatedOrderFilter(Below()),
            ComparisonOperator.NotEqual => new LogicalFilter(LogicalOperator.Or, [new NegatedOrderFilter(Below()), Above()]),
            ComparisonOperator.GreaterThan => Above(),
            ComparisonOperator.GreaterThanOrEqual => AtLeast(),
            ComparisonOperator.LessThan => Below(),
            _ => AtMost(),
        };

        ComparisonFilter AtLeast() => Bound(holdsItsEnds ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan, from);

        ComparisonFilter AtMost() => Bound(holdsItsEnds ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan, to);

        ComparisonFilter Above() => Bound(holdsItsEnds ? ComparisonOperator.GreaterThan : ComparisonOperator.GreaterThanOrEqual, to);

        ComparisonFilter Below() => Bound(holdsItsEnds ? ComparisonOperator.LessThan : ComparisonOperator.LessThanOrEqual, from);

        ComparisonFilter Bound(ComparisonOperator ordered, double bound) =>
            new(column.Path, ordered, hasInfinities ? bound : Math.Clamp(bound, double.MinValue, double.MaxValue));
    }

    /// <summary>Past the largest float comes the one it would be with a digit more.</summary>
    private static double Whole(float value) => float.IsInfinity(value) ? Math.CopySign(Math.ScaleB(1, 128), value) : value;
}
