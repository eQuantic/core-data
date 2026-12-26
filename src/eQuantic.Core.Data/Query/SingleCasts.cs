using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A double cast to a float and compared with a value, written as the range of doubles that read as it
///     (<see cref="SingleRange" />), where a predicate is not read into filters: a driver's translator drops the cast, and a
///     scalar of a set is compared without it.
/// </summary>
/// <param name="covers">Which of the doubles that are cast.</param>
/// <param name="hasInfinities">Whether what reads the expression takes an infinity. Where it may not, what compares with one is known.</param>
internal sealed class SingleCasts(Func<Expression, bool> covers, bool hasInfinities) : ExpressionVisitor
{
    /// <summary>Those the queried set answers: <c>(float)orders.Max(order =&gt; order.Weight)</c>.</summary>
    public static readonly SingleCasts OfSets = new(number =>
        (number is MemberExpression { Expression: { } row } ? row : number) is MethodCallExpression { Method: { IsStatic: true } method } && method.DeclaringType == typeof(Queryable), hasInfinities: false);

    protected override Expression VisitBinary(BinaryExpression node)
    {
        var visited = base.VisitBinary(node);
        return visited is BinaryExpression { Method: null } binary
            ? Ranged(binary.Left, binary.NodeType, binary.Right) ?? Ranged(binary.Right, PredicateNormalizer.Turned(binary.NodeType), binary.Left) ?? binary
            : visited;
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        if (PredicateNormalizer.Membership(visited) is not { } test || Number(test.Item) is not { } number || Values(test.Source) is not { } values)
        {
            return visited;
        }

        var tests = values.Select(value => Ranged(number, ExpressionType.Equal, value)).ToList();
        return tests.TrueForAll(each => each is not null) ? Any(tests!, 0, tests.Count) : visited;
    }

    /// <summary>One of many tests, as deep as their logarithm: what reads the expression calls itself for each level.</summary>
    private static Expression Any(List<Expression> tests, int start, int count) => count switch
    {
        0 => Expression.Constant(false),
        1 => tests[start],
        _ => Expression.OrElse(Any(tests, start, count / 2), Any(tests, start + (count / 2), count - (count / 2))),
    };

    private Expression? Ranged(Expression side, ExpressionType comparison, Expression other) =>
        other is ConstantExpression { Value: var value } && Number(side) is { } number ? Ranged(number, comparison, value) : null;

    private Expression? Ranged(Expression number, ExpressionType comparison, object? value)
    {
        if (value is null)
        {
            // One that takes no null is of a part that may not be there.
            return comparison is ExpressionType.Equal or ExpressionType.NotEqual
                ? Expression.MakeBinary(comparison, number.Type == typeof(double) ? Expression.Convert(number, typeof(double?)) : number, Expression.Constant(null, typeof(double?)))
                : null;
        }

        return comparison switch
        {
            ExpressionType.Equal => Asked(ComparisonOperator.Equal),
            // What is no number is unequal to any, and in no range.
            ExpressionType.NotEqual => Asked(ComparisonOperator.Equal) is { } equal ? Expression.Not(equal) : null,
            ExpressionType.GreaterThan => Asked(ComparisonOperator.GreaterThan),
            ExpressionType.GreaterThanOrEqual => Asked(ComparisonOperator.GreaterThanOrEqual),
            ExpressionType.LessThan => Asked(ComparisonOperator.LessThan),
            ExpressionType.LessThanOrEqual => Asked(ComparisonOperator.LessThanOrEqual),
            _ => null,
        };

        Expression? Asked(ComparisonOperator op) => SingleRange.Of<Expression>(op, value, hasInfinities: true,
            (ordered, bound) => double.IsInfinity(bound) && !hasInfinities ? Known(ordered) : Expression.MakeBinary(ordered switch
            {
                ComparisonOperator.GreaterThan => ExpressionType.GreaterThan,
                ComparisonOperator.GreaterThanOrEqual => ExpressionType.GreaterThanOrEqual,
                ComparisonOperator.LessThan => ExpressionType.LessThan,
                _ => ExpressionType.LessThanOrEqual,
            }, number, Expression.Constant(bound, number.Type)), Expression.AndAlso);

        // No number is past an infinity, and every one is up to it.
        Expression Known(ComparisonOperator ordered) => ordered is ComparisonOperator.GreaterThan or ComparisonOperator.LessThan ? Expression.Constant(false)
            : Nullable.GetUnderlyingType(number.Type) is null ? Expression.Constant(true)
            : Expression.NotEqual(number, Expression.Constant(null, number.Type));
    }

    /// <summary>The double a float is cast from; <c>null</c> for anything else.</summary>
    private Expression? Number(Expression side)
    {
        // Beside a double, and beside a nullable, C# casts it once more.
        while (side is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand: var number } && Bare(side.Type) is { } to
               && (to == typeof(float) || to == typeof(double)))
        {
            if (to == typeof(float) && Bare(number.Type) == typeof(double))
            {
                return covers(number) ? number : null;
            }

            side = number;
        }

        return null;
    }

    private static Type Bare(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    /// <summary>The values of a list the application gave, or wrote in the filter.</summary>
    private static List<object?>? Values(Expression source) => source switch
    {
        ConstantExpression { Value: IEnumerable values and not (string or IQueryable) } => values.Cast<object?>().Distinct().ToList(),
        NewArrayExpression { NodeType: ExpressionType.NewArrayInit } written when written.Expressions.All(each => each is ConstantExpression) =>
            written.Expressions.Select(each => ((ConstantExpression)each).Value).Distinct().ToList(),
        _ => null,
    };
}
