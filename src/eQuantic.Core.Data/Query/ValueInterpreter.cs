using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>A value a store computes per row: a column, a constant, or arithmetic between them.</summary>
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

    /// <summary><c>/</c>, only where C# does not truncate.</summary>
    Divide,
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
}

/// <summary>
///     Reads a selector — <c>line =&gt; line.Price * line.Quantity</c> — as a value a store computes per row:
///     mapped members, constants, <c>+ − ×</c>, and <c>÷</c> where C# does not truncate. Anything else is refused
///     with a <see cref="NotSupportedException" /> naming the part that is not arithmetic, so the read goes through
///     the client-evaluation gate instead of reading every row.
/// </summary>
internal static class ValueInterpreter
{
    /// <summary>Interprets the selector.</summary>
    /// <param name="selector">A lambda of one parameter, the row.</param>
    public static QueryValue Interpret(LambdaExpression selector) => Visit(selector.Body, selector.Parameters[0]);

    private static QueryValue Visit(Expression node, ParameterExpression row)
    {
        if (!References(node, row))
        {
            // Parameter-free: a captured local, a literal, a computed constant — evaluated once, sent as a value.
            return new ConstantValue(Expression.Lambda(node).Compile(preferInterpretation: true).DynamicInvoke(), node.Type);
        }

        switch (node)
        {
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion
                when Widens(conversion.Operand.Type, conversion.Type)
                     || (Converts(conversion) && !Narrows(conversion)) || Unwraps(conversion):
                var operand = Visit(conversion.Operand, row);
                return operand.Type == (Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type)
                    ? operand
                    : new WidenedValue(operand, conversion.Type);
            case UnaryExpression { NodeType: ExpressionType.UnaryPlus } plus:
                return Visit(plus.Operand, row);
            case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negation:
                return new NegatedValue(Visit(negation.Operand, row));
            case BinaryExpression binary when Arithmetic(binary) is { } op:
                return new ArithmeticValue(op, Visit(binary.Left, row), Visit(binary.Right, row), binary.Type);
            case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable } when Nullable.GetUnderlyingType(nullable.Type) is not null:
                return Visit(nullable, row);
            case MemberExpression member when Path(member, row) is { } path:
                return new ColumnValue(path, member.Type);
        }

        throw new NotSupportedException($"'{node}' is not arithmetic over mapped members and constants");
    }

    private static ArithmeticOperator? Arithmetic(BinaryExpression binary)
    {
        // Decimal arithmetic arrives as the type's own operator methods; every other numeric type, as intrinsics.
        if (binary.Method is { } method && method.DeclaringType != typeof(decimal))
        {
            return null;
        }

        return binary.NodeType switch
        {
            ExpressionType.Add or ExpressionType.AddChecked => ArithmeticOperator.Add,
            ExpressionType.Subtract or ExpressionType.SubtractChecked => ArithmeticOperator.Subtract,
            ExpressionType.Multiply or ExpressionType.MultiplyChecked => ArithmeticOperator.Multiply,
            // Integer division truncates in C#, and the stores disagree on it (MySQL's / is exact); refuse it.
            ExpressionType.Divide when !Integral(binary.Type) => ArithmeticOperator.Divide,
            _ => null,
        };
    }

    private static string? Path(MemberExpression member, ParameterExpression row)
    {
        var parts = new List<string>();
        Expression? current = member;
        while (current is MemberExpression access)
        {
            parts.Add(access.Member.Name);
            current = access.Expression;
        }

        if (!ReferenceEquals(current, row))
        {
            return null;
        }

        parts.Reverse();
        return string.Join(".", parts);
    }

    private static bool References(Expression node, ParameterExpression row)
    {
        var finder = new ParameterFinder(row);
        finder.Visit(node);
        return finder.Found;
    }

    internal static bool Integral(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
               || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);
    }

    /// <summary>
    ///     Whether a conversion takes a number to another type that drops part of it or may not hold it: <c>(int)line.Price</c>.
    ///     A floating type holds any number, to its digits.
    /// </summary>
    internal static bool Narrows(UnaryExpression conversion)
    {
        var source = Nullable.GetUnderlyingType(conversion.Operand.Type) ?? conversion.Operand.Type;
        var target = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
        return conversion.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked
               && Converts(conversion) && target != typeof(double) && target != typeof(float) && !Widens(source, target);
    }

    /// <summary>Whether a conversion takes a number that may have a fraction to one that has none: <c>(int)line.Price</c>.</summary>
    internal static bool DropsFraction(UnaryExpression conversion) =>
        Narrows(conversion) && Integral(conversion.Type) && !Integral(conversion.Operand.Type);

    /// <summary>Whether a conversion only takes the number out of its nullable: an aggregate skips the null C# would throw for.</summary>
    private static bool Unwraps(UnaryExpression conversion) =>
        Nullable.GetUnderlyingType(conversion.Operand.Type) is { } number && number == conversion.Type && IsNumber(number);

    /// <summary>Whether a conversion takes a number to another numeric type, the nullable of its own apart.</summary>
    internal static bool Converts(UnaryExpression conversion)
    {
        var source = Nullable.GetUnderlyingType(conversion.Operand.Type) ?? conversion.Operand.Type;
        var target = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
        return source != target && IsNumber(source) && IsNumber(target);
    }

    /// <summary>Whether a type is one of C#'s numbers.</summary>
    internal static bool IsNumber(Type type) =>
        type == typeof(decimal) || type == typeof(double) || type == typeof(float) || Integral(type);

    /// <summary>Whether the conversion is one C# makes implicitly between numbers — it never changes a value's meaning.</summary>
    private static bool Widens(Type from, Type to)
    {
        var source = Nullable.GetUnderlyingType(from) ?? from;
        var target = Nullable.GetUnderlyingType(to) ?? to;
        if (Nullable.GetUnderlyingType(from) is not null && Nullable.GetUnderlyingType(to) is null)
        {
            return false;
        }

        return source == target || (Rank(source) is { } a && Rank(target) is { } b && Implicit(source, target, a, b));

        static int? Rank(Type type) =>
            type == typeof(sbyte) || type == typeof(byte) ? 1
            : type == typeof(short) || type == typeof(ushort) ? 2
            : type == typeof(int) || type == typeof(uint) ? 3
            : type == typeof(long) || type == typeof(ulong) ? 4
            : type == typeof(float) ? 5
            : type == typeof(double) ? 6
            : type == typeof(decimal) ? 7
            : null;

        static bool Implicit(Type source, Type target, int from, int to) =>
            // Integral types widen to anything wider (decimal included) — never from signed to unsigned, where a
            // negative value would wrap; float widens to double only.
            from <= 4
                ? to > from && !(Signed(source) && Unsigned(target))
                : source == typeof(float) && target == typeof(double);

        static bool Signed(Type type) =>
            type == typeof(sbyte) || type == typeof(short) || type == typeof(int) || type == typeof(long);

        static bool Unsigned(Type type) =>
            type == typeof(byte) || type == typeof(ushort) || type == typeof(uint) || type == typeof(ulong);
    }

    private sealed class ParameterFinder(ParameterExpression row) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= ReferenceEquals(node, row);
            return node;
        }
    }
}
