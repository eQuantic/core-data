using System;
using System.ComponentModel;
using System.Linq.Expressions;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Rewrites a filter into the shape every LINQ provider reads, before an expression is handed to a driver or compiled
///     for client-side evaluation. An array's <c>Contains</c>, which C# 14 binds to a span no translator knows, becomes
///     <c>Enumerable.Contains</c>. A predicate's captured values are written in, and a clause they settle decides or goes
///     away: <c>name == null || x.Name == name</c> is no filter at all when <c>name</c> is null, and the comparison alone
///     when it is not.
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
        (TExpression)new Predicates(keep).Visit(((Expression)expression).ReplaceSpans());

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
    ///     Compiles a residual conjunct (one the store could not express) for client-side evaluation, with the member texts it
    ///     tests read as the stores read them: a member that is null fails a text test (<c>x.Name.Equals(v, comparison)</c>,
    ///     <c>StartsWith</c>, <c>EndsWith</c>, <c>Contains</c>) and stays null when folded (<c>x.Name.ToLower()</c>), instead of
    ///     throwing. So <c>x.Name.ToLower() != v</c> keeps the rows whose member is null on a store that evaluates it in memory,
    ///     as <c>x.Name != v</c> does and as the stores that push it down do. An ordered comparison of an enum with a member
    ///     marked <c>[UnknownLabel]</c> compares by the members that satisfy it (<see cref="EnumOrder.RewriteComparisons" />):
    ///     that member stands for a label this version does not declare, which has no rank, so no ordered comparison matches it
    ///     in memory either, and a comparison with it is refused.
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <param name="predicate">The residual conjunct.</param>
    public static Func<T, bool> CompileResidual<T>(LambdaExpression predicate) =>
        ((Expression<Func<T, bool>>)NullSafe(predicate)).Compile();

    /// <summary>
    ///     The expression with what <see cref="CompileResidual{T}" /> says of the texts and the enums it tests, for a predicate
    ///     that runs inside a query over rows in memory.
    /// </summary>
    /// <param name="expression">An expression to run in memory.</param>
    internal static Expression NullSafe(Expression expression) =>
        new NullSafeText().Visit(EnumOrder.RewriteComparisons(expression, HasUnknownLabel));

    private static bool HasUnknownLabel(Type enumType) => Modeling.EnumLabels.Unknown(enumType) is not null;

    private sealed class NullSafeText : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node);
            if (visited.Method.DeclaringType != typeof(string) || visited.Object is not { } receiver || !ReadsMember(receiver))
            {
                return visited;
            }

            var isNull = Expression.Equal(receiver, Expression.Constant(null, typeof(string)));
            return visited.Method.Name switch
            {
                nameof(string.ToLower) or nameof(string.ToLowerInvariant) or nameof(string.ToUpper) or nameof(string.ToUpperInvariant)
                    when visited.Type == typeof(string) => Expression.Condition(isNull, Expression.Constant(null, typeof(string)), visited),
                nameof(string.Equals) or nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
                    when visited.Type == typeof(bool) => Expression.AndAlso(Expression.Not(isNull), visited),
                _ => visited,
            };
        }

        /// <summary>Whether the receiver is a member read off a parameter (or a text folded from one), which a row may hold null.</summary>
        private static bool ReadsMember(Expression receiver) =>
            receiver is MemberExpression { Expression: not null } member && Rooted(member.Expression)
            || receiver is ConditionalExpression { IfFalse: MethodCallExpression folded } && folded.Object is { } inner && ReadsMember(inner);

        private static bool Rooted(Expression expression) => expression switch
        {
            ParameterExpression => true,
            MemberExpression { Expression: { } inner } => Rooted(inner),
            UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } conversion => Rooted(conversion.Operand),
            _ => false,
        };
    }

    /// <summary>Settles each predicate of an expression (a lambda that answers a <c>bool</c>); the rest stays as it is.</summary>
    private sealed class Predicates(Func<Expression, bool>? keep) : ExpressionVisitor
    {
        protected override Expression VisitLambda<T>(Expression<T> node) =>
            node.ReturnType == typeof(bool) ? Settle.Instance.Visit(node.EvaluateValues(keep)) : base.VisitLambda(node);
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
