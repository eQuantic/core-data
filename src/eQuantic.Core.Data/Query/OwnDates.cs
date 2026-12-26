using System;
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

    /// <summary>Whether a date is computed from one, or is one, that meets a condition.</summary>
    /// <param name="value">The value.</param>
    /// <param name="condition">The condition.</param>
    public static bool Any(QueryValue value, Func<QueryValue, bool> condition) => IsDate(value.Type) && (condition(value) || value switch
    {
        FunctionValue { Arguments: [var date, ..] } => Any(date, condition),
        DefaultedValue defaulted => Any(defaulted.Value, condition) || Any(defaulted.Other, condition),
        ConditionalValue choice => Any(choice.WhenTrue, condition) || Any(choice.Otherwise, condition),
        _ => false,
    });

    /// <summary>
    ///     Whether a date is the day of another, or moved from it. A day is read off a calendar and is no moment, so what is
    ///     compared with it is compared by its clock, as C# compares any two dates.
    /// </summary>
    /// <param name="value">The value.</param>
    public static bool IsDay(QueryValue value) => Any(value, each => each is FunctionValue { Function: ValueFunction.Date });

    /// <summary>A date's clock, which no store moves to another zone.</summary>
    /// <param name="date">The date.</param>
    public static DateTime Clock(DateTime date) => DateTime.SpecifyKind(date, DateTimeKind.Utc);

    private static bool IsDate(Type type) => type == typeof(DateTime) || type == typeof(DateTimeOffset);
}
