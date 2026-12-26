using System;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A date a filter computes from a member and compares with a constant, asked of the member itself: <c>x.PlacedAt.Year ==
///     2026</c> is a range of <c>x.PlacedAt</c>, and <c>x.PlacedAt.AddDays(10) &gt; since</c> is <c>x.PlacedAt &gt; since</c>
///     less ten days. The store reads the range off an index of the member, where a function of it has none, and Cassandra,
///     which computes nothing in a <c>WHERE</c>, can run it.
/// </summary>
internal static class DateRanges
{
    /// <summary>The filter over the member itself, or <c>null</c> when it has no such form.</summary>
    /// <param name="filter">The comparison.</param>
    /// <param name="keepsOffsets">
    ///     Whether the store keeps a <see cref="DateTimeOffset" /> at the offset it was written with, whose year and day are then
    ///     no range of instants.
    /// </param>
    public static QueryFilter? Over(ValueFilter filter, bool keepsOffsets) =>
        filter.Right is ConstantValue right ? Over(filter.Left, filter.Operator, right.Value, keepsOffsets)
        : filter.Left is ConstantValue left ? Over(filter.Right, Flip(filter.Operator), left.Value, keepsOffsets)
        : null;

    private static QueryFilter? Over(QueryValue computed, ComparisonOperator op, object? value, bool keepsOffsets)
    {
        if (computed is not FunctionValue { Arguments: [var date, ..] } function || (keepsOffsets && Dated(date) == typeof(DateTimeOffset) && function.Function != ValueFunction.AddTicks))
        {
            return null;
        }

        switch (function.Function)
        {
            case ValueFunction.Year when value is int year and >= 1 and < 9999:
                return Between(date, op, Start(year), Start(year + 1));
            case ValueFunction.Date when value is DateTime day && day.TimeOfDay == TimeSpan.Zero && day < DateTime.MaxValue.Date:
                var start = DateTime.SpecifyKind(day, DateTimeKind.Utc);
                return Between(date, op, start, start.AddDays(1));
            case ValueFunction.AddTicks:
                return value switch
                {
                    DateTime moment => Bound(function, op, moment),
                    DateTimeOffset moment => Bound(function, op, moment),
                    _ => null,
                };
            default:
                return null;
        }

        static DateTime Start(int year) => new(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>A date compared with a span of time, by where it starts and where the next one does.</summary>
    private static QueryFilter? Between(QueryValue date, ComparisonOperator op, DateTime start, DateTime next)
    {
        switch (op)
        {
            case ComparisonOperator.Equal:
                return Of(date, ComparisonOperator.GreaterThanOrEqual, start) is { } from && Of(date, ComparisonOperator.LessThan, next) is { } until
                    ? new LogicalFilter(LogicalOperator.And, [from, until])
                    : null;
            case ComparisonOperator.NotEqual:
                // C# finds a null unequal to any year: what the first bound says of a null is that it holds.
                return Of(date, ComparisonOperator.LessThan, start) is { } before && Of(date, ComparisonOperator.GreaterThanOrEqual, next) is { } after
                    ? new LogicalFilter(LogicalOperator.Or, [new NegatedOrderFilter(before), after])
                    : null;
            case ComparisonOperator.GreaterThan:
                return Of(date, ComparisonOperator.GreaterThanOrEqual, next);
            case ComparisonOperator.LessThanOrEqual:
                return Of(date, ComparisonOperator.LessThan, next);
            default:
                return Of(date, op, start);
        }

        static QueryFilter? Of(QueryValue date, ComparisonOperator op, DateTime bound) => Dated(date) == typeof(DateTimeOffset)
            ? Bound(date, op, new DateTimeOffset(bound, TimeSpan.Zero))
            : Bound(date, op, bound);
    }

    /// <summary>The bound asked of the member, moved back by what moves the member; <c>null</c> when it is not a member moved by known spans.</summary>
    private static ComparisonFilter? Bound(QueryValue date, ComparisonOperator op, object bound)
    {
        while (date is FunctionValue { Function: ValueFunction.AddTicks, Arguments: [var moved, ConstantValue { Value: long ticks }] })
        {
            try
            {
                // Each as an object: a choice between the two is a DateTimeOffset, which a DateTime becomes in the machine's zone.
                bound = bound is DateTimeOffset moment ? (object)moment.AddTicks(-ticks) : ((DateTime)bound).AddTicks(-ticks);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Beyond the dates C# has: the store computes it.
                return null;
            }

            date = moved;
        }

        return date is ColumnValue member ? new ComparisonFilter(member.Path, op, bound) : null;
    }

    private static Type Dated(QueryValue date) => Nullable.GetUnderlyingType(date.Type) ?? date.Type;

    private static ComparisonOperator Flip(ComparisonOperator op) => op switch
    {
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        _ => op,
    };
}
