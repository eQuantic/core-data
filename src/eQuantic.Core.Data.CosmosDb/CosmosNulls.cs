using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     Says what a test answers where a member it reads is null, or a document does not have it. Cosmos DB answers undefined
///     to most tests there, and undefined is still undefined under a <c>NOT</c>: the document is left out, where C# answers
///     false to the test, and so true to its negation. Under a negation, then, however deep, each test over a member that can
///     be null is written so that it is never undefined (<c>NOT (IS_DEFINED(c.name) AND NOT IS_NULL(c.name) AND
///     STARTSWITH(c.name, "b"))</c>). Anywhere else undefined reads as false already, and the test keeps its plain form, but
///     for two that C# answers true to over a null: a folded text's inequality with a value, and the equality of two texts
///     that are both null.
///     <para>
///         Anywhere in a query, a map and a sort included, a member read through <c>Nullable&lt;T&gt;</c> or with a default reads
///         the member: the SDK renders <c>x.Weight.Value</c> and <c>x.Weight.HasValue</c> as paths no document has, and Cosmos
///         DB's <c>??</c> covers a member the document does not have, leaving a null as it is.
///     </para>
///     <para>
///         A test of what a list holds is left alone (a null list meets neither it nor its negation), and so is a call of
///         the SDK's own functions, which answer as the store does.
///     </para>
/// </summary>
internal sealed class CosmosNulls : ExpressionVisitor
{
    private static readonly MethodInfo InstanceEquals = typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(StringComparison)])!;

    private bool _negated;

    private CosmosNulls()
    {
    }

    /// <summary>The predicate, or the whole query, with those answers in it; the same instance when there is none to give.</summary>
    public static TExpression Answer<TExpression>(TExpression expression) where TExpression : Expression =>
        (TExpression)new CosmosNulls().Visit(expression);

    /// <summary><c>!IS_DEFINED(member) || IS_NULL(member)</c>.</summary>
    public static Expression NullOrAbsent(Expression member) =>
        Expression.OrElse(Expression.Not(Call(nameof(CosmosLinqExtensions.IsDefined), member)), Call(nameof(CosmosLinqExtensions.IsNull), member));

    /// <summary><c>IS_DEFINED(member) &amp;&amp; !IS_NULL(member)</c>.</summary>
    private static Expression Present(Expression member) =>
        Expression.AndAlso(Call(nameof(CosmosLinqExtensions.IsDefined), member), Expression.Not(Call(nameof(CosmosLinqExtensions.IsNull), member)));

    private static Expression Call(string function, Expression member) =>
        Expression.Call(typeof(CosmosLinqExtensions), function, null, Expression.Convert(member, typeof(object)));

    /// <summary>The member of <c>x.Name.ToLower()</c> / <c>ToUpper()</c>, or <c>null</c>.</summary>
    public static Expression? Folded(Expression expression) =>
        expression is MethodCallExpression { Object: { } member, Arguments.Count: 0, Method.Name: nameof(string.ToLower) or nameof(string.ToUpper) } call
        && call.Method.DeclaringType == typeof(string) && member.ReadsParameter()
            ? member
            : null;

    /// <summary>Whether a parameter-free expression evaluates to null.</summary>
    public static bool IsNull(Expression expression) => !expression.ReadsParameter() && Value(expression) is null;

    private static object? Value(Expression expression) =>
        expression is ConstantExpression constant
            ? constant.Value
            : Expression.Lambda(Expression.Convert(expression, typeof(object))).Compile(preferInterpretation: true).DynamicInvoke();

    // ---------------------------------------------------------------- where a test is negated

    /// <summary>A predicate of its own (an embedded list's <c>Any</c>) is a subquery, whose answer is never undefined.</summary>
    protected override Expression VisitLambda<T>(Expression<T> node) => Within(negated: false, () => base.VisitLambda(node));

    protected override Expression VisitUnary(UnaryExpression node)
    {
        if (node.NodeType == ExpressionType.Not && node.Type == typeof(bool))
        {
            return Within(negated: true, () => base.VisitUnary(node));
        }

        var visited = base.VisitUnary(node);
        return visited is UnaryExpression { NodeType: ExpressionType.Convert, Operand: { } flag } && flag.Type == typeof(bool?) && visited.Type == typeof(bool)
            ? Flag(visited)
            : visited;
    }

    /// <summary>The value of a flag that may be null, as a test: false for a null where that has to be said.</summary>
    private Expression Flag(Expression value) => _negated ? Fails(value, StoredMembers.Of(value)) : value;

    private Expression Within(bool negated, Func<Expression> visit)
    {
        var enclosing = _negated;
        _negated = negated;
        try
        {
            return visit();
        }
        finally
        {
            _negated = enclosing;
        }
    }

    // ---------------------------------------------------------------- tests

    protected override Expression VisitBinary(BinaryExpression node) =>
        base.VisitBinary(OfNullables(node)) switch
        {
            BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null } defaulted => Default(defaulted),
            BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } equality => Equality(OfEnums(equality)),
            BinaryExpression
            {
                NodeType: ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual,
            } ordered when _negated => Fails(ordered, StoredMembers.Of(ordered)),
            var visited => visited,
        };

    private Expression Equality(BinaryExpression equality)
    {
        var equal = equality.NodeType == ExpressionType.Equal;
        if (!_negated)
        {
            // x.Name.ToLower() != v holds for a null, as x.Name != v does.
            return !equal && (Folded(equality.Left) ?? Folded(equality.Right)) is { } folded
                          && (!equality.Left.ReadsParameter() || !equality.Right.ReadsParameter())
                ? Expression.OrElse(equality, NullOrAbsent(folded))
                : equality;
        }

        if ((IsNull(equality.Right) ? equality.Left : IsNull(equality.Left) ? equality.Right : null) is { } compared)
        {
            // The member's null test: a document without the member has nothing to compare with null.
            var tested = Unconverted(compared);
            return tested is MemberExpression or ConditionalExpression && tested.ReadsParameter()
                ? equal ? NullOrAbsent(tested) : Expression.Not(NullOrAbsent(tested))
                : equality;
        }

        var folds = Folded(equality.Left) is not null || Folded(equality.Right) is not null;
        var (left, right) = (StoredMembers.Of(equality.Left, folds), StoredMembers.Of(equality.Right, folds));
        if (left.Count == 0 || right.Count == 0)
        {
            return equal ? Fails(equality, [.. left, .. right]) : Holds(equality, [.. left, .. right]);
        }

        // Two sides that can both be null: equal when both are, unequal when one is.
        var (noLeft, noRight) = (Any(left), Any(right));
        var both = Fails(equality, [.. left, .. right]);
        return equal
            ? Expression.OrElse(Expression.AndAlso(noLeft, noRight), both)
            : Expression.OrElse(
                Expression.OrElse(Expression.AndAlso(noLeft, Expression.Not(noRight)), Expression.AndAlso(Expression.Not(noLeft), noRight)), both);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        var visited = base.VisitMember(node);
        if (visited is not MemberExpression { Expression: { } nullable } member || Nullable.GetUnderlyingType(nullable.Type) is null || !nullable.ReadsParameter())
        {
            return visited;
        }

        if (member.Member.Name == nameof(Nullable<int>.HasValue))
        {
            // Never undefined, so it answers the same compared with a flag, in a condition and in a map.
            return Present(nullable);
        }

        var value = Expression.Convert(nullable, member.Type);
        return member.Type == typeof(bool) ? Flag(value) : value;
    }

    /// <summary><c>x.Weight ?? 0</c>: the default for a null as for a member the document does not have.</summary>
    private static Expression Default(BinaryExpression defaulted)
    {
        Expression As(Expression side) => side.Type == defaulted.Type ? side : Expression.Convert(side, defaulted.Type);
        return defaulted.Left.ReadsParameter()
            ? Expression.Condition(NullOrAbsent(Unconverted(defaulted.Left)), As(defaulted.Right), As(defaulted.Left))
            : As(IsNull(defaulted.Left) ? defaulted.Right : defaulted.Left);
    }

    /// <summary>
    ///     <c>x.Weight.Value &gt; 5</c> as the compiler writes <c>x.Weight &gt; 5</c>, whose translation the SDK gets right (an enum
    ///     kept as its labels included).
    /// </summary>
    private static BinaryExpression OfNullables(BinaryExpression node)
    {
        if (node.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
            or ExpressionType.LessThan or ExpressionType.LessThanOrEqual))
        {
            return node;
        }

        var (left, right) = (NullableOf(node.Left), NullableOf(node.Right));
        if (left is null && right is null)
        {
            return node;
        }

        (left, right) = (left ?? Lifted(node.Left), right ?? Lifted(node.Right));
        return left.Type == right.Type ? Expression.MakeBinary(node.NodeType, left, right, liftToNull: false, node.Method) : node;
    }

    /// <summary>The nullable whose value a side reads, under the side's own conversions, or <c>null</c>.</summary>
    private static Expression? NullableOf(Expression side) => side switch
    {
        MemberExpression { Member.Name: nameof(Nullable<int>.Value), Expression: { } nullable }
            when Nullable.GetUnderlyingType(nullable.Type) is not null && nullable.ReadsParameter() => nullable,
        UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null, Operand: { } operand } =>
            Nullable.GetUnderlyingType(operand.Type) == side.Type && operand.ReadsParameter() ? operand
            : side.Type.IsValueType && Nullable.GetUnderlyingType(side.Type) is null && NullableOf(operand) is { } read ? Expression.Convert(read, Lifted(side.Type))
            : null,
        _ => null,
    };

    private static Type Lifted(Type type) => type.IsValueType && Nullable.GetUnderlyingType(type) is null ? typeof(Nullable<>).MakeGenericType(type) : type;

    private static Expression Lifted(Expression side) =>
        Lifted(side.Type) == side.Type ? side
        : side is ConstantExpression constant ? Expression.Constant(constant.Value, Lifted(side.Type))
        : Expression.Convert(side, Lifted(side.Type));

    /// <summary>
    ///     An enum with a default compared with a value, as enums: the compiler compares their numbers, and the SDK gives a
    ///     number the enum's stored form (its label) only beside a member.
    /// </summary>
    private static BinaryExpression OfEnums(BinaryExpression equality)
    {
        static ConditionalExpression? Computed(Expression side) =>
            Unconverted(side) is ConditionalExpression computed && (Nullable.GetUnderlyingType(computed.Type) ?? computed.Type).IsEnum ? computed : null;

        var computed = Computed(equality.Left) ?? Computed(equality.Right);
        var other = computed is null || Unconverted(equality.Left) == computed ? equality.Right : equality.Left;
        return computed is null || other.ReadsParameter() || Value(other) is not { } value
            ? equality
            : Expression.MakeBinary(equality.NodeType, computed,
                Expression.Constant(Enum.ToObject(Nullable.GetUnderlyingType(computed.Type) ?? computed.Type, value), computed.Type));
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = base.VisitMethodCall(node);
        if (visited is not MethodCallExpression call || call.Type != typeof(bool))
        {
            return visited;
        }

        if (call.Method.DeclaringType == typeof(string) && call is { Method.Name: nameof(string.Equals), Object: null, Arguments: [var left, var right, var comparison] }
            && left.ReadsParameter() && right.ReadsParameter())
        {
            // Two members: C# holds two nulls equal and a null unequal to any text, where STRINGEQUALS answers undefined.
            // Written so that it is never undefined, it reads the same under any negation.
            var (noLeft, noRight) = (NullOrAbsent(left), NullOrAbsent(right));
            return Expression.OrElse(Expression.AndAlso(noLeft, noRight),
                Expression.AndAlso(Expression.AndAlso(Expression.Not(noLeft), Expression.Not(noRight)),
                    Expression.Call(left, InstanceEquals, right, comparison)));
        }

        if (!_negated)
        {
            return call;
        }

        if (Membership(call) is var (values, item))
        {
            // list.Contains(x.Name): a null is among the values, or it is not.
            var members = StoredMembers.Of(item);
            return Value(values) is IEnumerable list && list.Cast<object?>().Contains(null) ? Holds(call, members) : Fails(call, members);
        }

        return call is { Object: { } receiver, Method.Name: nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains) or nameof(string.Equals) }
               && (receiver.Type == typeof(string) || call.Method.Name == nameof(string.Equals))
               && !call.Arguments.Any(IsNull)
            ? Fails(call, StoredMembers.Of(call, whole: call.Arguments[^1].Type == typeof(StringComparison) && call.Method.Name == nameof(string.Equals)))
            : call;
    }

    private static Expression Unconverted(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
        {
            expression = conversion.Operand;
        }

        return expression;
    }

    /// <summary>The caller's values and the document's item of <c>values.Contains(x.Member)</c>, static or instance; or <c>null</c>.</summary>
    private static (Expression Values, Expression Item)? Membership(MethodCallExpression call) =>
        call.Method.Name != nameof(Enumerable.Contains) || call.Method.DeclaringType == typeof(string)
            ? null
            : (call.Object, call.Arguments) switch
            {
                (null, [var values, var item]) when !values.ReadsParameter() && item.ReadsParameter() => (values, item),
                ({ } values, [var item]) when !values.ReadsParameter() && item.ReadsParameter() => (values, item),
                _ => null,
            };

    // ---------------------------------------------------------------- answers

    /// <summary>The test, false where a member it reads is null or absent.</summary>
    private static Expression Fails(Expression test, IReadOnlyList<Expression> members) =>
        members.Count == 0 ? test : Expression.AndAlso(members.Select(Present).Aggregate(Expression.AndAlso), test);

    /// <summary>The test, true where a member it reads is null or absent.</summary>
    private static Expression Holds(Expression test, IReadOnlyList<Expression> members) =>
        members.Count == 0 ? test : Expression.OrElse(test, Any(members));

    private static Expression Any(IReadOnlyList<Expression> members) => members.Select(NullOrAbsent).Aggregate(Expression.OrElse);

    /// <summary>The members of a document a test reads whose null makes it undefined.</summary>
    private sealed class StoredMembers(bool whole) : ExpressionVisitor
    {
        private readonly List<Expression> _found = [];

        /// <summary>The members, each once: those that can be null, or that sit under one that can.</summary>
        /// <param name="test">The test, or a side of it.</param>
        /// <param name="whole">
        ///     Whether the members declared never null count too: an equality without regard to case scans whatever it is
        ///     written like, so there is no form an index serves to keep.
        /// </param>
        public static IReadOnlyList<Expression> Of(Expression test, bool whole = false)
        {
            var members = new StoredMembers(whole);

            // The test is a boolean itself; the booleans inside it answer for their own members.
            switch (test)
            {
                case BinaryExpression binary when test.Type == typeof(bool):
                    members.Visit(binary.Left);
                    members.Visit(binary.Right);
                    break;
                case MethodCallExpression call when test.Type == typeof(bool):
                    members.Visit(call.Object);
                    members.Visit(call.Arguments);
                    break;
                default:
                    members.Visit(test);
                    break;
            }

            return members._found;
        }

        public override Expression? Visit(Expression? node)
        {
            switch (node)
            {
                case ConditionalExpression choice:
                    // x.Name ?? x.Alias is null where both are: the choice is what has no value, not a member under it.
                    if (CanBeNull(choice))
                    {
                        Add(choice);
                    }

                    return node;
                case LambdaExpression:
                case BinaryExpression or MethodCallExpression when node.Type == typeof(bool):
                    // What these answer for a null is theirs to say.
                    return node;
                default:
                    return base.Visit(node);
            }
        }

        private void Add(Expression stored)
        {
            if (_found.All(found => found.ToString() != stored.ToString()))
            {
                _found.Add(stored);
            }
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!node.ReadsParameter())
            {
                return node;
            }

            // x.SentAt.Value.Year and x.Name.Length read x.SentAt and x.Name.
            Expression stored = node;
            while (stored is MemberExpression { Member.DeclaringType.Namespace: { } space, Expression: { } read } && Unconverted(read) is MemberExpression owner
                   && (space == nameof(System) || space.StartsWith("System.", StringComparison.Ordinal)))
            {
                stored = owner;
            }

            var isList = stored.Type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(stored.Type);
            if (!isList && (whole || CanBeNull(stored)))
            {
                Add(stored);
            }

            return node;
        }

        /// <summary>Whether a member, or a choice between values, can answer null or undefined.</summary>
        private static bool CanBeNull(Expression expression)
        {
            var value = Unconverted(expression);
            if (!value.ReadsParameter())
            {
                return IsNull(value);
            }

            if (value is ConditionalExpression choice)
            {
                // A default's other side is read only where it holds a value.
                return CanBeNull(choice.IfTrue) || CanBeNull(choice.IfFalse)
                    && choice.Test.ToString() != NullOrAbsent(Unconverted(choice.IfFalse)).ToString();
            }

            if (value is not MemberExpression)
            {
                return Of(value).Count > 0;
            }

            var member = value;
            for (; member is MemberExpression { Expression: var owner } access; member = owner is null ? null : Unconverted(owner))
            {
                if (access.Member is not PropertyInfo property || MemberNullability.CanBeNull(property))
                {
                    return true;
                }
            }

            // (x.To ?? x.From).City has no value where both places are null.
            return member is ConditionalExpression && CanBeNull(member);
        }
    }
}
