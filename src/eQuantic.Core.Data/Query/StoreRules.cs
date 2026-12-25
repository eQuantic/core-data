using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Query;

/// <summary>
///     What a step of a customized read keeps to when it runs in memory, so that where a step runs does not change what
///     it answers. LINQ to Objects alone would:
///     <list type="bullet">
///         <item>read a relation nothing loaded, and find it empty: here it is refused;</item>
///         <item>throw on the text of a member that is null: here the test fails, as it does in the store;</item>
///         <item>order text by the machine's culture and nulls always first: here text goes by code point and nulls where
///         the store puts them;</item>
///         <item>tell the rows of two reads apart (<c>Except</c>, <c>Distinct</c>): here a row is its key.</item>
///     </list>
/// </summary>
/// <param name="entity">The entity read.</param>
/// <param name="key">The members of its key.</param>
/// <param name="navigations">The model's navigations: the one a member of a type is, or <c>null</c>.</param>
/// <param name="nullsLargest">Whether the store sorts null after every value (PostgreSQL) rather than before it.</param>
internal sealed class StoreRules(Type entity, IReadOnlyList<PropertyInfo> key,
    Func<Type, PropertyInfo, RelationNavigation?> navigations, bool nullsLargest = false)
{
    /// <summary>LINQ to Objects' own provider, which runs an expression whose constants are its queries.</summary>
    private static readonly IQueryProvider Memory = Array.Empty<object>().AsQueryable().Provider;

    /// <summary>The rows as a query whose steps run by these rules, for a customization that has to be handed one.</summary>
    /// <param name="rows">The rows.</param>
    public IQueryable<T> Over<T>(IEnumerable<T> rows) => new Rows<T>(new Provider(this), rows.AsQueryable().Expression);

    /// <summary>Runs an expression over rows that are already in it.</summary>
    /// <param name="expression">The expression.</param>
    public List<T> Run<T>(Expression expression) => Memory.CreateQuery<T>(Applied(expression)).ToList();

    /// <summary>
    ///     Refuses an expression that reads a relation off a row. The rows a step in memory runs over have none loaded.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="why">Why it cannot run in the store, for the message.</param>
    public void RefuseRelations(Expression expression, string? why = null)
    {
        if (Relation(expression, navigations) is { } relation)
        {
            throw new NotSupportedException(
                $"'{relation}' is a relation, which is read by the store or not at all, and the step that reads it would run client-side" +
                $"{(why is null ? string.Empty : $": {why}")}. Put it before the step the store cannot run, or filter by it in the options.");
        }
    }

    /// <summary>
    ///     Refuses what an aggregate computes in memory when it reads a relation off a row that has none loaded: it would
    ///     answer for rows without it.
    /// </summary>
    /// <param name="computed">The selector, or the test.</param>
    /// <param name="navigations">The model's navigations.</param>
    /// <param name="loaded">Whether the read loads a navigation of that name beside its rows.</param>
    public static void RefuseUnloaded(LambdaExpression computed, Func<Type, PropertyInfo, RelationNavigation?> navigations,
        Func<string, bool> loaded)
    {
        if (Relation(computed, (owner, member) => loaded(member.Name) ? null : navigations(owner, member)) is { } relation)
        {
            throw new NotSupportedException(
                $"'{computed.Body}' reads '{relation}', a relation the store does not compute with and the rows do not carry in memory.");
        }
    }

    private static string? Relation(Expression expression, Func<Type, PropertyInfo, RelationNavigation?> navigations)
    {
        var finder = new RelationFinder(navigations);
        finder.Visit(expression);
        return finder.Found;
    }

    private Expression Applied(Expression expression)
    {
        RefuseRelations(expression);
        return PredicateNormalizer.NullSafe(new Rewriter(entity, key, nullsLargest).Visit(expression.ReplaceSpans()));
    }

    /// <summary>Finds a member that is a relation of the row a lambda reads.</summary>
    private sealed class RelationFinder(Func<Type, PropertyInfo, RelationNavigation?> navigations) : ExpressionVisitor
    {
        public string? Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (Found is null && node is { Member: PropertyInfo property, Expression: { } owner } && Row(owner) is { } row
                && navigations(row, property) is not null)
            {
                Found = $"{row.Name}.{property.Name}";
            }

            return base.VisitMember(node);
        }

        /// <summary>The type of what the member is read from, when that comes from a lambda's row.</summary>
        private static Type? Row(Expression owner)
        {
            while (owner is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } conversion)
            {
                owner = conversion.Operand;
            }

            var type = owner.Type;
            while (owner is MemberExpression { Expression: { } inner })
            {
                owner = inner;
            }

            // The row itself, or the one an operator picks (rows.First()).
            return owner is ParameterExpression
                   || owner is MethodCallExpression { Method.DeclaringType: { } declaring }
                   && (declaring == typeof(Queryable) || declaring == typeof(Enumerable))
                ? type
                : null;
        }
    }

    /// <summary>Gives each sort the store's order, and each step that compares rows the key to compare them by.</summary>
    private sealed class Rewriter(Type entity, IReadOnlyList<PropertyInfo> key, bool nullsLargest) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = (MethodCallExpression)base.VisitMethodCall(node);
            var method = visited.Method;
            if ((method.DeclaringType != typeof(Queryable) && method.DeclaringType != typeof(Enumerable)) || !method.IsGenericMethod)
            {
                return visited;
            }

            var types = method.GetGenericArguments();
            switch (method.Name, visited.Arguments.Count)
            {
                // A key that places its nulls orders itself.
                case (nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending) or nameof(Queryable.ThenBy)
                    or nameof(Queryable.ThenByDescending), 2) when types[1] != typeof(PlacedKey):
                    return With(visited, typeof(IComparer<>).MakeGenericType(types[1]),
                        Activator.CreateInstance(typeof(StoreOrder<>).MakeGenericType(types[1]), args: [nullsLargest])!);
                case (nameof(Queryable.Distinct), 1) when types[0] == entity:
                case (nameof(Queryable.Union) or nameof(Queryable.Intersect) or nameof(Queryable.Except) or nameof(Queryable.Contains), 2)
                    when types[0] == entity:
                    return With(visited, typeof(IEqualityComparer<>).MakeGenericType(entity),
                        Activator.CreateInstance(typeof(SameKey<>).MakeGenericType(entity), args: [key])!);
                default:
                    return visited;
            }
        }

        /// <summary>The same operator, in the form that takes a comparer.</summary>
        private static MethodCallExpression With(MethodCallExpression call, Type comparerType, object comparer)
        {
            var form = call.Method.DeclaringType!.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(candidate => candidate.Name == call.Method.Name && candidate.GetParameters() is var parameters
                                     && parameters.Length == call.Arguments.Count + 1
                                     && parameters[^1].ParameterType is { IsGenericType: true } last
                                     && last.GetGenericTypeDefinition() == comparerType.GetGenericTypeDefinition());
            return Expression.Call(form.MakeGenericMethod(call.Method.GetGenericArguments()),
                [.. call.Arguments, Expression.Constant(comparer, comparerType)]);
        }
    }

    /// <summary>A key's order as the store's <c>ORDER BY</c> has it. A descending sort inverts it whole, nulls included, as the store does.</summary>
    private sealed class StoreOrder<TKey>(bool nullsLargest) : IComparer<TKey>
    {
        public int Compare(TKey? x, TKey? y) => ReadShapes.CompareKeys(x, y, nullsFirst: !nullsLargest);
    }

    /// <summary>Two rows with one key are one row, whichever read each came from.</summary>
    private sealed class SameKey<T>(IReadOnlyList<PropertyInfo> key) : IEqualityComparer<T>
    {
        public bool Equals(T? x, T? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && key.All(member => Equals(member.GetValue(x), member.GetValue(y))));

        public int GetHashCode(T row) => key.Aggregate(0, (hash, member) => HashCode.Combine(hash, member.GetValue(row)));
    }

    /// <summary>LINQ to Objects, each query put under the rules as it runs.</summary>
    private sealed class Provider(StoreRules rules) : IQueryProvider
    {
        public StoreRules Rules { get; } = rules;

        public IQueryable CreateQuery(Expression expression)
        {
            var element = Memory.CreateQuery(expression).ElementType;
            return (IQueryable)Activator.CreateInstance(typeof(Rows<>).MakeGenericType(element), this, expression)!;
        }

        public IQueryable<TElement> CreateQuery<TElement>(Expression expression) => new Rows<TElement>(this, expression);

        public object? Execute(Expression expression) => Memory.Execute(Rules.Applied(expression));

        public TResult Execute<TResult>(Expression expression) => Memory.Execute<TResult>(Rules.Applied(expression));
    }

    private sealed class Rows<T>(Provider provider, Expression expression) : IOrderedQueryable<T>
    {
        public Type ElementType => typeof(T);

        public Expression Expression { get; } = expression;

        public IQueryProvider Provider => provider;

        public IEnumerator<T> GetEnumerator() => Memory.CreateQuery<T>(provider.Rules.Applied(Expression)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
