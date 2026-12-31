using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using eQuantic.Linq.Expressions.Metadata;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Query;

/// <summary>What a filter compares when it is more than a member and a constant: two members, or what is computed from them.</summary>
public static partial class FilterInterpreter
{
    /// <summary>
    ///     What identifies each enclosing row's parameter outside a test that was taken back to an expression and interpreted
    ///     again, by the one it has inside it. Unset, a parameter's own identity is the one the model carries.
    /// </summary>
    [ThreadStatic]
    private static IReadOnlyDictionary<int, int>? _identities;

    /// <summary>Interprets a test that decides a value (<c>x.Quantity &gt; 5 ? x.Total : 0</c>), in the scope the value is read in.</summary>
    /// <param name="test">The test.</param>
    /// <param name="scope">The rows it may read.</param>
    internal static QueryFilter Interpret(Expression test, ValueScope scope)
    {
        var enclosing = scope.Enclosing.ToList();
        var lambda = (LambdaNode)NodeEvaluation.ToNode(Expression.Lambda(test, [scope.Row, .. enclosing.Select(row => row.Key)]));
        var (row, identities) = (_row, _identities);
        _row = lambda.Parameters[0].Id;
        _identities = enclosing.Select((outer, index) => (lambda.Parameters[index + 1].Id, outer.Value)).ToDictionary(pair => pair.Id, pair => pair.Value);
        try
        {
            return Visit(lambda.Body);
        }
        finally
        {
            (_row, _identities) = (row, identities);
        }
    }

    private static int Identity(int parameter) => _identities is { } identities && identities.TryGetValue(parameter, out var outer) ? outer : parameter;

    // ---------------------------------------------------------------- values

    /// <summary>Two operands the store reads or computes, compared.</summary>
    private static QueryFilter Computed(ExpressionNode left, ComparisonOperator op, ExpressionNode right) => Computed(Read(left), op, Read(right));

    private static QueryFilter Computed(QueryValue left, ComparisonOperator op, QueryValue right)
    {
        // A text folded to one case holds no letter of the other, whatever the collation would say of them.
        if (op is ComparisonOperator.Equal or ComparisonOperator.NotEqual && (NeverFolds(left, right) || NeverFolds(right, left)))
        {
            return new ConstantFilter(op == ComparisonOperator.NotEqual);
        }

        return new ValueFilter(left, op, right);
    }

    private static bool NeverFolds(QueryValue folded, QueryValue value) => value is ConstantValue { Value: string text } && folded switch
    {
        FunctionValue { Function: ValueFunction.Lower } => text != text.ToLowerInvariant(),
        FunctionValue { Function: ValueFunction.Upper } => text != text.ToUpperInvariant(),
        _ => false,
    };

    /// <summary>An operand as a value the store computes, or the refusal of what none does.</summary>
    private static QueryValue Read(ExpressionNode node)
    {
        if (SetExpressions.Touches(node))
        {
            throw new NotSupportedException("A value computed from a scalar of the queried set is not a value a store computes from mapped members and constants.");
        }

        var (lambda, scope) = Rebuilt(node);
        return ValueInterpreter.Interpret(lambda.Body, scope);
    }

    /// <summary>The body of a lambda as the expression it was, with the rows it reads: its own, and the ones around it.</summary>
    /// <param name="lambda">A lambda of one parameter, the row.</param>
    internal static (Expression Body, ValueScope Scope) Rebuilt(LambdaNode lambda)
    {
        var enclosing = _row;
        _row = lambda.Parameters[0].Id;
        try
        {
            var (rebuilt, scope) = Rebuilt(lambda.Body);
            return (rebuilt.Body, scope);
        }
        finally
        {
            _row = enclosing;
        }
    }

    /// <summary>An operand as the expression it was, with the rows it reads.</summary>
    private static (LambdaExpression Lambda, ValueScope Scope) Rebuilt(ExpressionNode node)
    {
        var parameters = new Dictionary<int, ParameterNode>();
        Free(node, [], parameters);
        var row = parameters.Values.FirstOrDefault(IsRow);
        var ordered = parameters.Values.Where(parameter => parameter != row).ToList();
        if (row is not null)
        {
            ordered.Insert(0, row);
        }

        var lambda = (LambdaExpression)NodeEvaluation.ToExpression(new LambdaNode { Parameters = ordered, Body = node });
        var enclosing = new Dictionary<ParameterExpression, int>();
        for (var index = row is null ? 0 : 1; index < ordered.Count; index++)
        {
            enclosing[lambda.Parameters[index]] = Identity(ordered[index].Id);
        }

        return (lambda, new ValueScope(row is null ? Expression.Parameter(typeof(object)) : lambda.Parameters[0], enclosing));
    }

    /// <summary>Whether an operand is a member cast to a type of fewer digits, which is not the member itself.</summary>
    private static bool IsRounded(ExpressionNode node)
    {
        // A comparison of an enum has a cast as well, and is asked this of each: its type alone says no.
        if (node is not UnaryNode { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Type: { } type }
            || !(type.Name is "float" or "double" || type is { GenericArguments: [{ Name: "float" or "double" }] })
            || (Path(node) is null && EnclosingMember(node) is null))
        {
            return false;
        }

        var value = Rebuilt(node).Lambda.Body;
        while (value is UnaryExpression { Operand: var operand })
        {
            if (WidenedValue.Drops(operand.Type, value.Type))
            {
                return true;
            }

            value = operand;
        }

        return false;
    }

    /// <summary>Whether a member beside a value, or beside one of an enclosing row, is compared as it is: none of the two is cast to fewer digits.</summary>
    private static bool IsTheMember(ExpressionNode member, ExpressionNode value) =>
        !IsRounded(value) && (!IsRounded(member) || Value(value) is null);

    private static bool IsRow(ParameterNode parameter) => _row is not { } row || parameter.Id == row;

    /// <summary>
    ///     Whether an operand is one the model carries as a comparison's value: a constant, or a member of an enclosing row. A
    ///     scalar of the queried set reads as neither, and is refused where a value is asked of it.
    /// </summary>
    private static bool IsValue(ExpressionNode node) => EnclosingMember(node) is not null || !ReadsRow(node);

    /// <summary>Whether a node reads a row, this one or one around it.</summary>
    private static bool ReadsRow(ExpressionNode node)
    {
        var parameters = new Dictionary<int, ParameterNode>();
        Free(node, [], parameters);
        return parameters.Count > 0;
    }

    /// <summary>Collects the parameters a node reads that no lambda inside it declares, in the order it reads them.</summary>
    private static void Free(ExpressionNode? node, IReadOnlyCollection<int> declared, Dictionary<int, ParameterNode> found)
    {
        switch (node)
        {
            case null or ConstantNode or DefaultNode or QueryRootNode:
                return;
            case ParameterNode parameter:
                if (!declared.Contains(parameter.Id))
                {
                    found.TryAdd(parameter.Id, parameter);
                }

                return;
            case LambdaNode lambda:
                Free(lambda.Body, [.. declared, .. lambda.Parameters.Select(parameter => parameter.Id)], found);
                return;
            case MemberNode member:
                Free(member.Expression, declared, found);
                return;
            case UnaryNode unary:
                Free(unary.Operand, declared, found);
                return;
            case TypeBinaryNode test:
                Free(test.Expression, declared, found);
                return;
            case BinaryNode binary:
                All(binary.Left, binary.Right, binary.Conversion);
                return;
            case ConditionalNode conditional:
                All(conditional.Test, conditional.IfTrue, conditional.IfFalse);
                return;
            case MethodCallNode call:
                All([call.Object, .. call.Arguments ?? []]);
                return;
            case InvocationNode invocation:
                All([invocation.Expression, .. invocation.Arguments ?? []]);
                return;
            case IndexNode index:
                All([index.Object, .. index.Arguments]);
                return;
            case NewNode creation:
                All([.. creation.Arguments ?? []]);
                return;
            case NewArrayNode array:
                All([.. array.Expressions ?? []]);
                return;
            case ListInitNode list:
                All([list.NewExpression, .. list.Initializers.SelectMany(initializer => initializer.Arguments)]);
                return;
            case MemberInitNode initialized:
                Free(initialized.NewExpression, declared, found);
                Bound(initialized.Bindings);
                return;
            case var other when NodeEvaluation.TryValue(other, out _):
                return;
            default:
                throw Unsupported(node);
        }

        void Bound(IEnumerable<MemberBindingNode> bindings)
        {
            foreach (var binding in bindings)
            {
                switch (binding)
                {
                    case MemberAssignmentNode assignment:
                        Free(assignment.Expression, declared, found);
                        break;
                    case MemberMemberBindingNode nested:
                        Bound(nested.Bindings);
                        break;
                    case MemberListBindingNode list:
                        All([.. list.Initializers.SelectMany(initializer => initializer.Arguments)]);
                        break;
                }
            }
        }

        void All(params IReadOnlyList<ExpressionNode?> nodes)
        {
            foreach (var each in nodes)
            {
                Free(each, declared, found);
            }
        }
    }

    // ---------------------------------------------------------------- tests

    /// <summary><c>x.ShippedAt.HasValue</c>, as the member it is asked of; <c>null</c> for anything else.</summary>
    private static ExpressionNode? HasValue(ExpressionNode node) =>
        Unwrap(node) is MemberNode { Member.Name: nameof(Nullable<int>.HasValue), Expression: { } nullable } member && IsNullable(member.Member.DeclaringType)
            ? nullable
            : null;

    /// <summary>Whether a value the store reads or computes is there: its null test.</summary>
    private static QueryFilter Presence(ExpressionNode nullable, bool present)
    {
        var op = present ? ComparisonOperator.NotEqual : ComparisonOperator.Equal;
        return Path(nullable) is { } member
            ? new ComparisonFilter(member, op, null)
            : new ValueFilter(Read(nullable), op, new ConstantValue(null, typeof(object)));
    }

    /// <summary><c>test ? a : b</c> between tests: whichever the test picks.</summary>
    private static QueryFilter Either(ConditionalNode conditional) =>
        Or(And(Visit(conditional.Test), Visit(conditional.IfTrue)), And(Negate(conditional.Test), Visit(conditional.IfFalse)));

    /// <summary><c>x.Fragile ?? fallback</c> as a test: the flag where there is one, and what stands for its null where there is not.</summary>
    private static QueryFilter Defaulted(BinaryNode defaulted) => Path(defaulted.Left) is { } flag
        ? Or(new ComparisonFilter(flag, ComparisonOperator.Equal, true),
            And(new ComparisonFilter(flag, ComparisonOperator.Equal, null), Visit(defaulted.Right)))
        : new ValueFilter(Read(defaulted), ComparisonOperator.Equal, new ConstantValue(true, typeof(bool)));

    /// <summary>
    ///     A test compared with a known answer, <c>x.ShippedAt.HasValue == false</c>, as the test or its negation; <c>null</c>
    ///     when it is not one, or it can be null itself.
    /// </summary>
    private static QueryFilter? Answered(ExpressionNode test, ComparisonOperator op, ExpressionNode answer) =>
        op is ComparisonOperator.Equal or ComparisonOperator.NotEqual && IsTest(test) && !ReadsRow(answer) && !SetExpressions.Touches(answer)
        && NodeEvaluation.TryValue(answer, out var known) && known is bool expected
            ? expected == (op == ComparisonOperator.Equal) ? Visit(test) : Negate(test)
            : null;

    /// <summary>Whether a node is a test C# answers true or false to, and never null.</summary>
    private static bool IsTest(ExpressionNode node) => Unwrap(node) switch
    {
        BinaryNode { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } => true,
        BinaryNode { NodeType: ExpressionType.Coalesce, Right: var fallback } => Unwrap(fallback) is ConstantNode { Value: bool },
        BinaryNode binary => TryComparison(binary.NodeType, out _),
        UnaryNode { NodeType: ExpressionType.Not, Operand: { } operand } => IsTest(operand),
        ConditionalNode { IfTrue: var first, IfFalse: var second } => (IsTest(first) || IsKnown(first)) && (IsTest(second) || IsKnown(second)),
        MethodCallNode call => IsStringMethod(call.Method)
                               && call.Method.Name is nameof(string.Contains) or nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Equals)
                                   or nameof(string.IsNullOrEmpty) or nameof(string.IsNullOrWhiteSpace),
        var other => HasValue(other) is not null,
    };

    private static bool IsKnown(ExpressionNode node) => Unwrap(node) is ConstantNode { Value: bool };

    // ---------------------------------------------------------------- calls

    /// <summary>A call that is a test of what the store reads or computes, or <c>null</c>.</summary>
    private static QueryFilter? ComputedCall(MethodCallNode call)
    {
        var arguments = call.Arguments ?? [];
        if (IsStringMethod(call.Method))
        {
            return TextCall(call, arguments);
        }

        return call.Method.Name == nameof(Equals) && Compared(call, arguments) is { } sides ? Equal(sides.Left, sides.Right) : null;
    }

    private static QueryFilter? TextCall(MethodCallNode call, IReadOnlyList<ExpressionNode> arguments)
    {
        switch (call.Method.Name)
        {
            case nameof(string.IsNullOrEmpty) or nameof(string.IsNullOrWhiteSpace) when arguments is [var text]:
                return new EmptyTextFilter(Read(text), call.Method.Name == nameof(string.IsNullOrWhiteSpace), call.Method.Name);
            case nameof(string.Equals) when Compared(call, arguments) is { } sides:
                return Equal(sides.Left, sides.Right);
            case nameof(string.Equals) when call.Object is null && arguments is [var left, var right, var comparison] && IgnoresCase(comparison):
                return new ValueFilter(Lower(left), ComparisonOperator.Equal, Lower(right));
            case nameof(string.Equals) when call.Object is { } receiver && arguments is [var value, var comparison] && IgnoresCase(comparison):
                return new ValueFilter(Lower(receiver), ComparisonOperator.Equal, Lower(value));
        }

        TextMatch? match = call.Method.Name switch
        {
            nameof(string.StartsWith) => TextMatch.StartsWith,
            nameof(string.EndsWith) => TextMatch.EndsWith,
            nameof(string.Contains) => TextMatch.Contains,
            _ => null,
        };
        if (match is null || call.Object is not { } tested || arguments is not ([_] or [_, _]))
        {
            return null;
        }

        // The overload that names a comparison: one that ignores case is asked of both texts folded, and an ordinal one is
        // the collation's, as the overload without it is.
        var ignoresCase = arguments.Count == 2 && IgnoresCase(arguments[1]);
        if (arguments.Count == 2 && !ignoresCase)
        {
            return null;
        }

        var (part, whole) = (Read(arguments[0]), Read(tested));
        if (part is ConstantValue { Value: not string } and not ConstantValue { Value: char })
        {
            throw new NotSupportedException($"'{call.Method.Name}' needs a text to look for.");
        }

        return part is ConstantValue { Value: { } known }
            ? !ignoresCase && NeverFolds(whole, new ConstantValue(known.ToString(), typeof(string)))
                ? new ConstantFilter(false)
                : new ValueTextFilter(whole, match.Value, new ConstantValue(known.ToString(), typeof(string)), ignoresCase)
            : new ValueTextFilter(whole, match.Value, part, ignoresCase);
    }

    private static QueryValue Lower(ExpressionNode text) =>
        Read(text) is ConstantValue { Value: null } none ? none
        : new FunctionValue(ValueFunction.Lower, [Read(text)], typeof(string), null, null);

    /// <summary>The two sides of a call that is an equality: <c>a.Equals(b)</c>, <c>string.Equals(a, b)</c>, <c>object.Equals(a, b)</c>.</summary>
    private static (ExpressionNode Left, ExpressionNode Right)? Compared(MethodCallNode call, IReadOnlyList<ExpressionNode> arguments) =>
        call.Object is { } receiver && arguments is [var other] ? (receiver, other)
        : call.Object is null && arguments is [var left, var right] && (IsStringMethod(call.Method) || call.Method.DeclaringType?.Name is "object" or "System.Object")
            ? (left, right)
            : null;

    private static QueryFilter Equal(ExpressionNode left, ExpressionNode right) =>
        Compare(new BinaryNode { NodeType = ExpressionType.Equal, Left = left, Right = right }, ComparisonOperator.Equal);

    /// <summary>What the store computes, among values known beforehand: <c>years.Contains(x.PlacedAt.Year)</c>.</summary>
    private static ValueInFilter Among(QueryValue value, IReadOnlyList<object?> values) => new(value, values);

    // ---------------------------------------------------------------- members

    /// <summary>
    ///     Whether a member is one computed from the value before it and stored nowhere (<c>text.Length</c>, <c>date.Year</c>,
    ///     <c>nullable.HasValue</c>), so a chain through it is no path to a column.
    /// </summary>
    private static bool IsComputed(MemberRef member) =>
        IsNullable(member.DeclaringType) ? member.Name != nameof(Nullable<int>.Value)
        : member.DeclaringType?.Name?.StartsWith("System.Collections.", StringComparison.Ordinal) == true ? member.Name == nameof(ICollection.Count)
        : member.DeclaringType?.Name is { } declaring && (declaring is "string" or "System.String" ? member.Name == nameof(string.Length) : IsDate(declaring));

    /// <summary><c>x.ShippedAt.Value</c>.</summary>
    private static bool IsNullableValue(ExpressionNode node) =>
        Unwrap(node) is MemberNode { Member: { Name: nameof(Nullable<int>.Value), DeclaringType: var declaring } } && IsNullable(declaring);

    private static bool IsDate(string declaring) => declaring is "datetime" or "datetimeoffset" or "DateTime" or "DateTimeOffset"
        || declaring == typeof(DateTime).FullName || declaring == typeof(DateTimeOffset).FullName;

    private static bool IsNullable(TypeRef? type) => type?.Name?.StartsWith("System.Nullable", StringComparison.Ordinal) == true;

    /// <summary>
    ///     Whether a method is one whose meaning the engine knows, so what it computes is a <see cref="FunctionValue" /> (which a
    ///     translation the application maps to its name still replaces). Any other is a function by its name alone.
    /// </summary>
    private static bool IsKnown(MethodRef method) => method.DeclaringType?.Name is { } declaring
        && (IsStringMethod(method) || IsDate(declaring) || IsNullable(method.DeclaringType) || declaring is "decimal" or "System.Decimal"
            || declaring == typeof(Math).FullName || declaring == NodeEvaluation.CastFunctions
            || (declaring == typeof(Db).FullName && method.Name != nameof(Db.Like)));
}
