using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
        if (Settled(selector) is not { } settled)
        {
            return null;
        }

        // Normalized, what the application computes is a value already.
        RefuseDrawnAnew(settled.Body);
        var key = PredicateNormalizer.Normalize(settled);
        return Read(key.Body, ValueScope.Of(key.Parameters[0]) with { Relations = relations });
    }

    /// <summary>The value an order sorts by, its key already normalized.</summary>
    /// <param name="key">The key.</param>
    /// <param name="scope">The rows it may read.</param>
    public static QueryValue? Read(Expression key, ValueScope scope)
    {
        key = Settled(key, [scope.Row, .. scope.Enclosing.Keys]);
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
    public static bool OrdersNothing(LambdaExpression selector) => Settled(selector) is null;

    /// <summary>
    ///     The key with what the application decides in it decided, or <c>null</c> when that leaves nothing of the row: of
    ///     <c>x =&gt; byName ? x.Name : x.Code</c>, the member chosen, which a store orders by as by any other.
    /// </summary>
    /// <param name="selector">The key.</param>
    public static LambdaExpression? Settled(LambdaExpression selector)
    {
        var body = Settled(selector.Body, selector.Parameters);
        return !body.ReadsParameter() && DrawnAnew.In(body) is null ? null
            : ReferenceEquals(body, selector.Body) ? selector
            : Expression.Lambda(body, selector.Parameters);
    }

    /// <summary>
    ///     The key of a read's last order without a cast between numbers around a member: no order after it tells the rows apart
    ///     that the cast makes one, so theirs may be the member's own, which an index serves.
    /// </summary>
    /// <param name="selector">The key.</param>
    public static LambdaExpression WithoutCast(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } cast)
        {
            var (from, to) = (Nullable.GetUnderlyingType(cast.Operand.Type) ?? cast.Operand.Type, Nullable.GetUnderlyingType(cast.Type) ?? cast.Type);
            if (from != to && to.IsValueType && !ValueInterpreter.Converts(cast) && !(from.IsEnum && ValueInterpreter.Integral(to)))
            {
                // Not between numbers: the order of what it gives is not the member's (a char's number is not its text).
                return selector;
            }

            body = cast.Operand;
        }

        if (ReferenceEquals(body, selector.Body))
        {
            return selector;
        }

        var member = Expression.Lambda(body, selector.Parameters);
        return Member(member) is null ? selector : member;
    }

    /// <summary>The key without the casts around it.</summary>
    /// <param name="selector">The key.</param>
    public static LambdaExpression Unconverted(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } cast)
        {
            body = cast.Operand;
        }

        return ReferenceEquals(body, selector.Body) ? selector : Expression.Lambda(body, selector.Parameters);
    }

    /// <summary>The path of the member an order sorts by, or <c>null</c> when its key is not one.</summary>
    /// <param name="selector">The key.</param>
    /// <param name="asDoubles">Whether the store holds every number as a double, so that a cast to one, or to a decimal, is the member.</param>
    public static string? Member(LambdaExpression selector, bool asDoubles = false) =>
        (Value(selector), asDoubles) switch
        {
            (ColumnValue member, _) => member.Path,
            (WidenedValue { Rounds: false, Operand: ColumnValue member }, true) => member.Path,
            _ => null,
        };

    private static QueryValue? Value(LambdaExpression selector)
    {
        try
        {
            return Read(selector);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static Expression Settled(Expression key, IReadOnlyCollection<ParameterExpression> rows)
    {
        // A member, as most keys are, holds nothing to settle.
        if (key is MemberExpression { Expression: ParameterExpression })
        {
            return key;
        }

        var choices = new Choices(rows);
        key = choices.Visit(key);
        return key.Type == typeof(bool) && key.ReadsParameter() && choices.Settle(key) is { } settled && (settled is MemberExpression || !settled.ReadsParameter()) ? settled : key;
    }

    /// <summary>Whether a key is another value each time it is asked for (<c>x =&gt; Guid.NewGuid()</c>).</summary>
    /// <param name="selector">The key.</param>
    public static bool IsDrawnAnew(LambdaExpression selector) => DrawnAnew.In(selector.Body) is not null;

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

    /// <summary>Puts in the place of a choice the side it takes, where what decides it is known before the row is read.</summary>
    private sealed class Choices(IReadOnlyCollection<ParameterExpression> rows) : ExpressionVisitor
    {
        /// <summary>A test of a row as far as it is known, or <c>null</c> when it is drawn anew each time.</summary>
        public Expression? Settle(Expression test) => DrawnAnew.In(test) is null ? PredicateNormalizer.Normalize(Expression.Lambda(test, rows)).Body : null;

        protected override Expression VisitConditional(ConditionalExpression node) =>
            Settle(node.Test) is { } test && !test.ReadsParameter() && test.GetValue() is bool holds
                ? Visit(holds ? node.IfTrue : node.IfFalse)!
                : base.VisitConditional(node);

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node is not { NodeType: ExpressionType.Coalesce, Conversion: null } || node.Left.ReadsParameter() || DrawnAnew.In(node.Left) is not null)
            {
                return base.VisitBinary(node);
            }

            var taken = node.Left.GetValue() is { } value ? Expression.Constant(value) : Visit(node.Right)!;
            return taken.Type == node.Type ? taken : Expression.Convert(taken, node.Type);
        }

        // The rows of a lambda inside the key are not the one it orders.
        protected override Expression VisitLambda<T>(Expression<T> node) => node;
    }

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
