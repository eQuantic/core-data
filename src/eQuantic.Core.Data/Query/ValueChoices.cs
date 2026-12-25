using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A comparison with a choice (<c>??</c>, <c>?:</c>) as the comparisons of its sides: <c>(x.Grade ?? Grade.High) &gt;=
///     Grade.Mid</c> is <c>x.Grade != null &amp;&amp; x.Grade &gt;= Grade.Mid || x.Grade == null</c>. A store that holds a member
///     in another form (an enum as its label) compares it as the column it is, and has no value of it to choose.
/// </summary>
internal static class ValueChoices
{
    /// <summary>The comparisons of each side, or <c>null</c> when no side of a choice is held in another form.</summary>
    /// <param name="filter">The comparison.</param>
    /// <param name="heldOtherwise">Whether the store holds a member in another form than the value it reads as.</param>
    /// <param name="holdsForNull">Whether an ordered comparison with a null holds, as the negation of one does.</param>
    public static QueryFilter? Apart(ValueFilter filter, Func<ColumnValue, bool> heldOtherwise, bool holdsForNull) =>
        IsChoice(filter.Left) && Reads(filter.Left, heldOtherwise) || IsChoice(filter.Right) && Reads(filter.Right, heldOtherwise)
            ? Compare(filter.Left, filter.Operator, filter.Right, heldOtherwise, holdsForNull)
            : null;

    /// <summary>The tests of each value of a list, or <c>null</c> when no side of a choice is held in another form.</summary>
    /// <param name="filter">The membership test.</param>
    /// <param name="heldOtherwise">Whether the store holds a member in another form than the value it reads as.</param>
    public static QueryFilter? Apart(ValueInFilter filter, Func<ColumnValue, bool> heldOtherwise)
    {
        if (!IsChoice(filter.Value) || !Reads(filter.Value, heldOtherwise))
        {
            return null;
        }

        var tests = filter.Values.Select(value => Compare(filter.Value, ComparisonOperator.Equal,
            new ConstantValue(value, value?.GetType() ?? typeof(object)), heldOtherwise, holdsForNull: false)).ToList();
        return tests.Count == 0 ? new ConstantFilter(false) : new LogicalFilter(LogicalOperator.Or, tests);
    }

    private static bool IsChoice(QueryValue value) => Narrow(value) is ConditionalValue or DefaultedValue;

    /// <summary>The value under the widening C# compares it through (a short as an int).</summary>
    private static QueryValue Narrow(QueryValue value) => value is WidenedValue widened ? Narrow(widened.Operand) : value;

    private static bool Reads(QueryValue value, Func<ColumnValue, bool> heldOtherwise) => value switch
    {
        ColumnValue column => heldOtherwise(column),
        WidenedValue widened => Reads(widened.Operand, heldOtherwise),
        ConditionalValue conditional => Reads(conditional.WhenTrue, heldOtherwise) || Reads(conditional.Otherwise, heldOtherwise),
        DefaultedValue defaulted => Reads(defaulted.Value, heldOtherwise) || Reads(defaulted.Other, heldOtherwise),
        _ => false,
    };

    private static QueryFilter Compare(QueryValue left, ComparisonOperator op, QueryValue right, Func<ColumnValue, bool> heldOtherwise, bool holdsForNull)
    {
        switch (Narrow(left))
        {
            case ConditionalValue conditional:
                return Either(conditional.Test, new LogicalFilter(LogicalOperator.Not, [conditional.Test]), Of(conditional.WhenTrue), Of(conditional.Otherwise));
            case DefaultedValue defaulted:
                return Either(Null(defaulted.Value, ComparisonOperator.NotEqual), Null(defaulted.Value, ComparisonOperator.Equal), Of(defaulted.Value), Of(defaulted.Other));
            case ConstantValue known when Narrow(right) is ConstantValue other:
                return new ConstantFilter(Holds(known.Value, op, other.Value, holdsForNull));
            case ColumnValue column when Narrow(right) is ConstantValue bound && heldOtherwise(column):
                return bound.Value is null && EnumOrder.IsOrdered(op) ? new ConstantFilter(holdsForNull) : Negated(new ComparisonFilter(column.Path, op, bound.Value));
        }

        return IsChoice(right) || (Narrow(left) is ConstantValue && Narrow(right) is ColumnValue)
            ? Compare(right, Flipped(op), left, heldOtherwise, holdsForNull)
            : Negated(new ValueFilter(left, op, right));

        QueryFilter Of(QueryValue side) =>
            Compare(left is WidenedValue widened ? new WidenedValue(side, widened.Type) : side, op, right, heldOtherwise, holdsForNull);

        QueryFilter Null(QueryValue value, ComparisonOperator test) =>
            Compare(value, test, new ConstantValue(null, typeof(object)), heldOtherwise, holdsForNull: false);

        QueryFilter Negated(QueryFilter comparison) => holdsForNull && EnumOrder.IsOrdered(op) ? new NegatedOrderFilter(comparison) : comparison;

        static QueryFilter Either(QueryFilter test, QueryFilter otherwise, QueryFilter whenTrue, QueryFilter whenFalse) =>
            new LogicalFilter(LogicalOperator.Or,
                [new LogicalFilter(LogicalOperator.And, [test, whenTrue]), new LogicalFilter(LogicalOperator.And, [otherwise, whenFalse])]);
    }

    private static bool Holds(object? left, ComparisonOperator op, object? right, bool holdsForNull)
    {
        if (left is null || right is null)
        {
            return op switch
            {
                ComparisonOperator.Equal => left is null && right is null,
                ComparisonOperator.NotEqual => left is not null || right is not null,
                _ => holdsForNull,
            };
        }

        // C# hands an enum over as its number, and compares two numbers in the wider type.
        if (left.GetType() != right.GetType() && left is IConvertible and not string && right is IConvertible and not string)
        {
            var wider = left is double or float || right is double or float ? typeof(double) : typeof(decimal);
            (left, right) = (Convert.ChangeType(left, wider, CultureInfo.InvariantCulture), Convert.ChangeType(right, wider, CultureInfo.InvariantCulture));
        }

        return op switch
        {
            ComparisonOperator.Equal => left.Equals(right),
            ComparisonOperator.NotEqual => !left.Equals(right),
            _ when left is not IComparable => throw new NotSupportedException($"Two values of the type '{left.GetType().Name}' have no order."),
            ComparisonOperator.GreaterThan => ((IComparable)left).CompareTo(right) > 0,
            ComparisonOperator.GreaterThanOrEqual => ((IComparable)left).CompareTo(right) >= 0,
            ComparisonOperator.LessThan => ((IComparable)left).CompareTo(right) < 0,
            _ => ((IComparable)left).CompareTo(right) <= 0,
        };
    }

    private static ComparisonOperator Flipped(ComparisonOperator op) => op switch
    {
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        _ => op,
    };
}
