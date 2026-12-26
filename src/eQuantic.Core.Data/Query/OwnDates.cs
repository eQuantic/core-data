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

    /// <summary>A comparison with each date of the application's in it read, or <c>null</c> when that changes none.</summary>
    /// <param name="filter">The comparison.</param>
    /// <param name="reading">What a date is beside each source of the other side.</param>
    /// <param name="alone">What a date is beside another of the application's, in a comparison that reads the row elsewhere.</param>
    public static ValueFilter? Read(ValueFilter filter, Reading reading, Func<DateTime, DateTime> alone)
    {
        List<QueryValue> sources = [.. Sources(filter.Left), .. Sources(filter.Right)];
        var readings = sources.Select(source => reading(source)).OfType<Func<DateTime, DateTime>>().Distinct().ToList();
        if (!sources.Exists(IsOwn) || readings.Count == 0 || readings is [var given] && given == AsGiven)
        {
            return null;
        }

        return readings is [var one]
            ? new ValueFilter(Read(filter.Left, one), filter.Operator, Read(filter.Right, one))
            : new ValueFilter(Beside(filter.Left, filter.Right, reading, alone), filter.Operator, Beside(filter.Right, filter.Left, reading, alone));
    }

    /// <summary>A membership test with each date of the application's in it read, or <c>null</c> when that changes none.</summary>
    /// <param name="filter">The membership test.</param>
    /// <param name="reading">What a date is beside each source of the value.</param>
    /// <param name="alone">What a date is beside another of the application's, in a comparison that reads the row elsewhere.</param>
    public static QueryFilter? Read(ValueInFilter filter, Reading reading, Func<DateTime, DateTime> alone)
    {
        // The row is asked once for a list of numbers or of texts.
        if (!Sources(filter.Value).Any())
        {
            return null;
        }

        var tests = filter.Values.Select(value => new ValueFilter(filter.Value, ComparisonOperator.Equal, new ConstantValue(value, value?.GetType() ?? typeof(object)))).ToList();
        var read = tests.Select(test => Read(test, reading, alone)).ToList();
        if (read.TrueForAll(test => test is null))
        {
            return null;
        }

        tests = [.. read.Select((test, index) => test ?? tests[index])];
        return tests.TrueForAll(test => test.Right is ConstantValue)
            ? new ValueInFilter(read.First(test => test is not null)!.Left, [.. tests.Select(test => ((ConstantValue)test.Right).Value)])
            // A choice between a day and a date reads a value of the list in one way on each side.
            : new LogicalFilter(LogicalOperator.Or, [.. tests]);
    }

    /// <summary>A date with each one of the application's in it read; a value that is no date is left as it is.</summary>
    /// <param name="value">The value.</param>
    /// <param name="read">What a date of the application's is.</param>
    public static QueryValue Read(QueryValue value, Func<DateTime, DateTime> read) => value switch
    {
        ConstantValue { Value: DateTime { Kind: not DateTimeKind.Utc } date } => new ConstantValue(read(date), value.Type),
        FunctionValue { Arguments.Count: > 0 } function when IsDate(function.Type) =>
            new FunctionValue(function.Function, [Read(function.Arguments[0], read), .. function.Arguments.Skip(1)], function.Type, function.Method, function.Constants),
        DefaultedValue defaulted => new DefaultedValue(Read(defaulted.Value, read), Read(defaulted.Other, read), defaulted.Type),
        ConditionalValue choice => new ConditionalValue(choice.Test, Read(choice.WhenTrue, read), Read(choice.Otherwise, read), choice.Type),
        _ => value,
    };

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

    /// <summary>A value as it is beside one part of another: of a choice, beside the side that is taken.</summary>
    private static QueryValue Beside(QueryValue value, QueryValue part, Reading reading, Func<DateTime, DateTime> alone)
    {
        if (!Sources(value).Any(IsOwn))
        {
            return value;
        }

        var readings = Sources(part).Select(source => reading(source) ?? alone).Distinct().ToList();
        return part switch
        {
            _ when readings.Count == 0 => Read(value, alone),
            _ when readings is [var one] => Read(value, one),
            FunctionValue moved => Beside(value, moved.Arguments[0], reading, alone),
            DefaultedValue defaulted => new ConditionalValue(new ValueFilter(defaulted.Value, ComparisonOperator.NotEqual, new ConstantValue(null, typeof(object))),
                Beside(value, defaulted.Value, reading, alone), Beside(value, defaulted.Other, reading, alone), value.Type),
            ConditionalValue choice => new ConditionalValue(choice.Test, Beside(value, choice.WhenTrue, reading, alone), Beside(value, choice.Otherwise, reading, alone), value.Type),
            _ => value,
        };
    }

    private static bool IsOwn(QueryValue source) => source is ConstantValue { Value: DateTime { Kind: not DateTimeKind.Utc } };

    private static bool IsDate(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset);
}
