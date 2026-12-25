using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using eQuantic.Linq.Expressions;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Shared evaluation over the eQuantic.Linq.Expressions node model, used by the filter and update
///     interpreters. The partial evaluator has already folded captured variables into constants; what stays
///     structural but parameter-free (an inline <c>new DateTime(...)</c>, <c>Guid.Parse(...)</c>,
///     <c>DateTime.UtcNow</c>) is rebuilt through the serializer and evaluated — the same folding LINQ providers
///     apply at translation time. A subtree still referencing the lambda parameter cannot compile as a value and
///     reports failure, which is how callers detect entity-referencing operands without a bespoke node walker.
/// </summary>
internal static class NodeEvaluation
{
    /// <summary>
    ///     The shared serializer: its reflection caches make repeated conversion cheap, and it is thread-safe.
    ///     <para>
    ///         Queryable constants stay constants holding their query. By default the serializer swaps them for a
    ///         placeholder meant to be re-bound on another machine, which drops the very thing a translator has to
    ///         know: which query a customization's predicate ranges over (see <see cref="QueryRecorder" />). An
    ///         in-memory queryable used as a value list keeps its values the same way.
    ///     </para>
    /// </summary>
    public static ExpressionSerializer Serializer { get; } = new(new ExpressionSerializerOptions { DetectQueryableRoots = false });

    /// <summary>
    ///     An expression in the node model, a delegate it captured (<c>order =&gt; isLate(order)</c>) as a call of the method
    ///     behind it. A delegate has no node of its own; a call has one, which no store translates and memory runs, so the
    ///     predicate around it splits like any other. A cast that drops a fraction (<c>(int)order.Total</c>) is a call for
    ///     the same reason: read through, it would be the column, and <c>(int)order.Total == 10</c> would lose 10.90.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="castsRun">Whether the store runs the expression itself, each cast included, so that one may be read through.</param>
    public static ExpressionNode ToNode(Expression expression, bool castsRun = false) => Serializer.ToNode(new ToCalls(castsRun).Visit(expression));

    /// <summary>The expression of a node <see cref="ToNode" /> made, each cast a cast again.</summary>
    /// <param name="node">The node.</param>
    public static Expression ToExpression(ExpressionNode node) => new ToCasts().Visit(Serializer.ToExpression(node));

    /// <summary>The type the calls a cast is carried as are declared by.</summary>
    public static string CastFunctions { get; } = typeof(NumberCast).FullName!;

    /// <summary>Strips compiler-inserted conversions so a member/constant underneath is reached.</summary>
    public static ExpressionNode Unwrap(ExpressionNode node) => node switch
    {
        // Casts (Convert) and conversion operators such as the array -> ReadOnlySpan op_Implicit that binds
        // `array.Contains(x)` to MemoryExtensions.Contains (its ByRefLike node stays structural after folding).
        UnaryNode { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Operand: { } operand } => Unwrap(operand),
        MethodCallNode { Object: null, Method.Name: "op_Implicit" or "op_Explicit", Arguments: [var argument] } => Unwrap(argument),
        MethodCallNode { Object: null, Method: { Name: nameof(NumberCast.Kept), DeclaringType.Name: { } declaring }, Arguments: [var number, _] }
            when declaring == typeof(NumberCast).FullName => Unwrap(number),
        _ => node,
    };

    /// <summary>What a cast that drops a fraction is made on, or the node itself: for a caller that makes the cast on the answer.</summary>
    public static ExpressionNode UnderCast(ExpressionNode node) =>
        UnderDropped(node) is { } number ? Unwrap(number) : Unwrap(node);

    /// <summary>Whether a value is what a cast leaves of a number once its fraction is dropped, whatever it is cast to after that.</summary>
    public static bool DropsFraction(ExpressionNode node) => UnderDropped(node) is not null;

    private static ExpressionNode? UnderDropped(ExpressionNode node) =>
        Unwrap(node) is MethodCallNode { Object: null, Method: { Name: nameof(NumberCast.Dropped), DeclaringType.Name: { } declaring }, Arguments: [var number, _] }
        && declaring == typeof(NumberCast).FullName
            ? number
            : null;

    /// <summary>Attempts to evaluate the node as a parameter-free value.</summary>
    public static bool TryValue(ExpressionNode node, out object? value)
    {
        node = Unwrap(node);
        if (node is ConstantNode constant)
        {
            value = constant.Value;
            return true;
        }

        try
        {
            // The value is evaluated exactly once per translation, so interpretation beats paying the JIT:
            // Compile(preferInterpretation: true) skips codegen entirely for these one-shot lambdas.
            value = Expression.Lambda(ToExpression(node)).Compile(preferInterpretation: true).DynamicInvoke();
            return true;
        }
        catch
        {
            value = null;
            return false;
        }
    }

    /// <summary>Attempts to evaluate the node as a parameter-free sequence of values.</summary>
    public static bool TryValues(ExpressionNode node, out IReadOnlyList<object?> values)
    {
        switch (Unwrap(node))
        {
            case ConstantNode constant when constant.Value is IEnumerable sequence and not string:
                values = sequence.Cast<object?>().ToList();
                return true;
            case NewArrayNode { Expressions: { } elements }:
            {
                var items = new List<object?>(elements.Count);
                foreach (var element in elements)
                {
                    if (!TryValue(element, out var item))
                    {
                        values = [];
                        return false;
                    }

                    items.Add(item);
                }

                values = items;
                return true;
            }
            case var other when TryValue(other, out var evaluated) && evaluated is IEnumerable sequence and not string:
                values = sequence.Cast<object?>().ToList();
                return true;
            default:
                values = [];
                return false;
        }
    }

    /// <summary>Makes calls of what the node model has no node for, or none that comes back: a captured delegate and a cast.</summary>
    private sealed class ToCalls(bool castsRun) : ExpressionVisitor
    {
        protected override Expression VisitUnary(UnaryExpression node)
        {
            // A decimal's casts are calls too: the node model names an operator without what it returns, and decimal has one
            // to each number, so none of them would come back.
            var drops = ValueInterpreter.DropsFraction(node);
            return (drops || (ValueInterpreter.Converts(node) && (Nullable.GetUnderlyingType(node.Operand.Type) ?? node.Operand.Type) == typeof(decimal)))
                   && ReadsRows(node.Operand)
                ? Expression.Convert(Expression.Call(drops && !castsRun ? NumberCast.DroppedMethod : NumberCast.KeptMethod,
                    Expression.Convert(Visit(node.Operand), typeof(object)),
                    Expression.Constant(new Cast(node.Type, node.NodeType == ExpressionType.ConvertChecked))), node.Type)
                : base.VisitUnary(node);
        }

        /// <summary>Whether an expression reads a row or the queried set, so nothing has its value yet: <c>(int)orders.Max(n =&gt; n.Total)</c>.</summary>
        private static bool ReadsRows(Expression expression)
        {
            var reader = new RowReader();
            reader.Visit(expression);
            return reader.Found;
        }

        protected override Expression VisitInvocation(InvocationExpression node) =>
            Captured(node.Expression) is { } captured ? Call(captured, Visit(node.Arguments)) : base.VisitInvocation(node);

        protected override Expression VisitMember(MemberExpression node) => Captured(node) is { } captured ? Lambda(captured) : base.VisitMember(node);

        protected override Expression VisitConstant(ConstantExpression node) => Captured(node) is { } captured ? Lambda(captured) : node;

        /// <summary>The delegate an expression that reads no row holds, or <c>null</c>.</summary>
        private static Delegate? Captured(Expression expression) =>
            typeof(Delegate).IsAssignableFrom(expression.Type) && !expression.ReadsParameter() ? expression.GetValue() as Delegate : null;

        /// <summary>The delegate where a lambda goes: the argument of a call.</summary>
        private static LambdaExpression Lambda(Delegate captured)
        {
            var parameters = captured.GetType().GetMethod(nameof(Action.Invoke))!.GetParameters()
                .Select(parameter => Expression.Parameter(parameter.ParameterType, parameter.Name)).ToArray();
            return Expression.Lambda(captured.GetType(), Call(captured, parameters), parameters);
        }

        private static Expression Call(Delegate captured, IReadOnlyList<Expression> arguments)
        {
            var method = captured.Method;
            var plain = method.DeclaringType is not null && method.IsStatic == captured.Target is null
                        && method.GetParameters().Length == arguments.Count && captured.GetInvocationList().Length == 1;
            if (plain)
            {
                return Expression.Call(captured.Target is null ? null : Expression.Constant(captured.Target), method, arguments);
            }

            // Compiled from an expression, bound to its first argument, or several in one: only the delegate can run it.
            var result = captured.GetType().GetMethod(nameof(Action.Invoke))!.ReturnType;
            var call = Expression.Call(Expression.Constant(new Held(captured)), nameof(Held.Invoke), null,
                Expression.NewArrayInit(typeof(object), arguments.Select(argument => Expression.Convert(argument, typeof(object)))));
            return result == typeof(void) ? call : Expression.Convert(call, result);
        }
    }

    /// <summary>Looks for a parameter, a lambda's own among them, or a query of a recording.</summary>
    private sealed class RowReader : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            Found = Found || node is ParameterExpression
                          || (node is ConstantExpression or MemberExpression && typeof(IQueryable).IsAssignableFrom(node.Type)
                                                                             && !node.ReadsParameter() && node.GetValue() is IRecordedQuery);
            return Found ? node : base.Visit(node);
        }
    }

    /// <summary>The casts <see cref="ToCalls" /> made calls of, back.</summary>
    private sealed class ToCasts : ExpressionVisitor
    {
        protected override Expression VisitUnary(UnaryExpression node) => Made(node.Operand) ?? base.VisitUnary(node);

        // The call without the cast around it, which reading a value takes off: the number it makes, boxed as the call returns it.
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            Made(node) is { } cast ? Expression.Convert(cast, typeof(object)) : base.VisitMethodCall(node);

        private Expression? Made(Expression node) =>
            node is MethodCallExpression { Arguments: [UnaryExpression number, ConstantExpression { Value: Cast cast }] }
                ? cast.Overflows ? Expression.ConvertChecked(Visit(number.Operand), cast.Type) : Expression.Convert(Visit(number.Operand), cast.Type)
                : null;
    }

    /// <summary>What a cast was written as.</summary>
    /// <param name="Type">The type it makes.</param>
    /// <param name="Overflows">Whether it was written <c>checked</c>.</param>
    private sealed record Cast(Type Type, bool Overflows);

    /// <summary>A cast between numbers as the node model carries it: a call the cast is made on. <see cref="ToExpression" /> takes it out, so none runs.</summary>
    private static class NumberCast
    {
        public static readonly MethodInfo KeptMethod = ((Func<object?, Cast, object?>)Kept).Method;

        public static readonly MethodInfo DroppedMethod = ((Func<object?, Cast, object?>)Dropped).Method;

        /// <summary>One whose result is the number, to the type's digits: a store reads through it.</summary>
        /// <param name="value">The number.</param>
        /// <param name="cast">The cast.</param>
        public static object? Kept(object? value, Cast cast) => value;

        /// <summary>One that drops the fraction: a value of its own, which no store is told to compute.</summary>
        /// <param name="value">The number.</param>
        /// <param name="cast">The cast.</param>
        public static object? Dropped(object? value, Cast cast) => value;
    }

    /// <summary>A delegate as an object whose method runs it.</summary>
    private sealed class Held(Delegate captured)
    {
        public object? Invoke(object?[] arguments)
        {
            try
            {
                return captured.DynamicInvoke(arguments);
            }
            catch (TargetInvocationException failure) when (failure.InnerException is { } thrown)
            {
                // What the consumer's code threw, as calling it would have shown it.
                ExceptionDispatchInfo.Throw(thrown);
                throw;
            }
        }
    }
}
