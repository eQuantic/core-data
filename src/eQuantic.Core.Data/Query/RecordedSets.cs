using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Re-binds the part of a recorded read that runs client-side to real rows. The read's spine is cut where the
///     store stopped and the rows the store returned are put in its place; every query of the recording the
///     client-side steps still reach — a set a predicate tests, a branch of a <c>Concat</c> — is swapped for its
///     own rows, read whole. What is left is plain LINQ to Objects over rows that exist.
/// </summary>
internal static class RecordedSets
{
    /// <summary>The queries of the recording the expression reaches above <paramref name="stop" />.</summary>
    /// <param name="expression">The recorded read.</param>
    /// <param name="stop">The node the store already answers; nothing below it is looked at.</param>
    /// <param name="recorder">The recording.</param>
    public static IReadOnlyList<object> In(Expression expression, Expression stop, QueryRecorder recorder)
    {
        var finder = new Finder(stop, recorder);
        finder.Visit(expression);
        return finder.Found;
    }

    /// <summary>The expression with <paramref name="stop" /> replaced and every recorded query swapped for its rows.</summary>
    /// <param name="expression">The recorded read.</param>
    /// <param name="stop">The node the store already answers.</param>
    /// <param name="replacement">What stands for it — the rows the store returned.</param>
    /// <param name="sets">Each recorded query the expression reaches, and the rows standing for it.</param>
    public static Expression Rebind(Expression expression, Expression stop, Expression replacement,
        IReadOnlyDictionary<object, object> sets) =>
        new Binder(stop, replacement, sets).Visit(expression)!;

    /// <summary>
    ///     Evaluates a member chain that ends on a constant or a static member, when what it reads may be a query: a captured
    ///     local, read once. Every other captured value stays unread. A chain that runs into a null holds no query, and is
    ///     what the filter around it may guard against.
    /// </summary>
    private static bool TryEvaluate(MemberExpression member, out object? value)
    {
        value = null;
        if (!member.Type.IsInterface && member.Type != typeof(object))
        {
            return false;
        }

        var chain = new Stack<MemberInfo>();
        Expression? current = member;
        while (current is MemberExpression access)
        {
            chain.Push(access.Member);
            current = access.Expression;
        }

        if (current is not (null or ConstantExpression))
        {
            return false;
        }

        var target = (current as ConstantExpression)?.Value;
        while (chain.Count > 0)
        {
            var step = chain.Pop();
            if (target is null && step is FieldInfo { IsStatic: false } or PropertyInfo { GetMethod.IsStatic: false })
            {
                return false;
            }

            target = step switch
            {
                FieldInfo field => field.GetValue(target),
                PropertyInfo property => property.GetValue(target),
                _ => throw new NotSupportedException("Only fields and properties are read."),
            };
        }

        value = target;
        return true;
    }

    /// <summary>The type a stand-in takes where the original sat: its own static type, or the query interface it fills.</summary>
    private static Type Slot(Type original, object standIn) =>
        original.IsInstanceOfType(standIn)
            ? original
            : typeof(IQueryable<>).MakeGenericType(((IQueryable)standIn).ElementType);

    private sealed class Finder(Expression stop, QueryRecorder recorder) : ExpressionVisitor
    {
        public List<object> Found { get; } = [];

        public override Expression? Visit(Expression? node) => ReferenceEquals(node, stop) ? node : base.Visit(node);

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (recorder.Owns(node.Value))
            {
                Found.Add(node.Value!);
            }

            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (TryEvaluate(node, out var value) && recorder.Owns(value))
            {
                Found.Add(value!);
                return node;
            }

            return base.VisitMember(node);
        }
    }

    private sealed class Binder(Expression stop, Expression replacement, IReadOnlyDictionary<object, object> sets)
        : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node) =>
            ReferenceEquals(node, stop) ? replacement : base.Visit(node);

        protected override Expression VisitConstant(ConstantExpression node) =>
            node.Value is not null && sets.TryGetValue(node.Value, out var rows)
                ? Expression.Constant(rows, Slot(node.Type, rows))
                : node;

        protected override Expression VisitMember(MemberExpression node) =>
            TryEvaluate(node, out var value) && value is not null && sets.TryGetValue(value, out var rows)
                ? Expression.Constant(rows, Slot(node.Type, rows))
                : base.VisitMember(node);
    }
}
