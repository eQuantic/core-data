using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>The relations a value may cross, as the model declares them: the navigation a member of a type is, or <c>null</c>.</summary>
/// <param name="Read">The navigation a member is read across.</param>
/// <param name="Test">The navigation a test inside the value crosses (<c>x.Customer == null ? 0 : 1</c>).</param>
internal sealed record ValueRelations(Func<Type, PropertyInfo, RelationNavigation?> Read, Func<Type, PropertyInfo, RelationNavigation?> Test);

/// <summary>The rows an expression may read: the one it is computed from, and the ones around it.</summary>
/// <param name="Row">The parameter whose members are the row's columns.</param>
/// <param name="Enclosing">The parameters of the enclosing rows, and what identifies each in the filter model.</param>
internal sealed record ValueScope(ParameterExpression Row, IReadOnlyDictionary<ParameterExpression, int> Enclosing)
{
    /// <summary>The model's relations, where the store reads a referenced row beside this one; a value crosses none without them.</summary>
    public ValueRelations? Relations { get; init; }

    /// <summary>A scope of one row alone.</summary>
    public static ValueScope Of(ParameterExpression row) => new(row, new Dictionary<ParameterExpression, int>());

    /// <summary>A test inside the value as a filter is prepared for the store: settled, and each relation it crosses marked.</summary>
    /// <param name="test">The test.</param>
    public Expression Prepared(Expression test) => Relations is null
        ? test
        : RelationPredicates.Mark(PredicateNormalizer.Normalize(Expression.Lambda(test, [Row, .. Enclosing.Keys])), Relations.Test).Body;
}

/// <summary>
///     Reads an expression — <c>line =&gt; line.Price * line.Quantity</c> — as a value a store computes per row: mapped members,
///     constants, arithmetic, <c>??</c>, <c>?:</c>, casts between numbers, and what <see cref="ValueFunction" /> lists.
///     Anything else is refused with a <see cref="NotSupportedException" /> naming the part no store computes, so the read
///     goes through the client-evaluation gate instead of reading every row.
/// </summary>
internal static class ValueInterpreter
{
    /// <summary>Interprets what an aggregate takes from each row, a number.</summary>
    /// <param name="selector">A lambda of one parameter, the row.</param>
    public static QueryValue Interpret(LambdaExpression selector)
    {
        var value = Visit(selector.Body, ValueScope.Of(selector.Parameters[0]), summed: true);
        return value is ColumnValue or ConstantValue || IsNumber(Nullable.GetUnderlyingType(value.Type) ?? value.Type)
            ? value
            : throw new NotSupportedException($"'{selector.Body}' is not a number computed from mapped members and constants");
    }

    /// <summary>Interprets an operand of a filter.</summary>
    /// <param name="node">The operand.</param>
    /// <param name="scope">The rows it may read.</param>
    public static QueryValue Interpret(Expression node, ValueScope scope) => Visit(node, scope, summed: false);

    private static QueryValue Visit(Expression node, ValueScope scope, bool summed)
    {
        if (!node.ReadsParameter())
        {
            // Parameter-free: a captured local, a literal, a computed constant — evaluated once, sent as a value.
            var constant = Expression.Lambda(node).Compile(preferInterpretation: true).DynamicInvoke();

            // An enum is computed with as its number, which is what a column that holds no label has.
            return constant is Enum member && !summed
                ? new ConstantValue(Convert.ChangeType(member, Enum.GetUnderlyingType(member.GetType()), CultureInfo.InvariantCulture), Enum.GetUnderlyingType(member.GetType()))
                : new ConstantValue(constant, node.Type);
        }

        switch (node)
        {
            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion
                when Converted(conversion, scope, summed) is { } converted:
                return converted;
            case UnaryExpression { NodeType: ExpressionType.UnaryPlus } plus:
                return Visit(plus.Operand, scope, summed);
            case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negation:
                return new NegatedValue(Visit(negation.Operand, scope, summed));
            case BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null } defaulted:
                return new DefaultedValue(Visit(defaulted.Left, scope, summed), Visit(defaulted.Right, scope, summed), defaulted.Type);
            case BinaryExpression { NodeType: ExpressionType.Add } addition when addition.Type == typeof(string):
                return Concat([addition.Left, addition.Right], scope);
            case BinaryExpression binary when Arithmetic(binary) is { } op:
                return new ArithmeticValue(op, Visit(binary.Left, scope, summed), Visit(binary.Right, scope, summed), binary.Type);
            case ConditionalExpression conditional:
                return new ConditionalValue(FilterInterpreter.Interpret(scope.Prepared(conditional.Test), scope), Visit(conditional.IfTrue, scope, summed),
                    Visit(conditional.IfFalse, scope, summed), conditional.Type);
            case not (MemberExpression { Member.Name: not nameof(Nullable<int>.HasValue) } or ParameterExpression) when node.Type == typeof(bool):
                // A test as a value: C# answers it true or false, never null.
                return new ConditionalValue(FilterInterpreter.Interpret(scope.Prepared(node), scope), new ConstantValue(true, typeof(bool)), new ConstantValue(false, typeof(bool)), typeof(bool));
            case MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable } when Nullable.GetUnderlyingType(nullable.Type) is not null:
                return Visit(nullable, scope, summed);
            case MemberExpression member when Path(member, scope) is { } path:
                return path;
            case UnaryExpression { NodeType: ExpressionType.ArrayLength, Operand: MemberExpression array } length when Path(array, scope) is { } items:
                return new FunctionValue(ValueFunction.Count, [items], length.Type, null, []);
            case MemberExpression { Expression: { } owner } member when MemberFunction(member) is { } function:
                return new FunctionValue(function, [Visit(owner, scope, summed)], member.Type, null, []);
            case MethodCallExpression call when Called(call, scope, summed) is { } called:
                return called;
        }

        throw new NotSupportedException($"'{node}' is not a value a store computes from mapped members and constants");
    }

    private static QueryValue? Converted(UnaryExpression conversion, ValueScope scope, bool summed)
    {
        var source = Nullable.GetUnderlyingType(conversion.Operand.Type) ?? conversion.Operand.Type;
        var target = Nullable.GetUnderlyingType(conversion.Type) ?? conversion.Type;
        if (source == target)
        {
            // In or out of its nullable: the null C# would throw for, an aggregate skips and a comparison answers for.
            return Visit(conversion.Operand, scope, summed);
        }

        if (!summed && ((source.IsEnum && Integral(target)) || (target.IsEnum && Integral(source))))
        {
            // The compiler compares and computes with an enum as its number.
            return Visit(conversion.Operand, scope, summed);
        }

        if (DropsFraction(conversion))
        {
            return new TruncatedValue(Visit(conversion.Operand, scope, summed), conversion.Type);
        }

        if (!summed && Integral(source) && Integral(target) && !Widens(source, target))
        {
            // A whole number that may not fit is read as it is, as a comparison of the member alone reads it. A wider type
            // is kept, since it is the one C# goes on computing in.
            return Visit(conversion.Operand, scope, summed);
        }

        return Widens(conversion.Operand.Type, conversion.Type) || (Converts(conversion) && !Narrows(conversion))
            ? new WidenedValue(Visit(conversion.Operand, scope, summed), conversion.Type)
            : null;
    }

    private static ArithmeticOperator? Arithmetic(BinaryExpression binary)
    {
        // Decimal arithmetic arrives as the type's own operator methods; every other numeric type, as intrinsics.
        if ((binary.Method is { } method && method.DeclaringType != typeof(decimal)) || !IsNumber(Nullable.GetUnderlyingType(binary.Type) ?? binary.Type))
        {
            return null;
        }

        return binary.NodeType switch
        {
            ExpressionType.Add or ExpressionType.AddChecked => ArithmeticOperator.Add,
            ExpressionType.Subtract or ExpressionType.SubtractChecked => ArithmeticOperator.Subtract,
            ExpressionType.Multiply or ExpressionType.MultiplyChecked => ArithmeticOperator.Multiply,
            ExpressionType.Divide => Integral(binary.Type) ? ArithmeticOperator.DivideWhole : ArithmeticOperator.Divide,
            ExpressionType.Modulo => ArithmeticOperator.Remainder,
            _ => null,
        };
    }

    // ---------------------------------------------------------------- functions

    private static ValueFunction? MemberFunction(MemberExpression member) =>
        member.Member.DeclaringType == typeof(string) && member.Member.Name == nameof(string.Length) ? ValueFunction.Length
        : member.Member.Name == nameof(ICollection.Count) && IsCollection(member.Member.DeclaringType) ? ValueFunction.Count
        : member.Member.DeclaringType == typeof(DateTime) || member.Member.DeclaringType == typeof(DateTimeOffset) ? member.Member.Name switch
        {
            nameof(DateTime.Year) => ValueFunction.Year,
            nameof(DateTime.Month) => ValueFunction.Month,
            nameof(DateTime.Day) => ValueFunction.Day,
            nameof(DateTime.Hour) => ValueFunction.Hour,
            nameof(DateTime.Minute) => ValueFunction.Minute,
            nameof(DateTime.Second) => ValueFunction.Second,
            nameof(DateTime.DayOfYear) => ValueFunction.DayOfYear,
            nameof(DateTime.DayOfWeek) => ValueFunction.DayOfWeek,
            nameof(DateTime.Date) => ValueFunction.Date,
            _ => null,
        }
        : null;

    /// <summary>Whether a type is one of .NET's own collections: an application's own may be a mapped type like any other.</summary>
    internal static bool IsCollection(Type? type) =>
        type?.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true && typeof(IEnumerable).IsAssignableFrom(type);

    private static QueryValue? Called(MethodCallExpression call, ValueScope scope, bool summed)
    {
        var declaring = call.Method.DeclaringType;
        var name = call.Method.Name;
        var arguments = call.Arguments;
        if (declaring == typeof(Enumerable) && name == nameof(Enumerable.Count) && arguments is [MemberExpression counted])
        {
            // The letters of a text are its length.
            return Path(counted, scope) is { } list ? new FunctionValue(list.Type == typeof(string) ? ValueFunction.Length : ValueFunction.Count, [list], call.Type, null, []) : null;
        }

        if (declaring == typeof(string) && name == nameof(string.Concat))
        {
            var parts = arguments is [NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array] ? array.Expressions : arguments;
            return parts.All(part => part.Type == typeof(string) || part.Type == typeof(object)) ? Concat(parts, scope) : null;
        }

        if (Nullable.GetUnderlyingType(declaring ?? typeof(object)) is { } underlying && name == nameof(Nullable<int>.GetValueOrDefault) && call.Object is { } nullable)
        {
            return new DefaultedValue(Visit(nullable, scope, summed),
                arguments.Count == 0 ? new ConstantValue(Activator.CreateInstance(underlying), underlying) : Visit(arguments[0], scope, summed), underlying);
        }

        // The value the call is computed from, then what it is given.
        var (subject, given) = call.Object is { } receiver ? (receiver, arguments.ToList()) : arguments.Count > 0 ? (arguments[0], arguments.Skip(1).ToList()) : (null, []);
        if (subject is null || subject.Type.IsClass && subject.Type != typeof(string))
        {
            return null;
        }

        var constants = given.All(argument => !argument.ReadsParameter())
            ? given.Select(argument => ((ConstantValue)Visit(argument, scope, summed)).Value).ToList()
            : null;

        if (declaring == typeof(string) && call.Object is not null)
        {
            if (name is nameof(string.Trim) or nameof(string.TrimStart) or nameof(string.TrimEnd) && given.Count == 1 && constants is [var letters] && letters is char or char[] or null)
            {
                // None given is white space, as it is with no argument at all.
                var trimmed = letters is char letter ? letter.ToString() : new string((char[]?)letters ?? []);
                return new FunctionValue(TextFunction(name, [])!.Value,
                    trimmed.Length == 0 ? [Visit(subject, scope, summed)] : [Visit(subject, scope, summed), new ConstantValue(trimmed, typeof(string))],
                    call.Type, name, constants);
            }

            return TextFunction(name, given) is { } text ? Function(text, given.ToArray()) : Named();
        }

        if (declaring == typeof(Db))
        {
            return name switch
            {
                nameof(Db.Year) => Function(ValueFunction.Year),
                nameof(Db.Month) => Function(ValueFunction.Month),
                nameof(Db.Day) => Function(ValueFunction.Day),
                _ => null,
            };
        }

        if (declaring == typeof(DateTime) || declaring == typeof(DateTimeOffset))
        {
            return Moved(call, name, scope, constants) ?? Named();
        }

        if (declaring == typeof(Math) || (declaring == typeof(decimal) && call.Object is null))
        {
            return Mathematics(name, given, constants) is { } computed
                ? new FunctionValue(computed.Function, [Visit(subject, scope, summed), .. computed.Given.Select(argument => Visit(argument, scope, summed))],
                    call.Type, name, constants)
                : Named();
        }

        return Named();

        FunctionValue Function(ValueFunction function, params Expression[] others) =>
            new(function, [Visit(subject, scope, summed), .. others.Select(argument => Visit(argument, scope, summed))], call.Type, name, constants);

        // A function of the application's own, which a dialect translates by the name it was mapped with.
        FunctionValue? Named() => constants is null || !Scalar(subject.Type)
            ? null
            : new FunctionValue(ValueFunction.Named, [Visit(subject, scope, summed)], call.Type, name, constants);
    }

    private static bool Scalar(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(string) || type.IsValueType;
    }

    private static ValueFunction? TextFunction(string name, IReadOnlyList<Expression> given) => (name, given.Count) switch
    {
        (nameof(string.Substring), 1 or 2) => ValueFunction.Substring,
        (nameof(string.Replace), 2) when given[0].Type == typeof(string) => ValueFunction.Replace,
        (nameof(string.Trim), 0) => ValueFunction.Trim,
        (nameof(string.TrimStart), 0) => ValueFunction.TrimStart,
        (nameof(string.TrimEnd), 0) => ValueFunction.TrimEnd,
        (nameof(string.ToLower) or nameof(string.ToLowerInvariant), 0) => ValueFunction.Lower,
        (nameof(string.ToUpper) or nameof(string.ToUpperInvariant), 0) => ValueFunction.Upper,
        _ => null,
    };

    /// <summary>A text and what is added to it: a null is an empty text, and a whole number its digits.</summary>
    private static FunctionValue Concat(IEnumerable<Expression> parts, ValueScope scope)
    {
        var values = new List<QueryValue>();
        foreach (var part in parts)
        {
            var text = part is UnaryExpression { NodeType: ExpressionType.Convert } boxed && part.Type == typeof(object) ? boxed.Operand : part;
            var value = Visit(text, scope, summed: false);
            if (value is ConstantValue constant)
            {
                value = new ConstantValue(constant.Value?.ToString() ?? string.Empty, typeof(string));
            }
            else if (value.Type != typeof(string) && !Integral(value.Type))
            {
                throw new NotSupportedException($"'{part}' has no one text: how it is written depends on the culture or the store");
            }

            values.AddRange(value is FunctionValue { Function: ValueFunction.Concat } nested ? nested.Arguments : [value]);
        }

        return new FunctionValue(ValueFunction.Concat, values, typeof(string), null, null);
    }

    /// <summary>A date moved by an amount: one known beforehand is a span or a number of months, computed as C# computes it.</summary>
    private static FunctionValue? Moved(MethodCallExpression call, string name, ValueScope scope, IReadOnlyList<object?>? constants)
    {
        if (call is not { Object: { } date, Arguments: [var amount] })
        {
            return null;
        }

        var moved = Visit(date, scope, summed: false);
        if (name is nameof(DateTime.AddYears) or nameof(DateTime.AddMonths))
        {
            var months = Visit(amount, scope, summed: false);
            if (name == nameof(DateTime.AddYears))
            {
                months = months is ConstantValue { Value: int years }
                    ? new ConstantValue(years * 12, typeof(int))
                    : new ArithmeticValue(ArithmeticOperator.Multiply, months, new ConstantValue(12, typeof(int)), typeof(int));
            }

            return new FunctionValue(ValueFunction.AddMonths, [moved, months], call.Type, name, constants);
        }

        var function = name switch
        {
            nameof(DateTime.AddDays) => ValueFunction.AddDays,
            nameof(DateTime.AddHours) => ValueFunction.AddHours,
            nameof(DateTime.AddMinutes) => ValueFunction.AddMinutes,
            nameof(DateTime.AddSeconds) => ValueFunction.AddSeconds,
            nameof(DateTime.AddMilliseconds) or nameof(DateTime.AddTicks) or nameof(DateTime.Add) when constants is not null => ValueFunction.AddTicks,
            _ => (ValueFunction?)null,
        };
        if (function is null)
        {
            return null;
        }

        if (constants is not [{ } known])
        {
            return new FunctionValue(function.Value, [moved, Visit(amount, scope, summed: false)], call.Type, name, constants);
        }

        // Moved as C# moves a date, so the span is the one it rounds to.
        var from = new DateTime(5000, 1, 1);
        var ticks = (((DateTime)typeof(DateTime).GetMethod(name, [amount.Type])!.Invoke(from, [known])!) - from).Ticks;
        return new FunctionValue(ValueFunction.AddTicks, [moved, new ConstantValue(ticks, typeof(long))], call.Type, name, constants);
    }

    private static (ValueFunction Function, IReadOnlyList<Expression> Given)? Mathematics(string name, IReadOnlyList<Expression> given, IReadOnlyList<object?>? constants)
    {
        switch (name)
        {
            case nameof(Math.Abs) when given.Count == 0:
                return (ValueFunction.Abs, []);
            case nameof(Math.Floor) when given.Count == 0:
                return (ValueFunction.Floor, []);
            case nameof(Math.Ceiling) when given.Count == 0:
                return (ValueFunction.Ceiling, []);
            case nameof(Math.Truncate) when given.Count == 0:
                return (ValueFunction.Truncate, []);
            case nameof(Math.Sign) when given.Count == 0:
                return (ValueFunction.Sign, []);
            case nameof(Math.Sqrt) when given.Count == 0:
                return (ValueFunction.Sqrt, []);
            case nameof(Math.Min) when given.Count == 1:
                return (ValueFunction.Min, given);
            case nameof(Math.Max) when given.Count == 1:
                return (ValueFunction.Max, given);
            case nameof(Math.Pow) when given.Count == 1:
                return (ValueFunction.Power, given);
            case nameof(Math.Round) when constants is not null:
                // An enum is a constant as its number.
                var mode = given.Select((argument, index) => (argument.Type, Value: constants[index])).FirstOrDefault(argument => argument.Type == typeof(MidpointRounding)).Value;
                var function = (MidpointRounding)Convert.ToInt32(mode ?? 0, CultureInfo.InvariantCulture) switch
                {
                    MidpointRounding.ToEven => ValueFunction.RoundToEven,
                    MidpointRounding.AwayFromZero => ValueFunction.RoundAwayFromZero,
                    MidpointRounding.ToZero => ValueFunction.Truncate,
                    MidpointRounding.ToNegativeInfinity => ValueFunction.Floor,
                    MidpointRounding.ToPositiveInfinity => ValueFunction.Ceiling,
                    _ => (ValueFunction?)null,
                };
                return function is { } rounding ? (rounding, given.Where(argument => argument.Type == typeof(int)).ToList()) : null;
            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- members

    /// <summary>A member chain rooted at a row, as the column it is; <c>null</c> when it goes through a member computed from another.</summary>
    private static QueryValue? Path(MemberExpression member, ValueScope scope)
    {
        if (scope.Relations is { } relations && RelatedMembers.At(member, scope.Row, relations.Read) is { } related)
        {
            return new RelatedValue(related, member.Type);
        }

        var parts = new List<string>();
        Expression? current = member;
        while (current is MemberExpression access)
        {
            // What .NET's own types say of a value (a date's Millisecond, a span's TotalDays, a list's Count) is computed from it, and no column.
            if (access.Member.DeclaringType is null or { Namespace: nameof(System) } || IsCollection(access.Member.DeclaringType))
            {
                return null;
            }

            parts.Add(access.Member.Name);
            current = access.Expression;
            while (current is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Operand: { Type.IsValueType: false } taken } cast && !cast.Type.IsValueType)
            {
                // ((Cruise)x).Boards: the row is the same one.
                current = taken;
            }
        }

        if (current is not ParameterExpression parameter)
        {
            return null;
        }

        parts.Reverse();
        var path = string.Join(".", parts);
        return ReferenceEquals(parameter, scope.Row) ? new ColumnValue(path, member.Type)
            : scope.Enclosing.TryGetValue(parameter, out var row) ? new EnclosingValue(new ParameterMember(row, path), member.Type)
            : null;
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
}
