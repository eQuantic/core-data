using System;
using System.Collections.Generic;
using System.Linq;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Query;

/// <summary>A member of the row a predicate tests, used where the model expects a value.</summary>
/// <param name="Path">The member path.</param>
internal sealed record RowMember(string Path);

/// <summary>
///     A member of an enclosing row — the correlation inside a predicate over a set:
///     <c>newer.CustomerId == order.CustomerId</c> reads <c>order</c> from the row the outer predicate tests.
/// </summary>
/// <param name="Parameter">The identity of the lambda parameter the member is read from.</param>
/// <param name="Path">The member path.</param>
internal sealed record ParameterMember(int Parameter, string Path);

/// <summary>What a predicate asks of a set.</summary>
internal enum SetTest
{
    /// <summary><c>set.Any()</c> or <c>set.Any(p)</c>.</summary>
    Any,

    /// <summary><c>set.All(p)</c>.</summary>
    All,

    /// <summary><c>set.Contains(value)</c>, usually after a <c>Select</c> of one member.</summary>
    Contains,
}

/// <summary>
///     A predicate over a set of the read's own recording — <c>orders.Any(newer =&gt; …)</c>. The set is kept as the
///     node chain it was written as, rooted at a constant holding a query of the recording; the provider translates
///     it like any other chain, so it carries exactly what the customization received.
/// </summary>
internal sealed class SetFilter(SetTest test, ExpressionNode set, LambdaNode? predicate, object? value) : QueryFilter
{
    /// <summary>What is asked of the set.</summary>
    public SetTest Test { get; } = test;

    /// <summary>The set: a constant holding a query of the recording, or a chain of calls over one.</summary>
    public ExpressionNode Set { get; } = set;

    /// <summary>The predicate of <c>Any(p)</c> or <c>All(p)</c>; null for <c>Any()</c> and <c>Contains</c>.</summary>
    public LambdaNode? Predicate { get; } = predicate;

    /// <summary>
    ///     The value <c>Contains</c> looks for: a constant, a <see cref="RowMember" /> or a
    ///     <see cref="ParameterMember" />.
    /// </summary>
    public object? Value { get; } = value;
}

/// <summary>A scalar a set yields.</summary>
internal enum SetScalarKind
{
    /// <summary><c>Count()</c> / <c>Count(p)</c>.</summary>
    Count,

    /// <summary><c>LongCount()</c> / <c>LongCount(p)</c>.</summary>
    LongCount,

    /// <summary><c>Max()</c> / <c>Max(k)</c>.</summary>
    Max,

    /// <summary><c>Min()</c> / <c>Min(k)</c>.</summary>
    Min,

    /// <summary><c>Sum()</c> / <c>Sum(k)</c>.</summary>
    Sum,

    /// <summary><c>Average()</c> / <c>Average(k)</c>.</summary>
    Average,

    /// <summary><c>First().Member</c>, <c>FirstOrDefault().Member</c>.</summary>
    First,

    /// <summary><c>Last().Member</c>, <c>LastOrDefault().Member</c>.</summary>
    Last,
}

/// <summary>A scalar computed over a set of the read's own recording.</summary>
internal sealed class SetScalar(SetScalarKind kind, ExpressionNode set, LambdaNode? argument, string? member)
{
    /// <summary>The scalar.</summary>
    public SetScalarKind Kind { get; } = kind;

    /// <summary>The set the scalar is computed over.</summary>
    public ExpressionNode Set { get; } = set;

    /// <summary>The predicate of <c>Count(p)</c>, or the selector of <c>Max(k)</c> and its kin; null without one.</summary>
    public LambdaNode? Argument { get; } = argument;

    /// <summary>The member read from the row <c>First</c> or <c>Last</c> picks.</summary>
    public string? Member { get; } = member;
}

/// <summary>
///     A scalar of a set compared to a value: <c>orders.Count(...) &gt; 1</c>,
///     <c>order.PlacedAt == orders.Where(...).Max(...)</c>. The scalar is always on the left; the right is a
///     constant, a <see cref="RowMember" />, a <see cref="ParameterMember" /> or another <see cref="SetScalar" />.
/// </summary>
internal sealed class SetComparisonFilter(SetScalar scalar, ComparisonOperator op, object? value) : QueryFilter
{
    /// <summary>The scalar.</summary>
    public SetScalar Scalar { get; } = scalar;

    /// <summary>The comparison, read as <c>scalar op value</c>.</summary>
    public ComparisonOperator Operator { get; } = op;

    /// <summary>The compared value.</summary>
    public object? Value { get; } = value;
}

/// <summary>
///     The negation of an ordered comparison whose two sides the store reads: <c>!(newer.ShippedAt &gt; order.ShippedAt)</c>.
///     C# answers false to the comparison when a side is null, so its negation holds then, which the reversed comparison
///     alone would not say.
/// </summary>
/// <param name="reversed">The comparison reversed (<c>newer.ShippedAt &lt;= order.ShippedAt</c>).</param>
internal sealed class NegatedOrderFilter(QueryFilter reversed) : QueryFilter
{
    /// <summary>The comparison reversed.</summary>
    public QueryFilter Reversed { get; } = reversed;
}

/// <summary>
///     Recognises the shapes of a predicate that range over a set of the read's own recording. Recognition is
///     structural and cheap: nothing is evaluated, and a predicate that touches no recorded set is never matched.
/// </summary>
internal static class SetExpressions
{
    private const string Queryable = "System.Linq.Queryable";

    /// <summary>The <c>Queryable</c> operators that turn a set into another set of the same rows' shape.</summary>
    private static readonly HashSet<string> SetOperators = new(StringComparer.Ordinal)
    {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Skip", "Take", "Distinct",
        "DistinctBy", "Reverse", "TakeWhile", "SkipWhile", "TakeLast", "SkipLast", "Concat", "Union", "Intersect",
        "Except", "Select", "AsQueryable", "Cast", "OfType",
    };

    /// <summary>Whether the node is a set of a recording: a constant holding a recorded query, or operators over one.</summary>
    public static bool IsSet(ExpressionNode node)
    {
        node = NodeEvaluation.Unwrap(node);
        return node switch
        {
            ConstantNode { Value: IRecordedQuery } => true,
            MethodCallNode { Object: null, Arguments: [var source, ..] } call
                when IsQueryable(call) && SetOperators.Contains(call.Method.Name) => IsSet(source),
            _ => false,
        };
    }

    /// <summary>Recognises a predicate over a set: <c>Any</c>, <c>All</c> or <c>Contains</c> called on one.</summary>
    public static bool TryFilter(MethodCallNode call, Func<ExpressionNode, object?> operand, out QueryFilter filter)
    {
        filter = null!;
        if (!IsQueryable(call) || call.Object is not null || call.Arguments is not [var source, ..] || !IsSet(source))
        {
            return false;
        }

        switch (call.Method.Name, call.Arguments.Count)
        {
            case ("Any", 1):
                filter = new SetFilter(SetTest.Any, source, null, null);
                return true;
            case ("Any", 2):
                filter = new SetFilter(SetTest.Any, source, Lambda(call.Arguments[1]), null);
                return true;
            case ("All", 2):
                filter = new SetFilter(SetTest.All, source, Lambda(call.Arguments[1]), null);
                return true;
            case ("Contains", 2):
                filter = new SetFilter(SetTest.Contains, source, null, operand(call.Arguments[1]));
                return true;
            default:
                throw new NotSupportedException(
                    $"'{call.Method.Name}' over the queried set has no translation; Any, All, Contains, Count, " +
                    "LongCount, Max, Min, Sum, Average and First().Member do.");
        }
    }

    /// <summary>Recognises a scalar of a set: an aggregate called on one, or a member of the row First or Last picks.</summary>
    public static bool TryScalar(ExpressionNode node, out SetScalar scalar)
    {
        scalar = null!;
        node = NodeEvaluation.Unwrap(node);

        if (node is MemberNode { Expression: { } picked } member
            && NodeEvaluation.Unwrap(picked) is MethodCallNode { Object: null, Arguments: [var pickedFrom, ..] } pick
            && IsQueryable(pick) && IsSet(pickedFrom))
        {
            var kind = pick.Method.Name switch
            {
                "First" or "FirstOrDefault" => SetScalarKind.First,
                "Last" or "LastOrDefault" => SetScalarKind.Last,
                _ => throw new NotSupportedException(
                    $"'{pick.Method.Name}' over the queried set has no translation; First and Last do."),
            };

            // First(p) is Where(p).First(): the predicate narrows the set the row is picked from.
            var argument = pick.Arguments.Count == 2 ? Lambda(pick.Arguments[1]) : null;
            scalar = new SetScalar(kind, pickedFrom, argument, member.Member.Name);
            return true;
        }

        if (node is not MethodCallNode { Object: null, Arguments: [var source, ..] } call
            || !IsQueryable(call) || !IsSet(source))
        {
            return false;
        }

        var aggregate = call.Method.Name switch
        {
            "Count" => SetScalarKind.Count,
            "LongCount" => SetScalarKind.LongCount,
            "Max" => SetScalarKind.Max,
            "Min" => SetScalarKind.Min,
            "Sum" => SetScalarKind.Sum,
            "Average" => SetScalarKind.Average,
            _ => (SetScalarKind?)null,
        };

        if (aggregate is null)
        {
            return false;
        }

        var selector = call.Arguments.Count == 2 ? Lambda(call.Arguments[1]) : null;
        scalar = new SetScalar(aggregate.Value, source, selector, null);
        return true;
    }

    /// <summary>Whether the node reaches a recorded set anywhere inside it — the shapes that can never run per row.</summary>
    public static bool Touches(ExpressionNode? node) => node switch
    {
        null => false,
        ConstantNode { Value: IRecordedQuery } => true,
        ConstantNode => false,
        ParameterNode => false,
        MemberNode member => Touches(member.Expression),
        UnaryNode unary => Touches(unary.Operand),
        BinaryNode binary => Touches(binary.Left) || Touches(binary.Right),
        LambdaNode lambda => Touches(lambda.Body),
        ConditionalNode conditional => Touches(conditional.Test) || Touches(conditional.IfTrue) || Touches(conditional.IfFalse),
        MethodCallNode call => Touches(call.Object) || (call.Arguments?.Any(Touches) ?? false),
        InvocationNode invocation => Touches(invocation.Expression) || (invocation.Arguments?.Any(Touches) ?? false),
        NewNode creation => creation.Arguments?.Any(Touches) ?? false,
        NewArrayNode array => array.Expressions?.Any(Touches) ?? false,
        TypeBinaryNode test => Touches(test.Expression),
        IndexNode index => Touches(index.Object) || index.Arguments.Any(Touches),
        _ => false,
    };

    /// <summary>The lambda a quoted operator argument carries.</summary>
    public static LambdaNode Lambda(ExpressionNode argument) => NodeEvaluation.Unwrap(argument) switch
    {
        UnaryNode { NodeType: System.Linq.Expressions.ExpressionType.Quote, Operand: LambdaNode quoted } => quoted,
        LambdaNode lambda => lambda,
        _ => throw new NotSupportedException("A set operator's argument must be a lambda."),
    };

    /// <summary>Whether the call is one of <c>System.Linq.Queryable</c>'s operators.</summary>
    public static bool IsQueryable(MethodCallNode call) => call.Method.DeclaringType?.Name == Queryable;
}
