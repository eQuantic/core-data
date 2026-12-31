using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     A member read through one or more references: <c>x.Customer.Country.Name</c> is the member <c>Name</c> of the row
///     reached by the references <c>Customer</c> and <c>Country</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RelatedMember
{
    internal RelatedMember(IReadOnlyList<RelationNavigation> references, PropertyInfo member, string text)
    {
        References = references;
        Member = member;
        Text = text;
    }

    /// <summary>The references crossed, the read entity's own first.</summary>
    public IReadOnlyList<RelationNavigation> References { get; }

    /// <summary>The member read of the last reference's row; its key, for a null test of the reference itself.</summary>
    public PropertyInfo Member { get; }

    /// <summary>The path as written, for plans and messages.</summary>
    public string Text { get; }

    /// <inheritdoc />
    public override string ToString() => Text;
}

/// <summary>
///     A projection whose reads of related members were taken out: <see cref="Members" /> are read by the store, and
///     <see cref="Body" /> is the projection's body with each one read from <see cref="Values" />, in the same order.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RelatedMemberProjection
{
    internal RelatedMemberProjection(IReadOnlyList<RelatedMember> members, Expression body, ParameterExpression values)
    {
        Members = members;
        Body = body;
        Values = values;
    }

    /// <summary>The related members, in the order <see cref="Values" /> holds them.</summary>
    public IReadOnlyList<RelatedMember> Members { get; }

    /// <summary>The projection's body with each related member replaced by its value.</summary>
    public Expression Body { get; }

    /// <summary>The parameter (<c>object?[]</c>) the values are read from, each of its member's own type.</summary>
    public ParameterExpression Values { get; }
}

/// <summary>
///     Finds what a sort or a projection reads across a reference, so a store reads it from the related row. Left in the
///     expression it would be read from a navigation nothing loaded: a null that throws, or one that answers.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RelatedMembers
{
    /// <summary>
    ///     The related member a selector names (<c>x =&gt; x.Customer.Name</c>), or <c>null</c> when it reads no reference.
    /// </summary>
    /// <param name="selector">The selector.</param>
    /// <param name="navigations">The model's navigations: the one a member of a type is, or <c>null</c>.</param>
    /// <exception cref="NotSupportedException">The selector names a reference or a collection itself.</exception>
    public static RelatedMember? Of(LambdaExpression selector, Func<Type, PropertyInfo, RelationNavigation?> navigations) =>
        At(selector.Body, selector.Parameters[0], navigations);

    /// <summary>The related member an expression over a row is, or <c>null</c> when it reads no reference.</summary>
    /// <param name="expression">The expression.</param>
    /// <param name="row">The row's parameter.</param>
    /// <param name="navigations">The model's navigations.</param>
    /// <exception cref="NotSupportedException">The expression is a reference or a collection itself.</exception>
    internal static RelatedMember? At(Expression expression, ParameterExpression row, Func<Type, PropertyInfo, RelationNavigation?> navigations)
    {
        if (Path(expression, row) is not { } path || References(path, navigations) is not { Count: > 0 } references)
        {
            return null;
        }

        if (references[^1].IsCollection || references.Count == path.Count)
        {
            throw new NotSupportedException(
                $"'{Text(path)}' is a relation, not a value; name a member of the related entity.");
        }

        return references.Count == path.Count - 1 && path[^1].Member is PropertyInfo member
            ? new RelatedMember(references, member, Text(path))
            : null;
    }

    /// <summary>
    ///     Takes the reads of related members out of a projection, or answers <c>null</c> when it has none. A null test of
    ///     a reference (<c>x.Customer == null</c>) reads the related row's key: no row, no key.
    /// </summary>
    /// <param name="body">The projection's body.</param>
    /// <param name="entity">The entity's parameter.</param>
    /// <param name="navigations">The model's navigations.</param>
    /// <param name="loaded">
    ///     Whether an include loads the navigation at a path (<c>Customer</c>, <c>Customer.Country</c>): the entity then answers
    ///     for it. Nothing is loaded when omitted.
    /// </param>
    /// <exception cref="NotSupportedException">
    ///     The projection takes a reference or a collection whole, which a mapped read never loads.
    /// </exception>
    public static RelatedMemberProjection? Extract(Expression body, ParameterExpression entity,
        Func<Type, PropertyInfo, RelationNavigation?> navigations, Func<string, bool>? loaded = null)
    {
        var rewriter = new Rewriter(entity, navigations, loaded ?? (static _ => false));
        var rewritten = rewriter.Visit(body);
        return rewriter.Found.Count == 0 ? null : new RelatedMemberProjection(rewriter.Found, rewritten, rewriter.Values);
    }

    /// <summary>
    ///     Refuses a sort or a projection that reads across a relation, for a store that cannot read the related row in the
    ///     same statement.
    /// </summary>
    /// <param name="lambda">The selector or the projection.</param>
    /// <param name="navigations">The model's navigations.</param>
    /// <param name="refusal">What to say, given the path.</param>
    public static void Refuse(LambdaExpression lambda, Func<Type, PropertyInfo, RelationNavigation?> navigations, Func<string, string> refusal)
    {
        if (Extract(lambda.Body, lambda.Parameters[0], navigations) is { Members: [var first, ..] })
        {
            throw new NotSupportedException(refusal(first.Text));
        }
    }

    /// <summary>The member chain an expression is, rooted at the parameter (the parameter's own member first), or <c>null</c>.</summary>
    private static List<MemberExpression>? Path(Expression expression, ParameterExpression root)
    {
        var path = new List<MemberExpression>();
        var current = Strip(expression);
        while (current is MemberExpression member)
        {
            path.Add(member);
            current = member.Expression is null ? null : Strip(member.Expression);
        }

        path.Reverse();
        return current == root && path.Count > 0 ? path : null;
    }

    /// <summary>The navigations a path starts with, one after the other.</summary>
    private static List<RelationNavigation> References(List<MemberExpression> path, Func<Type, PropertyInfo, RelationNavigation?> navigations)
    {
        var references = new List<RelationNavigation>();
        foreach (var step in path)
        {
            if (step.Member is not PropertyInfo property || navigations(Strip(step.Expression!).Type, property) is not { } navigation)
            {
                break;
            }

            references.Add(navigation);
            if (navigation.IsCollection)
            {
                break;
            }
        }

        return references;
    }

    private static string Text(IEnumerable<MemberExpression> path) => string.Join(".", path.Select(step => step.Member.Name));

    private static bool IsNull(Expression expression) => Strip(expression) is ConstantExpression { Value: null };

    private static Expression Strip(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary)
        {
            expression = unary.Operand;
        }

        return expression;
    }

    private sealed class Rewriter(ParameterExpression entity, Func<Type, PropertyInfo, RelationNavigation?> navigations,
        Func<string, bool> loaded) : ExpressionVisitor
    {
        public List<RelatedMember> Found { get; } = [];

        public ParameterExpression Values { get; } = Expression.Parameter(typeof(object[]), "related");

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                && (IsNull(node.Right) ? node.Left : IsNull(node.Left) ? node.Right : null) is { } tested
                && Path(tested, entity) is { } path && References(path, navigations) is { Count: > 0 } references
                && references.Count == path.Count && !loaded(Text(path)))
            {
                // The entity's own collection tested against null asks whether it was loaded, which the entity answers.
                if (references[^1].IsCollection)
                {
                    return references.Count == 1 ? node : base.VisitBinary(node);
                }

                var key = Slot(new RelatedMember(references, references[^1].TargetKey, Text(path)));
                return Expression.MakeBinary(node.NodeType, key, Expression.Constant(null));
            }

            return base.VisitBinary(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (Path(node, entity) is not { } path || References(path, navigations) is not { Count: > 0 } references)
            {
                return base.VisitMember(node);
            }

            if (loaded(Text(path.Take(references.Count))))
            {
                return node;
            }

            if (references[^1].IsCollection)
            {
                throw new NotSupportedException(
                    $"'{Text(path.Take(references.Count))}' is a collection of related entities, which a projection never loads; " +
                    "count it (Count, LongCount) or test it (Any), or read the entities with Include.");
            }

            if (references.Count == path.Count)
            {
                throw new NotSupportedException(
                    $"'{Text(path)}' is a related entity, which a projection never loads; project the members it needs " +
                    $"({Text(path)}.{references[^1].TargetKey.Name}), or read the entities with Include.");
            }

            // The path may go on past the member (Customer.Name.Length): the member is read, and the rest computed.
            return references.Count == path.Count - 1 && node.Member is PropertyInfo member
                ? Typed(Slot(new RelatedMember(references, member, Text(path))), node.Type)
                : base.VisitMember(node);
        }

        /// <summary>The value in the member's type: a row that is not there reads as null, or as the type's default where it has none.</summary>
        private static Expression Typed(Expression value, Type type) =>
            type.IsValueType && Nullable.GetUnderlyingType(type) is null
                ? Expression.Convert(Expression.Coalesce(value, Expression.Convert(Expression.Default(type), typeof(object))), type)
                : Expression.Convert(value, type);

        /// <summary>The value of a related member; one read however many times the projection names it.</summary>
        private Expression Slot(RelatedMember member)
        {
            var index = Found.FindIndex(found => found.Member == member.Member && found.References.Count == member.References.Count
                                                 && found.References.Zip(member.References).All(pair => pair.First.Member == pair.Second.Member));
            if (index < 0)
            {
                index = Found.Count;
                Found.Add(member);
            }

            return Expression.ArrayIndex(Values, Expression.Constant(index));
        }
    }
}
