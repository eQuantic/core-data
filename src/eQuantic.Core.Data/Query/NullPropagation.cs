using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     Makes an expression that runs in memory read a null as the stores do: what is read off a null of the row, or computed
///     from one, is null (<c>x.Name.Length</c>, <c>x.ShippedAt.Value.Year</c>), where C# throws. A comparison then answers what
///     C# answers of a nullable operand, and a test of a text (<c>x.Name.StartsWith(v)</c>) that has none is false, so that its
///     negation is true. What reads no row is left to throw, and so is an object that is not there: a relation nobody loaded
///     is no null, and an answer that took it for one would be wrong without a word.
/// </summary>
internal sealed class NullPropagation : ExpressionVisitor
{
    private NullPropagation()
    {
    }

    /// <summary>The expression, reading nulls that way.</summary>
    /// <param name="expression">An expression to run in memory.</param>
    public static Expression Apply(Expression expression) => new NullPropagation().Visit(expression)!;

    /// <summary>An expression of the type it had: where that has no null, false for a <c>bool</c>, and C#'s exception for any other.</summary>
    public override Expression? Visit(Expression? node)
    {
        if (node is null)
        {
            return null;
        }

        var read = Read(node);
        return read.Type == node.Type ? read
            : node.Type == typeof(bool) ? Expression.Coalesce(read, Expression.Constant(false))
            : Expression.Convert(read, node.Type);
    }

    /// <summary>An expression that is null where what it is computed from is: its type is the nullable one when that may be.</summary>
    private Expression Read(Expression node)
    {
        if (node is LambdaExpression or ParameterExpression or ConstantExpression || !node.ReadsParameter())
        {
            return base.Visit(node)!;
        }

        return node switch
        {
            MemberExpression { Expression: { } receiver } member => Member(member, receiver),
            MethodCallExpression call => Call(call),
            BinaryExpression binary => Binary(binary),
            UnaryExpression unary => Unary(unary),
            ConditionalExpression choice => Choice(choice),
            _ => base.Visit(node)!,
        };
    }

    // ---------------------------------------------------------------- what is read off a value

    private Expression Member(MemberExpression node, Expression receiver)
    {
        var owner = Read(receiver);
        if (Nullable.GetUnderlyingType(receiver.Type) is not null)
        {
            return node.Member.Name == nameof(Nullable<int>.Value) ? owner : node.Update(owner);
        }

        return MayBeNull(receiver, owner) ? Unless([owner], node.Type, values => node.Update(values[0])) : node.Update(owner);
    }

    private Expression Call(MethodCallExpression node)
    {
        var receiver = node.Object is null ? null : Read(node.Object);
        var parameters = node.Method.GetParameters();
        var arguments = node.Arguments.Select(argument => argument.NodeType == ExpressionType.Quote ? Visit(argument)! : Read(argument)).ToList();

        // What C# would throw for: a receiver that is null, a null where the method takes none.
        var checkedAt = new List<int>();
        if (receiver is not null && Nullable.GetUnderlyingType(node.Object!.Type) is null && MayBeNull(node.Object, receiver))
        {
            checkedAt.Add(-1);
        }

        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].Type != node.Arguments[index].Type || (index == 0 && NeedsText(node) && node.Arguments[index].ReadsParameter()))
            {
                checkedAt.Add(index);
            }
        }

        if (checkedAt.Count == 0)
        {
            return node.Update(receiver, arguments);
        }

        return Unless(checkedAt.Select(index => index < 0 ? receiver! : arguments[index]).ToList(), node.Type, values =>
        {
            for (var index = 0; index < checkedAt.Count; index++)
            {
                if (checkedAt[index] < 0)
                {
                    receiver = values[index];
                }
                else
                {
                    arguments[checkedAt[index]] = values[index];
                }
            }

            return node.Update(receiver, arguments);
        });

        // x.Name.Contains(x.Alias), Replace, IndexOf: the text looked for is no null. Equals and CompareTo take one.
        static bool NeedsText(MethodCallExpression call) => call.Object?.Type == typeof(string) && call.Arguments[0].Type == typeof(string)
                                                                                               && call.Method.Name is not (nameof(string.Equals) or nameof(string.CompareTo));
    }

    /// <summary>Whether a receiver is a value that may be null: a text, or what was computed from a null.</summary>
    private static bool MayBeNull(Expression receiver, Expression read) =>
        receiver is not ParameterExpression && receiver.ReadsParameter() && (read.Type == typeof(string) || Nullable.GetUnderlyingType(read.Type) is not null);

    /// <summary>What is computed from values none of which is null; null otherwise, or false for a test.</summary>
    private static Expression Unless(List<Expression> values, Type type, Func<List<Expression>, Expression> compute)
    {
        // Each value is computed once, however deep the chain it starts.
        var kept = values.Select(value => IsPath(value) ? null : Expression.Variable(value.Type)).ToList();
        var read = values.Select((value, index) => kept[index] ?? value).ToList();
        var isNull = read.Select(value => (Expression)Expression.Equal(value, Expression.Constant(null, value.Type))).Aggregate(Expression.OrElse);
        var computed = compute(read.Select(value => Nullable.GetUnderlyingType(value.Type) is { } underlying ? Expression.Convert(value, underlying) : value).ToList());
        var answer = type == typeof(bool) ? typeof(bool) : Lifted(type);
        Expression result = Expression.Condition(isNull,
            type == typeof(bool) ? Expression.Constant(false) : Expression.Constant(null, answer),
            computed.Type == answer ? computed : Expression.Convert(computed, answer));
        var variables = kept.OfType<ParameterExpression>().ToList();
        return variables.Count == 0
            ? result
            : Expression.Block(variables, [.. values.Zip(kept).Where(pair => pair.Second is not null).Select(pair => Expression.Assign(pair.Second!, pair.First)), result]);

        static bool IsPath(Expression value) => value switch
        {
            ParameterExpression or ConstantExpression => true,
            MemberExpression { Expression: { } owner } => IsPath(owner),
            _ => false,
        };
    }

    // ---------------------------------------------------------------- what is computed from values

    private Expression Binary(BinaryExpression node)
    {
        if (node.Type == typeof(bool) && node.Left.Type == typeof(bool) && node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse
                or ExpressionType.And or ExpressionType.Or or ExpressionType.ExclusiveOr || node.NodeType == ExpressionType.ArrayIndex || node.Conversion is not null)
        {
            return base.Visit(node)!;
        }

        var (left, right) = (Read(node.Left), Read(node.Right));
        if (left.Type == node.Left.Type && right.Type == node.Right.Type)
        {
            return node.Update(left, null, right);
        }

        return node.NodeType == ExpressionType.Coalesce
            ? Expression.Coalesce(left, right)
            : Expression.MakeBinary(node.NodeType, Promoted(left), Promoted(right), liftToNull: false, node.Method);
    }

    private Expression Unary(UnaryExpression node)
    {
        if (node.NodeType is ExpressionType.Quote or ExpressionType.TypeAs || (node.NodeType == ExpressionType.Not && node.Type == typeof(bool)))
        {
            return base.Visit(node)!;
        }

        var operand = Read(node.Operand);
        if (node.NodeType is not (ExpressionType.Convert or ExpressionType.ConvertChecked))
        {
            return operand.Type == node.Operand.Type ? node.Update(operand) : Expression.MakeUnary(node.NodeType, operand, null!, node.Method);
        }

        // (int)x.Packs throws for a null, as x.Packs.Value does.
        if (Nullable.GetUnderlyingType(operand.Type) is null || !node.Type.IsValueType)
        {
            return node.Update(operand);
        }

        var type = Lifted(node.Type);
        return operand.Type == type ? operand : Expression.MakeUnary(node.NodeType, operand, type, node.Method);
    }

    private Expression Choice(ConditionalExpression node)
    {
        var (test, whenTrue, otherwise) = (Visit(node.Test)!, Read(node.IfTrue), Read(node.IfFalse));
        return whenTrue.Type == node.IfTrue.Type && otherwise.Type == node.IfFalse.Type
            ? node.Update(test, whenTrue, otherwise)
            : Expression.Condition(test, Promoted(whenTrue), Promoted(otherwise));
    }

    private static Expression Promoted(Expression value) => Lifted(value.Type) is var type && type != value.Type ? Expression.Convert(value, type) : value;

    private static Type Lifted(Type type) => type.IsValueType && Nullable.GetUnderlyingType(type) is null ? typeof(Nullable<>).MakeGenericType(type) : type;
}
