using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Rewrites a filter into the shape every LINQ provider reads, before an expression is handed to a driver or compiled
///     for client-side evaluation. An array's <c>Contains</c>, which C# 14 binds to a span no translator knows, becomes
///     <c>Enumerable.Contains</c>, without the comparer it is given for a type that has no equality of its own (an enum), which
///     is none. A predicate's captured values are written in, and a clause they settle decides or goes
///     away: <c>name == null || x.Name == name</c> is no filter at all when <c>name</c> is null, and the comparison alone
///     when it is not. A float beside a value of a double (<c>x.Draft &gt; 0.1</c>) is compared with the float that answers the
///     same, so that a store compares two of one type, over the column's own index.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PredicateNormalizer
{
    /// <summary>The expression with its predicates settled (the same instance when there is nothing to rewrite).</summary>
    /// <param name="expression">An expression: a predicate, a projection, or a whole query.</param>
    public static TExpression Normalize<TExpression>(TExpression expression) where TExpression : Expression =>
        Normalize(expression, keep: null);

    /// <summary>The expression with its predicates settled (the same instance when there is nothing to rewrite).</summary>
    /// <param name="expression">An expression: a predicate, a projection, or a whole query.</param>
    /// <param name="keep">
    ///     Tells an expression that has no value here although it reads no row: a function only the store runs, which stays
    ///     as it is written.
    /// </param>
    public static TExpression Normalize<TExpression>(TExpression expression, Func<Expression, bool>? keep) where TExpression : Expression =>
        (TExpression)NoComparer.Instance.Visit(new Predicates(keep).Visit(((Expression)expression).ReplaceSpans()));

    /// <summary>The expression without the clauses that are known (<c>true &amp;&amp; x</c> is <c>x</c>, <c>!false</c> is <c>true</c>).</summary>
    /// <param name="expression">A predicate's body, its values already written in.</param>
    public static Expression Settled(Expression expression) => Settle.Instance.Visit(expression);

    /// <summary>
    ///     Whether an expression calls a method the assembly of <paramref name="driver" /> declares: what a driver's
    ///     translator reads, and throws anywhere else.
    /// </summary>
    /// <param name="expression">An expression.</param>
    /// <param name="driver">A type of the driver.</param>
    public static bool IsStoreFunction(Expression expression, Type driver) =>
        expression is MethodCallExpression call && call.Method.DeclaringType?.Assembly == driver.Assembly;

    /// <summary>
    ///     Compiles a residual conjunct (one the store could not express) for client-side evaluation, with the nulls it meets
    ///     read as the stores read them: a member that is null fails a text test (<c>x.Name.Equals(v, comparison)</c>,
    ///     <c>StartsWith</c>, <c>EndsWith</c>, <c>Contains</c>), and what is computed from it is null (<c>x.Name.ToLower()</c>,
    ///     <c>x.Name.Length</c>, <c>x.ShippedAt.Value.Year</c>), instead of throwing. So <c>x.Name.ToLower() != v</c> keeps the
    ///     rows whose member is null on a store that evaluates it in memory, as <c>x.Name != v</c> does and as the stores that
    ///     push it down do. An ordered comparison of an enum with a member
    ///     marked <c>[UnknownLabel]</c> compares by the members that satisfy it (<see cref="EnumOrder.RewriteComparisons" />):
    ///     that member stands for a label this version does not declare, which has no rank, so no ordered comparison matches it
    ///     in memory either, and a comparison with it is refused.
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <param name="predicate">The residual conjunct.</param>
    public static Func<T, bool> CompileResidual<T>(LambdaExpression predicate) =>
        ((Expression<Func<T, bool>>)NullSafe(predicate)).Compile();

    /// <summary>
    ///     The expression with what <see cref="CompileResidual{T}" /> says of the nulls and the enums it tests, for a predicate
    ///     that runs inside a query over rows in memory.
    /// </summary>
    /// <param name="expression">An expression to run in memory.</param>
    internal static Expression NullSafe(Expression expression) =>
        NullPropagation.Apply(EnumOrder.RewriteComparisons(expression, HasUnknownLabel));

    private static bool HasUnknownLabel(Type enumType) => Modeling.EnumLabels.Unknown(enumType) is not null;

    /// <summary>The list and the value of a <c>Contains</c> with no comparer; <c>null</c> for anything else.</summary>
    internal static (Expression Source, Expression Item)? Membership(Expression node)
    {
        if (node is not MethodCallExpression { Method.Name: nameof(Enumerable.Contains) } call)
        {
            return null;
        }

        Expression[] operands = call.Object is { } list ? [list, .. call.Arguments] : [.. call.Arguments];
        return operands.Length == 2 || operands is [_, _, ConstantExpression { Value: null }] ? (operands[0], operands[1]) : null;
    }

    /// <summary>A comparison read from its other side.</summary>
    internal static ExpressionType Turned(ExpressionType comparison) => comparison switch
    {
        ExpressionType.LessThan => ExpressionType.GreaterThan,
        ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
        ExpressionType.GreaterThan => ExpressionType.LessThan,
        ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
        _ => comparison,
    };

    /// <summary><c>Enumerable.Contains(values, item, null)</c> as <c>Enumerable.Contains(values, item)</c>, which translators know.</summary>
    private sealed class NoComparer : ExpressionVisitor
    {
        public static readonly NoComparer Instance = new();

        private static readonly MethodInfo Contains = typeof(Enumerable).GetMethods()
            .Single(method => method.Name == nameof(Enumerable.Contains) && method.GetParameters().Length == 2);

        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            base.VisitMethodCall(node) switch
            {
                MethodCallExpression { Method.Name: nameof(Enumerable.Contains), Arguments: [var values, var item, ConstantExpression { Value: null }] } call
                    when call.Method.DeclaringType == typeof(Enumerable) => Expression.Call(Contains.MakeGenericMethod(call.Method.GetGenericArguments()), values, item),
                var visited => visited,
            };
    }

    /// <summary>Settles each predicate of an expression (a lambda that answers a <c>bool</c>); the rest stays as it is.</summary>
    private sealed class Predicates(Func<Expression, bool>? keep) : ExpressionVisitor
    {
        protected override Expression VisitLambda<T>(Expression<T> node) =>
            node.ReturnType == typeof(bool) ? Settle.Instance.Visit(SingleCasts.OfSets.Visit(Singles.Instance.Visit(node.EvaluateValues(keep)))) : base.VisitLambda(node);
    }

    /// <summary>
    ///     A float C# widens beside a value of a double, as the comparison of floats that answers the same. Between two floats next
    ///     to each other there is no third, so <c>x &gt; 0.1</c>, whose nearest float is above it, is <c>x &gt;= 0.1f</c>, and nothing
    ///     equals a double that is no float.
    /// </summary>
    private sealed class Singles : ExpressionVisitor
    {
        public static readonly Singles Instance = new();

        private static readonly MethodInfo Contains = typeof(Enumerable).GetMethods()
            .Single(method => method.Name == nameof(Enumerable.Contains) && method.GetParameters().Length == 2).MakeGenericMethod(typeof(float));

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var visited = base.VisitBinary(node);
            return visited is BinaryExpression { Method: null } binary
                ? Beside(binary.Left, binary.NodeType, binary.Right) ?? Beside(binary.Right, Turned(binary.NodeType), binary.Left) ?? binary
                : visited;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = base.VisitMethodCall(node);
            return Membership(visited) is { } test && Doubles(test.Source) is { } values && Widened(test.Item) is { } single && single.Type == typeof(float)
                ? Expression.Call(Contains, Expression.Constant(values.Where(value => (float)value == value || double.IsNaN(value)).Select(value => (float)value).ToArray()), single)
                : visited;
        }

        /// <summary>The values of a list the application gave, or wrote in the filter.</summary>
        private static IEnumerable<double>? Doubles(Expression source) => source switch
        {
            ConstantExpression { Value: IEnumerable<double> values } => values,
            NewArrayExpression { NodeType: ExpressionType.NewArrayInit } written when written.Type == typeof(double[]) && written.Expressions.All(each => each is ConstantExpression) =>
                written.Expressions.Select(each => (double)((ConstantExpression)each).Value!),
            _ => null,
        };

        private static Expression? Beside(Expression side, ExpressionType comparison, Expression other)
        {
            if (Widened(side) is not { } single || other is not ConstantExpression { Value: double value } || double.IsNaN(value))
            {
                return null;
            }

            var nearest = double.IsInfinity(value) ? (float)value : (float)Math.Clamp(value, float.MinValue, float.MaxValue);
            ExpressionType? same = comparison switch
            {
                ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                    or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual when nearest == value => comparison,
                ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual => nearest > value ? ExpressionType.GreaterThanOrEqual : ExpressionType.GreaterThan,
                ExpressionType.LessThan or ExpressionType.LessThanOrEqual => nearest > value ? ExpressionType.LessThan : ExpressionType.LessThanOrEqual,
                _ => null,
            };
            return same is { } type ? Expression.MakeBinary(type, single, Expression.Constant(nearest, single.Type))
                : comparison is ExpressionType.Equal or ExpressionType.NotEqual ? Expression.Constant(comparison == ExpressionType.NotEqual)
                : null;
        }

        private static Expression? Widened(Expression side) =>
            WithoutNullable(side) is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand: var single }
            && (Nullable.GetUnderlyingType(side.Type) ?? side.Type) == typeof(double) && (Nullable.GetUnderlyingType(single.Type) ?? single.Type) == typeof(float)
                ? single
                : null;

        /// <summary>A number under the cast to its own nullable, which C# writes around one it compares with a nullable.</summary>
        private static Expression WithoutNullable(Expression number) =>
            number is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand: var bare }
            && Nullable.GetUnderlyingType(number.Type) == bare.Type
                ? bare
                : number;
    }

    /// <summary>
    ///     Drops the clauses that are known on either side of an operator. C# runs the left one first, so
    ///     <c>x.IsLate() || true</c> stays as it is for it; a store has no order, and answers <c>true</c>.
    /// </summary>
    private sealed class Settle : ExpressionVisitor
    {
        public static readonly Settle Instance = new();

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var visited = base.VisitBinary(node);
            if (visited is not BinaryExpression { Method: null } binary || binary.Type != typeof(bool) || binary.Left.Type != typeof(bool))
            {
                return visited;
            }

            bool? neutral = binary.NodeType switch
            {
                ExpressionType.AndAlso or ExpressionType.And => true,
                ExpressionType.OrElse or ExpressionType.Or => false,
                _ => null,
            };
            if (neutral is null)
            {
                return binary;
            }

            if (binary.Left is ConstantExpression { Value: bool left })
            {
                return left == neutral ? binary.Right : binary.Left;
            }

            return binary.Right is ConstantExpression { Value: bool right } ? (right == neutral ? binary.Left : binary.Right) : binary;
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            var visited = base.VisitUnary(node);
            return visited is UnaryExpression { NodeType: ExpressionType.Not, Method: null, Operand: ConstantExpression { Value: bool known } }
                ? Expression.Constant(!known)
                : visited;
        }
    }
}
