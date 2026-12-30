using System.Globalization;
using System.Numerics;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     A number as one of a member's type, which alone the member's converter writes: C# widens the member to compare it with a
///     number of another type (<c>x.Stars == 5</c>, of a short), or to give it one.
/// </summary>
internal static class CosmosNumber
{
    /// <summary>
    ///     The value of a type nearest to a number, and on which side of the number it is: a whole number beside 2.5 is 2, which is
    ///     before it, and a short beside 70,000 is the greatest one.
    /// </summary>
    /// <param name="type">The type: a number's or an enum's, not a nullable one.</param>
    /// <param name="value">A number that is one, or an enum's value.</param>
    public static (object Value, int Beside) As(Type type, object value)
    {
        if (type.IsEnum)
        {
            var (number, side) = As(Enum.GetUnderlyingType(type), value);
            return (Enum.ToObject(type, number), side);
        }

        value = value is Enum label ? Convert.ChangeType(label, Enum.GetUnderlyingType(label.GetType()), CultureInfo.InvariantCulture) : value;
        if (Real(value) is not { } real)
        {
            return ValueInterpreter.Integral(type) ? Whole(type, new BigInteger(decimal.Floor(Exact(value))), decimal.Floor(Exact(value)) != Exact(value)) : (Changed(value, type), 0);
        }

        if (ValueInterpreter.Integral(type))
        {
            var (least, most) = Limits(type);
            return Whole(type, double.IsInfinity(real) ? real < 0 ? least - 1 : most + 1 : new BigInteger(Math.Floor(real)), Math.Floor(real) != real);
        }

        // Past the greatest one, which a decimal cannot be and a document holds no infinity for.
        if (double.IsInfinity(real) || (type == typeof(decimal) && Math.Abs(real) >= (double)decimal.MaxValue) || (type == typeof(float) && float.IsInfinity((float)real)))
        {
            return (type.GetField(real < 0 ? nameof(int.MinValue) : nameof(int.MaxValue))!.GetValue(null)!, real < 0 ? 1 : -1);
        }

        var near = Changed(value, type);
        return (near, Real(Changed(near, typeof(double)))!.Value.CompareTo(real));
    }

    /// <summary>
    ///     Whether more than one whole number of a type is equal to a floating one: C# compares them as floating ones, which are
    ///     farther than one apart from 2<sup>53</sup> on, and a float's from 2<sup>24</sup>.
    /// </summary>
    public static bool IsSeveral(Type type, object value) =>
        (type.IsEnum ? Enum.GetUnderlyingType(type) : type) is var whole && ValueInterpreter.Integral(whole) && Real(value) is { } real
        && Math.Abs(real) >= (value is float ? 1L << 24 : 1L << 53) && Limits(whole) is var (least, most) && real >= (double)least && real <= (double)most;

    /// <summary>Whether a value is no number.</summary>
    public static bool IsNaN(object? value) => value is double.NaN or float.NaN;

    private static (object Value, int Beside) Whole(Type type, BigInteger floor, bool hasFraction)
    {
        var (least, most) = Limits(type);
        var nearest = BigInteger.Clamp(floor, least, most);
        return (Changed((decimal)nearest, type), nearest != floor ? nearest.CompareTo(floor) : hasFraction ? -1 : 0);
    }

    private static (BigInteger Least, BigInteger Most) Limits(Type type) => (Limit(type, nameof(int.MinValue)), Limit(type, nameof(int.MaxValue)));

    private static BigInteger Limit(Type type, string name) => new(Exact(type.GetField(name)!.GetValue(null)!));

    private static double? Real(object value) => value is double or float ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : null;

    private static decimal Exact(object value) => Convert.ToDecimal(value, CultureInfo.InvariantCulture);

    private static object Changed(object value, Type type) => Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
}
