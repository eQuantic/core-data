using System.Linq.Expressions;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     A condition over a group as C# answers it. MongoDB's order places null below every value, so a maximum of no value
///     is less than 3 there, and its negation fails; C# answers false to the comparison, and true to the negation.
/// </summary>
internal static class MongoGroupConditions
{
    /// <summary>
    ///     The condition with each ordered comparison that a null would pass asking for a value first:
    ///     <c>g.Max(x =&gt; x.Weight) != null &amp;&amp; g.Max(x =&gt; x.Weight) &lt;= 3</c>. The same instance when there is none.
    /// </summary>
    /// <typeparam name="TExpression">The condition's type.</typeparam>
    /// <param name="having">The condition.</param>
    public static TExpression AnswerNulls<TExpression>(TExpression having) where TExpression : Expression =>
        (TExpression)new ValueFirst().Visit(having);

    private sealed class ValueFirst : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            // The side a null would pass on: the lesser one.
            var lesser = node.NodeType switch
            {
                ExpressionType.LessThan or ExpressionType.LessThanOrEqual => node.Left,
                ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual => node.Right,
                _ => null,
            };
            if (lesser is null || !CanBeNull(lesser))
            {
                return base.VisitBinary(node);
            }

            if (!lesser.ReadsParameter())
            {
                return lesser.GetValue() is null ? Expression.Constant(false) : base.VisitBinary(node);
            }

            return Expression.AndAlso(Expression.NotEqual(lesser, Expression.Constant(null, lesser.Type)), node);
        }

        /// <summary>Whether a side is of a nullable type, and not only made one to be compared with another (<c>g.Count()</c> with an <c>int?</c>).</summary>
        private static bool CanBeNull(Expression side)
        {
            while (Nullable.GetUnderlyingType(side.Type) is not null)
            {
                if (side is not UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
                {
                    return true;
                }

                side = conversion.Operand;
            }

            return false;
        }
    }
}
