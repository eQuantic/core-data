using System;
using System.Collections.Generic;
using System.Linq;

namespace eQuantic.Core.Data.Query;

/// <summary>A value a store computes per row: a column, a constant, or what is computed from them.</summary>
/// <param name="type">The type C# computes it in.</param>
internal abstract class QueryValue(Type type)
{
    /// <summary>The type C# computes it in, without its nullability.</summary>
    public Type Type { get; } = Nullable.GetUnderlyingType(type) ?? type;
}

/// <summary>A mapped member of the row.</summary>
/// <param name="path">The member path.</param>
/// <param name="type">The member's type.</param>
internal sealed class ColumnValue(string path, Type type) : QueryValue(type)
{
    /// <summary>The member path.</summary>
    public string Path { get; } = path;

    /// <summary>Whether a row may have none, which <see cref="QueryValue.Type" /> does not say: the member takes a null, or is of a part that may not be there.</summary>
    public bool TakesNull { get; } = !type.IsValueType || Nullable.GetUnderlyingType(type) is not null || path.Contains('.', StringComparison.Ordinal);
}

/// <summary>A constant.</summary>
/// <param name="value">The value.</param>
/// <param name="type">The type it is used in.</param>
internal sealed class ConstantValue(object? value, Type type) : QueryValue(type)
{
    /// <summary>The value.</summary>
    public object? Value { get; } = value;
}

/// <summary>The arithmetic operators a store computes the way C# does.</summary>
internal enum ArithmeticOperator
{
    /// <summary><c>+</c></summary>
    Add,

    /// <summary><c>-</c></summary>
    Subtract,

    /// <summary><c>*</c></summary>
    Multiply,

    /// <summary><c>/</c> where C# keeps the fraction.</summary>
    Divide,

    /// <summary><c>/</c> between whole numbers, which drops the fraction.</summary>
    DivideWhole,

    /// <summary><c>%</c>, whose sign is the dividend's.</summary>
    Remainder,
}

/// <summary>Two values combined by an operator.</summary>
/// <param name="op">The operator.</param>
/// <param name="left">The left operand.</param>
/// <param name="right">The right operand.</param>
/// <param name="type">The type C# computes it in.</param>
internal sealed class ArithmeticValue(ArithmeticOperator op, QueryValue left, QueryValue right, Type type) : QueryValue(type)
{
    /// <summary>The operator.</summary>
    public ArithmeticOperator Operator { get; } = op;

    /// <summary>The left operand.</summary>
    public QueryValue Left { get; } = left;

    /// <summary>The right operand.</summary>
    public QueryValue Right { get; } = right;
}

/// <summary>A value negated.</summary>
/// <param name="operand">The operand.</param>
internal sealed class NegatedValue(QueryValue operand) : QueryValue(operand.Type)
{
    /// <summary>The operand.</summary>
    public QueryValue Operand { get; } = operand;
}

/// <summary>
///     A value widened before it is computed with: <c>(decimal)line.Quantity / line.Packs</c>. It is the same number, but
///     what is computed from it is not: two whole columns divided are truncated, and multiplied overflow, in the columns' type.
/// </summary>
/// <param name="operand">The value.</param>
/// <param name="type">The wider type.</param>
internal sealed class WidenedValue(QueryValue operand, Type type) : QueryValue(type)
{
    /// <summary>The value.</summary>
    public QueryValue Operand { get; } = operand;

    /// <summary>Whether the type may not have all the digits of the number: a value of its own, which no store has the member as.</summary>
    public bool Rounds => Drops(Operand.Type, Type);

    /// <summary>Whether no two numbers become one by the cast, so that rows keep the order they have by the operand.</summary>
    public bool KeepsTheNumber => ValueInterpreter.Integral(Operand.Type)
        ? !IsFloating(Type) || (Type == typeof(double) && Operand.Type != typeof(long) && Operand.Type != typeof(ulong))
        : Operand.Type == typeof(float) && Type == typeof(double);

    private static bool IsFloating(Type type) => type == typeof(float) || type == typeof(double);

    /// <summary>
    ///     Whether a cast drops digits a store compares with: <c>(float)x.Weight</c> of a double or a decimal. A decimal is taken
    ///     for a double by the stores as it is by C#.
    /// </summary>
    /// <param name="from">The number's type.</param>
    /// <param name="to">The type it is cast to.</param>
    public static bool Drops(Type from, Type to) => Bare(to) == typeof(float) && (Bare(from) == typeof(double) || Bare(from) == typeof(decimal));

    private static Type Bare(Type type) => Nullable.GetUnderlyingType(type) ?? type;
}

/// <summary>A member of an enclosing row, inside a predicate over a set.</summary>
/// <param name="member">The member.</param>
/// <param name="type">The member's type.</param>
internal sealed class EnclosingValue(ParameterMember member, Type type) : QueryValue(type)
{
    /// <summary>The member.</summary>
    public ParameterMember Member { get; } = member;
}

/// <summary>A member of a row the entity references, null where the reference is missing: <c>order.Customer.Credit</c>.</summary>
/// <param name="member">The member, and the references it is read across.</param>
/// <param name="type">The member's type.</param>
internal sealed class RelatedValue(RelatedMember member, Type type) : QueryValue(type)
{
    /// <summary>The member, and the references it is read across.</summary>
    public RelatedMember Member { get; } = member;
}

/// <summary>A number cast to a whole one, its fraction dropped and never rounded: <c>(int)line.Price</c>.</summary>
/// <param name="operand">The number.</param>
/// <param name="type">The whole type.</param>
internal sealed class TruncatedValue(QueryValue operand, Type type) : QueryValue(type)
{
    /// <summary>The number.</summary>
    public QueryValue Operand { get; } = operand;
}

/// <summary>A value, or another where it is null: <c>line.Discount ?? 0</c>.</summary>
/// <param name="value">The value.</param>
/// <param name="other">What stands for its null.</param>
/// <param name="type">The type C# computes it in.</param>
internal sealed class DefaultedValue(QueryValue value, QueryValue other, Type type) : QueryValue(type)
{
    /// <summary>The value.</summary>
    public QueryValue Value { get; } = value;

    /// <summary>What stands for its null.</summary>
    public QueryValue Other { get; } = other;
}

/// <summary>One of two values, by a test of the row: <c>line.Quantity &gt; 5 ? line.Price : 0</c>.</summary>
/// <param name="test">The test.</param>
/// <param name="whenTrue">The value where it holds.</param>
/// <param name="otherwise">The value where it does not.</param>
/// <param name="type">The type C# computes it in.</param>
internal sealed class ConditionalValue(QueryFilter test, QueryValue whenTrue, QueryValue otherwise, Type type) : QueryValue(type)
{
    /// <summary>The test.</summary>
    public QueryFilter Test { get; } = test;

    /// <summary>The value where it holds.</summary>
    public QueryValue WhenTrue { get; } = whenTrue;

    /// <summary>The value where it does not.</summary>
    public QueryValue Otherwise { get; } = otherwise;
}

/// <summary>
///     What a store computes from a value, by its meaning in C# and not by a function's name: a dialect writes that meaning
///     out where its own function of the name answers otherwise.
/// </summary>
internal enum ValueFunction
{
    /// <summary>A function the application maps for the dialect, by its name.</summary>
    Named,

    /// <summary><c>text.Length</c>, trailing white space counted.</summary>
    Length,

    /// <summary><c>list.Count</c>, <c>array.Length</c> and <c>list.Count()</c>: how many a list of the row itself holds.</summary>
    Count,

    /// <summary><c>a + b</c> between texts, where a null is an empty text.</summary>
    Concat,

    /// <summary><c>text.Substring(start)</c> and <c>text.Substring(start, length)</c>, counted from zero.</summary>
    Substring,

    /// <summary><c>text.Replace(old, new)</c>, by case whatever the collation.</summary>
    Replace,

    /// <summary><c>text.Trim()</c>, of all that is white space to C#.</summary>
    Trim,

    /// <summary><c>text.TrimStart()</c></summary>
    TrimStart,

    /// <summary><c>text.TrimEnd()</c></summary>
    TrimEnd,

    /// <summary><c>text.ToLower()</c></summary>
    Lower,

    /// <summary><c>text.ToUpper()</c></summary>
    Upper,

    /// <summary><c>date.Year</c></summary>
    Year,

    /// <summary><c>date.Month</c></summary>
    Month,

    /// <summary><c>date.Day</c></summary>
    Day,

    /// <summary><c>date.Hour</c></summary>
    Hour,

    /// <summary><c>date.Minute</c></summary>
    Minute,

    /// <summary><c>date.Second</c>, whole.</summary>
    Second,

    /// <summary><c>date.DayOfYear</c></summary>
    DayOfYear,

    /// <summary><c>date.DayOfWeek</c>, Sunday being zero.</summary>
    DayOfWeek,

    /// <summary><c>date.Date</c></summary>
    Date,

    /// <summary>A date moved by a number of months known beforehand or not; a day the month lacks is its last.</summary>
    AddMonths,

    /// <summary>A date moved by a span known beforehand, in ticks.</summary>
    AddTicks,

    /// <summary>A date moved by a number of days the store computes, each of 24 hours.</summary>
    AddDays,

    /// <summary>A date moved by a number of hours the store computes.</summary>
    AddHours,

    /// <summary>A date moved by a number of minutes the store computes.</summary>
    AddMinutes,

    /// <summary>A date moved by a number of seconds the store computes.</summary>
    AddSeconds,

    /// <summary><c>Math.Abs</c></summary>
    Abs,

    /// <summary><c>Math.Round</c>, a half to the even neighbour, to a number of digits known beforehand.</summary>
    RoundToEven,

    /// <summary><c>Math.Round</c>, a half away from zero, to a number of digits known beforehand.</summary>
    RoundAwayFromZero,

    /// <summary><c>Math.Floor</c>, to a number of digits known beforehand.</summary>
    Floor,

    /// <summary><c>Math.Ceiling</c>, to a number of digits known beforehand.</summary>
    Ceiling,

    /// <summary><c>Math.Truncate</c>, to a number of digits known beforehand.</summary>
    Truncate,

    /// <summary><c>Math.Min</c></summary>
    Min,

    /// <summary><c>Math.Max</c></summary>
    Max,

    /// <summary><c>Math.Sign</c></summary>
    Sign,

    /// <summary><c>Math.Sqrt</c>, null where C# answers that it is not a number.</summary>
    Sqrt,

    /// <summary><c>Math.Pow</c></summary>
    Power,
}

/// <summary>What a function computes from its arguments.</summary>
/// <param name="function">The function.</param>
/// <param name="arguments">Its arguments; the first is the value it is computed from.</param>
/// <param name="type">The type C# computes it in.</param>
/// <param name="method">The name of the method it was written with, which an application may have mapped; <c>null</c> for a member or an operator.</param>
/// <param name="constants">What the method was given besides the value, when all of it is known; <c>null</c> otherwise.</param>
internal sealed class FunctionValue(ValueFunction function, IReadOnlyList<QueryValue> arguments, Type type, string? method,
    IReadOnlyList<object?>? constants) : QueryValue(type)
{
    /// <summary>The function.</summary>
    public ValueFunction Function { get; } = function;

    /// <summary>Its arguments; the first is the value it is computed from.</summary>
    public IReadOnlyList<QueryValue> Arguments { get; } = arguments;

    /// <summary>The name of the method it was written with.</summary>
    public string? Method { get; } = method;

    /// <summary>What the method was given besides the value, when all of it is known.</summary>
    public IReadOnlyList<object?>? Constants { get; } = constants;
}

/// <summary>Two values a store computes, compared: <c>line.Price * line.Quantity &gt; line.Limit</c>.</summary>
/// <param name="left">The left side.</param>
/// <param name="op">The comparison.</param>
/// <param name="right">The right side.</param>
internal sealed class ValueFilter(QueryValue left, ComparisonOperator op, QueryValue right) : QueryFilter
{
    /// <summary>The left side.</summary>
    public QueryValue Left { get; } = left;

    /// <summary>The comparison.</summary>
    public ComparisonOperator Operator { get; } = op;

    /// <summary>The right side.</summary>
    public QueryValue Right { get; } = right;
}

/// <summary>A value a store computes, among values known beforehand: <c>years.Contains(line.PlacedAt.Year)</c>.</summary>
/// <param name="value">The value.</param>
/// <param name="values">What it may be.</param>
internal sealed class ValueInFilter(QueryValue value, IReadOnlyList<object?> values) : QueryFilter
{
    /// <summary>The value.</summary>
    public QueryValue Value { get; } = value;

    /// <summary>What it may be.</summary>
    public IReadOnlyList<object?> Values { get; } = values;
}

/// <summary>Whether a text the store reads or computes has a part, which may be computed too: <c>line.Name.Trim().StartsWith("a")</c>.</summary>
/// <param name="text">The text.</param>
/// <param name="match">Where the part has to be.</param>
/// <param name="part">The part.</param>
/// <param name="ignoresCase">Whether letter case is ignored; the collation decides otherwise.</param>
internal sealed class ValueTextFilter(QueryValue text, TextMatch match, QueryValue part, bool ignoresCase) : QueryFilter
{
    /// <summary>The text.</summary>
    public QueryValue Text { get; } = text;

    /// <summary>Where the part has to be.</summary>
    public TextMatch Match { get; } = match;

    /// <summary>The part.</summary>
    public QueryValue Part { get; } = part;

    /// <summary>Whether letter case is ignored.</summary>
    public bool IgnoresCase { get; } = ignoresCase;
}

/// <summary><c>string.IsNullOrEmpty(line.Name)</c> and <c>string.IsNullOrWhiteSpace(line.Name)</c>.</summary>
/// <param name="text">The text.</param>
/// <param name="orWhiteSpace">Whether a text of white space alone counts as empty.</param>
/// <param name="method">The name of the method, which an application may have mapped.</param>
internal sealed class EmptyTextFilter(QueryValue text, bool orWhiteSpace, string method) : QueryFilter
{
    /// <summary>The text.</summary>
    public QueryValue Text { get; } = text;

    /// <summary>Whether a text of white space alone counts as empty.</summary>
    public bool OrWhiteSpace { get; } = orWhiteSpace;

    /// <summary>The name of the method.</summary>
    public string Method { get; } = method;
}

/// <summary>What is white space to C#, where a store's own <c>TRIM</c> takes spaces alone, or others too.</summary>
internal static class WhiteSpace
{
    /// <summary>Every character <see cref="char.IsWhiteSpace(char)" /> answers for, which <c>string.Trim()</c> takes off.</summary>
    public static readonly string All = new(Enumerable.Range(0, char.MaxValue + 1).Select(code => (char)code).Where(char.IsWhiteSpace).ToArray());
}
