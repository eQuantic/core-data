using System;
using System.Collections.Generic;
using System.Linq;

namespace eQuantic.Core.Data.Query;

/// <summary>The dates of the application's in a value a store computes, and what they are beside the dates of the row.</summary>
internal static class OwnDates
{
    /// <summary>A date with each one of the application's in it read some other way.</summary>
    /// <param name="value">The value; one that is no date is left as it is.</param>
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

    /// <summary>Whether a date is computed from one, or is one, that meets a condition.</summary>
    /// <param name="value">The value.</param>
    /// <param name="condition">The condition.</param>
    public static bool Any(QueryValue value, Func<QueryValue, bool> condition) => Sources(value).Any(condition);

    /// <summary>
    ///     Two values to compare, with each date of the application's in them read as what it is beside. A day (<c>x.PlacedAt.Date</c>,
    ///     or a date moved from one) is read off a calendar and is no moment, so what is compared with it is compared by its clock,
    ///     as C# compares any two dates; beside any other date, what it is belongs to the store.
    /// </summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    public static (QueryValue Left, QueryValue Right) Beside(QueryValue left, QueryValue right)
    {
        List<QueryValue> sources = [.. Sources(left), .. Sources(right)];
        if (!sources.Exists(IsDay) || !sources.Exists(IsOwn))
        {
            return (left, right);
        }

        return sources.TrueForAll(source => IsDay(source) || source is ConstantValue)
            ? (Read(left, Clock), Read(right, Clock))
            : (As(left, right), As(right, left));
    }

    /// <summary>Whether a date is the day of another, or may be one.</summary>
    /// <param name="value">The value.</param>
    public static bool HasDay(QueryValue value) => Any(value, IsDay);

    /// <summary>A date's clock, which no store moves to another zone.</summary>
    /// <param name="date">The date.</param>
    public static DateTime Clock(DateTime date) => DateTime.SpecifyKind(date, DateTimeKind.Utc);

    /// <summary>A value as it is beside one part of another: a choice between a day and a date is asked for the side it takes.</summary>
    private static QueryValue As(QueryValue value, QueryValue part)
    {
        if (!Any(value, IsOwn))
        {
            return value;
        }

        return part switch
        {
            _ when IsDay(part) => Read(value, Clock),
            _ when !HasDay(part) => value,
            FunctionValue moved => As(value, moved.Arguments[0]),
            DefaultedValue defaulted => new ConditionalValue(new ValueFilter(defaulted.Value, ComparisonOperator.NotEqual, new ConstantValue(null, typeof(object))),
                As(value, defaulted.Value), As(value, defaulted.Other), value.Type),
            ConditionalValue choice => new ConditionalValue(choice.Test, As(value, choice.WhenTrue), As(value, choice.Otherwise), value.Type),
            _ => value,
        };
    }

    private static bool IsDay(QueryValue source) => source is FunctionValue { Function: ValueFunction.Date };

    private static bool IsOwn(QueryValue source) => source is ConstantValue { Value: DateTime { Kind: not DateTimeKind.Utc } };

    private static bool IsDate(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset);
}
