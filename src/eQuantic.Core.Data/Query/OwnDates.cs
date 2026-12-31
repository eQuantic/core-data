using System;
using System.Collections.Generic;
using System.Linq;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     The dates of the application's in what a store computes, each read as what it is beside the date it is compared with. A
///     day (<c>x.PlacedAt.Date</c>, or a date moved from one) is read off a calendar and is no moment, so a date beside it is its
///     clock; beside a member it is what that member is compared with, which the store and the member's own declaration say.
/// </summary>
internal static class OwnDates
{
    /// <summary>What a date is beside another; <c>null</c> where that one has no say in it, as a constant has none.</summary>
    /// <param name="source">What the other date is computed from: a member, a constant or a day.</param>
    public delegate Func<DateTime, DateTime>? Reading(QueryValue source);

    /// <summary>A date as the application gave it.</summary>
    public static readonly Func<DateTime, DateTime> AsGiven = date => date;

    /// <summary>A date's clock, which no store moves to another zone.</summary>
    public static readonly Func<DateTime, DateTime> Clock = date => DateTime.SpecifyKind(date, DateTimeKind.Utc);

    /// <summary>The moment a date is; one of no kind is in UTC already.</summary>
    public static readonly Func<DateTime, DateTime> Moment = date => date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : Clock(date);

    /// <summary>
    ///     A date's clock with no kind, for a store that compares clocks: a driver may refuse a date of another kind than the one a
    ///     connection says its dates are of, and a clock is of none.
    /// </summary>
    public static readonly Func<DateTime, DateTime> BareClock = date => DateTime.SpecifyKind(date, DateTimeKind.Unspecified);

    /// <summary>The clock in UTC of the moment a date is, with no kind.</summary>
    public static readonly Func<DateTime, DateTime> BareMoment = date => BareClock(Moment(date));

    /// <summary>
    ///     A comparison with each date of the application's in it read, or <c>null</c> when that changes none. Where a date is one
    ///     thing beside one side of a choice and another beside the other, each side is compared apart.
    /// </summary>
    /// <param name="filter">The comparison.</param>
    /// <param name="reading">What a date is beside each source of the other side.</param>
    /// <param name="alone">What a date is beside another of the application's.</param>
    /// <param name="heldOtherwise">Whether the store holds a member in another form than the date it reads as.</param>
    /// <param name="holdsForNull">Whether an ordered comparison with a null holds, as the negation of one does.</param>
    public static QueryFilter? Read(ValueFilter filter, Reading reading, Func<DateTime, DateTime> alone, Func<ColumnValue, bool> heldOtherwise, bool holdsForNull)
    {
        if (!Any(filter.Left) && !Any(filter.Right))
        {
            return null;
        }

        if (One(filter.Left, filter.Right) is not { } ofLeft || One(filter.Right, filter.Left) is not { } ofRight)
        {
            return ValueChoices.Compare(Outward(filter.Left), filter.Operator, Outward(filter.Right), heldOtherwise, holdsForNull,
                (left, right) => (Read(left, One(left, right)!), Read(right, One(right, left)!)));
        }

        var (left, right) = (Read(filter.Left, ofLeft), Read(filter.Right, ofRight));
        return left == filter.Left && right == filter.Right ? null : new ValueFilter(left, filter.Operator, right);

        Func<DateTime, DateTime>? One(QueryValue value, QueryValue other) => OwnDates.One(Dates(value), Sources(other).Select(source => reading(source) ?? alone));
    }

    /// <summary>A membership test with each date of the application's in it read, or <c>null</c> when that changes none.</summary>
    /// <param name="filter">The membership test.</param>
    /// <param name="reading">What a date is beside each source of the value.</param>
    /// <param name="alone">What a date is beside another of the application's.</param>
    /// <param name="heldOtherwise">Whether the store holds a member in another form than the date it reads as.</param>
    public static QueryFilter? Read(ValueInFilter filter, Reading reading, Func<DateTime, DateTime> alone, Func<ColumnValue, bool> heldOtherwise)
    {
        var own = filter.Values.OfType<DateTime>().ToList();
        if (own.Count == 0 && !Any(filter.Value))
        {
            return null;
        }

        if (One(filter.Value) is not { } one)
        {
            return ValueChoices.Each(Outward(filter.Value), heldOtherwise, side =>
            {
                var values = List(One(side)!);
                return Read(side, alone) switch
                {
                    ConstantValue known => new ConstantFilter(values.Any(value => ValueChoices.Holds(known.Value, ComparisonOperator.Equal, value, holdsForNull: false))),
                    ColumnValue column when heldOtherwise(column) => new InFilter(column.Path, values),
                    var read => new ValueInFilter(read, values),
                };
            });
        }

        var tested = Read(filter.Value, alone);
        return tested == filter.Value && own.TrueForAll(date => IsAs(date, one(date))) ? null : new ValueInFilter(tested, List(one));

        Func<DateTime, DateTime>? One(QueryValue value) => OwnDates.One(own, Sources(value).Select(source => reading(source) ?? alone));

        List<object?> List(Func<DateTime, DateTime> read) => [.. filter.Values.Select(value => value is DateTime date ? read(date) : value)];
    }

    /// <summary>
    ///     A date a row is ordered by, with each of the application's in it read as what it is beside the ones it stands in for:
    ///     <c>x.ShippedAt ?? now</c>.
    /// </summary>
    /// <param name="value">The value; one that is no date is itself.</param>
    /// <param name="reading">What a date is beside each source of the value.</param>
    /// <param name="alone">What a date is beside another of the application's.</param>
    /// <exception cref="NotSupportedException">A date is one thing beside one source and another beside another.</exception>
    public static QueryValue Ordered(QueryValue value, Reading reading, Func<DateTime, DateTime> alone)
    {
        if (!Any(value))
        {
            return value;
        }

        var beside = Sources(value).Select(source => reading(source)).OfType<Func<DateTime, DateTime>>().ToList();
        return Read(value, One(Dates(value), beside.Count > 0 ? beside : [alone])
                           ?? throw new NotSupportedException("a date of the application's stands in for dates this database keeps in two ways"));
    }

    /// <summary>
    ///     A function with the dates of the application's it reads a part of (the year, the hour, the day) read off their own clock.
    /// </summary>
    /// <param name="function">The function.</param>
    /// <param name="clock">How the store takes a clock.</param>
    public static FunctionValue OnItsClock(FunctionValue function, Func<DateTime, DateTime> clock) =>
        function is { Function: not ValueFunction.Named, Arguments: [var date, ..] } && IsDate(date.Type) && (!IsDate(function.Type) || IsDay(function))
            ? Of(function, Read(date, clock))
            : function;

    /// <summary>What a date is computed from: the members, the constants and the days, under what moves them and chooses between them.</summary>
    /// <param name="value">The value; one that is no date has no such parts.</param>
    public static IEnumerable<QueryValue> Sources(QueryValue value) => !IsDate(value.Type) ? [] : value switch
    {
        FunctionValue { Function: not ValueFunction.Date, Arguments: [var date, ..] } => Sources(date),
        DefaultedValue defaulted => Sources(defaulted.Value).Concat(Sources(defaulted.Other)),
        ConditionalValue choice => Sources(choice.WhenTrue).Concat(Sources(choice.Otherwise)),
        _ => [value],
    };

    /// <summary>Whether a source of a date is the day of another.</summary>
    /// <param name="source">The source.</param>
    public static bool IsDay(QueryValue source) => source is FunctionValue { Function: ValueFunction.Date };

    /// <summary>The one reading of some dates, or <c>null</c> when they are one thing beside one source and another beside another.</summary>
    private static Func<DateTime, DateTime>? One(IReadOnlyList<DateTime> dates, IEnumerable<Func<DateTime, DateTime>> readings)
    {
        var all = readings.Distinct().ToList();
        return dates.Count == 0 || all.Count == 0 || all.Contains(AsGiven) && Alike(AsGiven) ? AsGiven : Alike(all[0]) ? all[0] : null;

        bool Alike(Func<DateTime, DateTime> one) => dates.All(date => all.TrueForAll(each => each(date) == one(date)));
    }

    /// <summary>A value with each date of the application's in it read: itself when that changes none.</summary>
    /// <param name="value">The value.</param>
    /// <param name="read">What a date of the application's is.</param>
    public static QueryValue Read(QueryValue value, Func<DateTime, DateTime> read)
    {
        if (Dates(value).TrueForAll(date => IsAs(date, read(date))))
        {
            return value;
        }

        return value switch
        {
            ConstantValue { Value: DateTime date } => new ConstantValue(read(date), value.Type),
            FunctionValue moved => Of(moved, Read(moved.Arguments[0], read)),
            DefaultedValue defaulted => new DefaultedValue(Read(defaulted.Value, read), Read(defaulted.Other, read), defaulted.Type),
            ConditionalValue choice => new ConditionalValue(choice.Test, Read(choice.WhenTrue, read), Read(choice.Otherwise, read), choice.Type),
            _ => value,
        };
    }

    /// <summary>A date with its choices outside of what moves it: <c>(x.At ?? now).AddHours(1)</c> is a choice between two dates moved.</summary>
    private static QueryValue Outward(QueryValue value) => !IsDate(value.Type) ? value : value switch
    {
        FunctionValue { Function: not ValueFunction.Date, Arguments: [var date, ..] } moved => Outward(date) switch
        {
            DefaultedValue defaulted => new ConditionalValue(new ValueFilter(defaulted.Value, ComparisonOperator.NotEqual, new ConstantValue(null, typeof(object))),
                Outward(Of(moved, defaulted.Value)), Outward(Of(moved, defaulted.Other)), moved.Type),
            ConditionalValue choice => new ConditionalValue(choice.Test, Outward(Of(moved, choice.WhenTrue)), Outward(Of(moved, choice.Otherwise)), moved.Type),
            _ => value,
        },
        DefaultedValue defaulted => new DefaultedValue(Outward(defaulted.Value), Outward(defaulted.Other), defaulted.Type),
        ConditionalValue choice => new ConditionalValue(choice.Test, Outward(choice.WhenTrue), Outward(choice.Otherwise), choice.Type),
        _ => value,
    };

    private static FunctionValue Of(FunctionValue function, QueryValue date) => date == function.Arguments[0]
        ? function
        : new FunctionValue(function.Function, [date, .. function.Arguments.Skip(1)], function.Type, function.Method, function.Constants);

    /// <summary>The dates of the application's a value may be, or be moved from.</summary>
    private static List<DateTime> Dates(QueryValue value) => [.. Sources(value).OfType<ConstantValue>().Select(source => source.Value).OfType<DateTime>()];

    private static bool IsAs(DateTime date, DateTime read) => date == read && date.Kind == read.Kind;

    private static bool Any(QueryValue value) => Dates(value).Count > 0;

    private static bool IsDate(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset);
}
