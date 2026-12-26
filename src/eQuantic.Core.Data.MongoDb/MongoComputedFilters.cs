using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Linq;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     Puts a filter document of this engine's in place of each test of a document that computes (<c>x.Total * x.Quantity &gt;
///     100</c>, <c>x.PlacedAt.Year == 2026</c>). The driver translates most of them itself, but takes a null for a value below
///     every other, keeps the fraction a cast drops, and has no rounding away from zero. A test that computes nothing stays
///     the driver's, and so does one this engine has no expression for.
/// </summary>
internal sealed class MongoComputedFilters : ExpressionVisitor
{
    private static readonly MethodInfo Inject = typeof(LinqExtensions).GetMethods()
        .Single(method => method.Name == nameof(LinqExtensions.Inject) && method.GetParameters().Length == 1);

    /// <summary>The methods that hand on the documents they are given, so that a predicate after them is still of a document.</summary>
    private static readonly HashSet<string> Passing =
    [
        nameof(Queryable.Where), nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy),
        nameof(Queryable.ThenByDescending), nameof(Queryable.Skip), nameof(Queryable.Take), "AppendStage",
    ];

    /// <summary>Rewrites a predicate over a document, or the predicates of a query of documents.</summary>
    /// <param name="expression">The predicate or the query, normalized.</param>
    public static Expression Rewrite(Expression expression) =>
        expression is LambdaExpression { Parameters.Count: 1 } predicate && predicate.ReturnType == typeof(bool)
            ? Predicate(predicate)
            : new MongoComputedFilters().Visit(expression);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var visited = (MethodCallExpression)base.VisitMethodCall(node);
        if (visited.Method.DeclaringType != typeof(Queryable) || visited.Arguments is not [var source, UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } predicate }]
                                                               || predicate.ReturnType != typeof(bool) || !IsOfDocuments(source))
        {
            return visited;
        }

        var rewritten = Predicate(predicate);
        return ReferenceEquals(rewritten, predicate) ? visited : visited.Update(visited.Object, [source, Expression.Quote(rewritten)]);
    }

    private static bool IsOfDocuments(Expression source) => source switch
    {
        ConstantExpression => true,
        MethodCallExpression { Arguments: [var inner, ..] } call => Passing.Contains(call.Method.Name) && inner.Type.GetGenericArguments() is [var before]
                                                                                                      && call.Type.GetGenericArguments() is [var after] && before == after && IsOfDocuments(inner),
        _ => false,
    };

    private static LambdaExpression Predicate(LambdaExpression predicate)
    {
        var body = Clause(predicate.Body, predicate.Parameters[0]);
        return ReferenceEquals(body, predicate.Body) ? predicate : Expression.Lambda(predicate.Type, body, predicate.Parameters);
    }

    private static Expression Clause(Expression clause, ParameterExpression document)
    {
        switch (clause)
        {
            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } logical when logical.Type == typeof(bool):
                var (left, right) = (Clause(logical.Left, document), Clause(logical.Right, document));
                return logical.Update(left, logical.Conversion, right);
            case UnaryExpression { NodeType: ExpressionType.Not } negated when negated.Type == typeof(bool):
                return negated.Update(Clause(negated.Operand, document));
            default:
                return Computed(clause, document) is { } filter
                    ? Expression.Call(Inject.MakeGenericMethod(document.Type),
                        Expression.Constant(Activator.CreateInstance(typeof(BsonDocumentFilterDefinition<>).MakeGenericType(document.Type), filter),
                            typeof(FilterDefinition<>).MakeGenericType(document.Type)))
                    : clause;
        }
    }

    private static BsonDocument? Computed(Expression test, ParameterExpression document)
    {
        var predicate = Expression.Lambda(test, document);
        try
        {
            // A test across a relation is resolved into the related keys first, and its condition comes back here.
            return test.ReadsParameter(document) && RelationPredicates.Find(predicate, MongoPredicates.Navigation).Count == 0
                                                 && Cast(FilterInterpreter.Interpret(FilterInterpreter.ToNode(predicate)), document.Type) is var filter && Computes(filter)
                ? new MongoValueRenderer(document.Type).Filter(filter)
                : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    ///     A test of a decimal cast to a double, with the cast in it. The other stores take one for the other as C# does, and MongoDB
    ///     compares the two exactly: the double <c>9.9</c> is a little more than <c>9.9m</c>.
    /// </summary>
    private static QueryFilter Cast(QueryFilter filter, Type document)
    {
        return filter switch
        {
            ComparisonFilter { Value: double value } comparison when Doubled(comparison.Member) is { } cast =>
                new ValueFilter(cast, comparison.Operator, new ConstantValue(value, typeof(double))),
            InFilter among when among.Values.Any(value => value is double) && Doubled(among.Member) is { } cast => new ValueInFilter(cast, among.Values),
            LogicalFilter logical => new LogicalFilter(logical.Operator, logical.Operands.Select(operand => Cast(operand, document)).ToList()),
            _ => filter,
        };

        WidenedValue? Doubled(string path)
        {
            Type? type = document;
            foreach (var name in path.Split('.'))
            {
                type = type?.GetProperty(name)?.PropertyType;
            }

            return type == typeof(decimal) ? new WidenedValue(new ColumnValue(path, type), typeof(double))
                : type == typeof(decimal?) ? new WidenedValue(new ColumnValue(path, type), typeof(double?))
                : null;
        }
    }

    private static bool Computes(QueryFilter filter) => filter switch
    {
        ValueFilter or ValueInFilter or ValueTextFilter or EmptyTextFilter { OrWhiteSpace: true } => true,
        EmptyTextFilter empty => empty.Text is not ColumnValue,
        NegatedOrderFilter negated => Computes(negated.Reversed),
        LogicalFilter logical => logical.Operands.Any(Computes),
        _ => false,
    };
}
