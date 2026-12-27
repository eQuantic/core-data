using System.Globalization;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>Values of a type in ascending order, which a form that does not sort as the type does gets out of order.</summary>
internal static class CosmosSamples
{
    // A month before its year, a number that is not padded, an hour of twelve, a fraction that is left out when it is none, a
    // negative number: each puts one of these after the next.
    private static readonly DateTime[] Dates =
    [
        Date("1969-12-31T23:59:59"), Date("2001-02-03T04:05:06"), Date("2001-02-03T04:05:06.05"), Date("2001-02-03T04:05:06.5"), Date("2001-02-03T04:05:07"),
        Date("2001-02-03T10:00:00"), Date("2001-02-03T13:00:00"), Date("2001-02-10T01:00:00"), Date("2001-10-01T00:00:00"), Date("2001-12-31T00:00:00"),
        Date("2002-01-01T00:00:00"), Date("2010-06-15T12:30:00"),
    ];

    private static readonly double[] Hours = [-26, -2, -1, 0, 0.0004, 4, 10, 23, 24, 48, 240, 2400];

    private static readonly int[] Whole = [-20, -3, 0, 2, 10, 99, 100];

    /// <summary>The values, or none for a type nothing is known of.</summary>
    /// <param name="type">The type, not a nullable one.</param>
    public static IReadOnlyList<object> Ascending(Type type) =>
        type == typeof(DateTime) ? [DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), .. Dates.Cast<object>()]
        // Each a little after the one before it, and written west of it or east.
        : type == typeof(DateTimeOffset) ? [DateTimeOffset.MinValue, .. Dates.SelectMany(date => new object[] { Moment(date, 0, 5), Moment(date, 1, -5), Moment(date, 2, 0) })]
        : type == typeof(DateOnly) ? [DateOnly.MinValue, .. Dates.Select(DateOnly.FromDateTime).Distinct().Cast<object>()]
        : type == typeof(TimeOnly) ? [.. Dates[1..7].Select(date => (object)TimeOnly.FromDateTime(date))]
        : type == typeof(TimeSpan) ? [.. Hours.Select(hours => (object)TimeSpan.FromHours(hours))]
        : ValueInterpreter.IsNumber(type) ? Numbers(type)
        : [];

    /// <summary>Numbers of a type, a fraction among them where it has any.</summary>
    /// <param name="type">The type, not a nullable one.</param>
    public static IReadOnlyList<object> Numbers(Type type) =>
        [.. Whole.Where(number => number >= 0 || IsSigned(type)).Select(number => ValueInterpreter.Integral(type) || number != 2 ? number : 2.5)
            .Select(number => Convert.ChangeType(number, type, CultureInfo.InvariantCulture))];

    private static bool IsSigned(Type type) => type != typeof(byte) && type != typeof(ushort) && type != typeof(uint) && type != typeof(ulong);

    private static DateTime Date(string text) => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static DateTimeOffset Moment(DateTime date, int milliseconds, int offset) =>
        new DateTimeOffset(date).AddMilliseconds(milliseconds).ToOffset(TimeSpan.FromHours(offset));
}
