using System;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Reads the key of an order (<c>x =&gt; x.Price * x.Quantity</c>) as what a store sorts by, the same for every one: a
///     member, a member of a row the entity references, or what is computed from them.
/// </summary>
internal static class SortKey
{
    /// <summary>
    ///     The value an order sorts by, or <c>null</c> when its key reads nothing of the row, and so orders nothing: a
    ///     <see cref="ColumnValue" /> for a member, a <see cref="RelatedValue" /> for a referenced row's, any other for a key the
    ///     store has to compute. A cast that changes no number comes off, and one that may is part of the key.
    /// </summary>
    /// <param name="selector">The key.</param>
    /// <param name="relations">The model's relations, for a store that reads a referenced row in the same statement.</param>
    /// <exception cref="NotSupportedException">No store computes the key.</exception>
    public static QueryValue? Read(LambdaExpression selector, ValueRelations? relations = null)
    {
        // Normalized, what the application computes is a value already.
        RefuseDrawnAnew(selector.Body);
        var key = PredicateNormalizer.Normalize(selector);
        return Read(key.Body, ValueScope.Of(key.Parameters[0]) with { Relations = relations });
    }

    /// <summary>The value an order sorts by, its key already normalized.</summary>
    /// <param name="key">The key.</param>
    /// <param name="scope">The rows it may read.</param>
    public static QueryValue? Read(Expression key, ValueScope scope)
    {
        RefuseDrawnAnew(key);
        if (!key.ReadsParameter())
        {
            return null;
        }

        // A key of no type of its own (x => (object)x.Total) is what it holds.
        while (key is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs, Method: null } held
               && !held.Type.IsValueType && held.Type.IsAssignableFrom(held.Operand.Type))
        {
            key = held.Operand;
        }

        var value = ValueInterpreter.Interpret(key, scope);
        while (value is WidenedValue { KeepsTheNumber: true } widened)
        {
            value = widened.Operand;
        }

        return value;
    }

    /// <summary>Whether a key says nothing of the rows it orders: a constant, or a value of the application's.</summary>
    /// <param name="selector">The key.</param>
    public static bool OrdersNothing(LambdaExpression selector) =>
        Nothings.GetValue(selector, static key => new StrongBox<bool>(!key.Body.ReadsParameter() && DrawnAnew.In(key.Body) is null)).Value;

    // Asked for each parent an include pages, and one answer for the key.
    private static readonly ConditionalWeakTable<LambdaExpression, StrongBox<bool>> Nothings = new();

    /// <summary>The path of the member an order sorts by, or <c>null</c> when its key is not one.</summary>
    /// <param name="selector">The key.</param>
    public static string? Member(LambdaExpression selector)
    {
        try
        {
            return Read(selector) is ColumnValue member ? member.Path : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void RefuseDrawnAnew(Expression key)
    {
        if (DrawnAnew.In(key) is { } drawn)
        {
            throw new NotSupportedException($"'{drawn}' is another value for each row, which a store is not asked for");
        }
    }

    /// <summary>
    ///     A recorded query whose orders still say which of their keys are drawn anew for each row: the node model holds what
    ///     reads no row as the value it has once, and a constant orders nothing.
    /// </summary>
    /// <param name="query">The query.</param>
    public static Expression KeepDrawn(Expression query) => new DrawnKeys().Visit(query);

    /// <summary>What answers another value each time it is asked: read as a constant, it would order nothing where C# shuffles.</summary>
    private sealed class DrawnAnew : ExpressionVisitor
    {
        private string? _found;

        public static string? In(Expression key)
        {
            var visitor = new DrawnAnew();
            visitor.Visit(key);
            return visitor._found;
        }

        public static string? Name(MethodCallExpression node) =>
            node.Method.DeclaringType is { } type
            && ((type == typeof(Guid) && node.Method.Name is nameof(Guid.NewGuid) or "CreateVersion7") || typeof(Random).IsAssignableFrom(type))
                ? $"{type.Name}.{node.Method.Name}"
                : null;

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            _found ??= node.Method.Name == nameof(Drawn) && node.Method.DeclaringType == typeof(SortKey) ? (string?)node.Arguments[1].GetValue() : Name(node);
            return base.VisitMethodCall(node);
        }
    }

    /// <summary>Makes what an order's key draws a call on the row, which the node model keeps.</summary>
    private sealed class DrawnKeys : ExpressionVisitor
    {
        private ParameterExpression? _row;

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (_row is not null)
            {
                return DrawnAnew.Name(node) is { } name
                    ? Expression.Convert(Expression.Call(typeof(SortKey), nameof(Drawn), null, Expression.Convert(_row, typeof(object)), Expression.Constant(name)), node.Type)
                    : base.VisitMethodCall(node);
            }

            if (node.Method.DeclaringType != typeof(Queryable)
                || node.Method.Name is not (nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
                || node.Arguments[1] is not UnaryExpression { Operand: LambdaExpression key })
            {
                return base.VisitMethodCall(node);
            }

            var source = Visit(node.Arguments[0])!;
            _row = key.Parameters[0];
            var kept = Visit(key.Body);
            _row = null;
            return node.Update(null, [source, Expression.Quote(Expression.Lambda(key.Type, kept, key.Parameters)), .. node.Arguments.Skip(2)]);
        }
    }

    /// <summary>Stands for a value drawn for a row; no translation computes it, and none runs it.</summary>
    /// <param name="row">The row.</param>
    /// <param name="name">What draws the value.</param>
    private static object? Drawn(object? row, string name) => throw new NotSupportedException($"'{name}' of {row} is for the application to draw.");
}
