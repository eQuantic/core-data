using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>What a value the store computes with a function needs of the dialect that writes it.</summary>
/// <param name="value">The function and its arguments.</param>
/// <param name="render">Renders an argument.</param>
/// <param name="bind">Binds a value of the dialect's own, and answers its marker.</param>
/// <param name="collation">The collation of the text the function is of, or <c>null</c> for the database's.</param>
internal sealed class SqlFunction(FunctionValue value, Func<QueryValue, string> render, Func<object?, string> bind, string? collation)
{
    /// <summary>All that is white space to C# (<see cref="char.IsWhiteSpace(char)" />), which <c>string.Trim()</c> takes off.</summary>
    public static readonly string WhiteSpace =
        new(Enumerable.Range(0, char.MaxValue + 1).Select(code => (char)code).Where(char.IsWhiteSpace).ToArray());

    private readonly string?[] _arguments = new string?[value.Arguments.Count];

    /// <summary>The function.</summary>
    public ValueFunction Function => value.Function;

    /// <summary>How many arguments it has.</summary>
    public int Count => _arguments.Length;

    /// <summary>The collation of the text the function is of, or <c>null</c> for the database's.</summary>
    public string? Collation => collation;

    /// <summary>An argument as SQL, rendered once however many times the dialect writes it.</summary>
    /// <param name="index">Its position.</param>
    public string this[int index] => _arguments[index] ??= render(value.Arguments[index]);

    /// <summary>An argument.</summary>
    /// <param name="index">Its position.</param>
    public QueryValue Argument(int index) => value.Arguments[index];

    /// <summary>A whole number known beforehand, or <c>null</c> when the store computes it.</summary>
    /// <param name="index">Its position.</param>
    public long? Known(int index) => value.Arguments[index] is ConstantValue { Value: { } known } && ValueInterpreter.Integral(known.GetType())
        ? Convert.ToInt64(known, System.Globalization.CultureInfo.InvariantCulture)
        : null;

    /// <summary>The digits after the point a rounding keeps.</summary>
    public int Digits => Count > 1 ? (int)Known(1)! : 0;

    /// <summary>Whether the first argument is a <c>double</c> or a <c>float</c>.</summary>
    public bool Floating => IsFloating(value.Arguments[0].Type);

    /// <summary>Whether a type is a <c>double</c> or a <c>float</c>.</summary>
    public static bool IsFloating(Type type) => (Nullable.GetUnderlyingType(type) ?? type) is var number && (number == typeof(double) || number == typeof(float));

    /// <summary>Renders a part of an argument.</summary>
    /// <param name="part">The part.</param>
    public string Render(QueryValue part) => render(part);

    /// <summary>Binds a value of the dialect's own.</summary>
    /// <param name="own">The value.</param>
    public string Bind(object? own) => bind(own);
}
