using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     Puts a filter document of this engine's in place of each test of a document that computes (<c>x.Total * x.Quantity &gt;
///     100</c>, <c>x.PlacedAt.Year == 2026</c>). The driver translates most of them itself, but takes a null for a value below
///     every other, keeps the fraction a cast drops, and has no rounding away from zero. A test that computes nothing stays
///     the driver's, and so does one this engine has no expression for.
/// </summary>
internal sealed class MongoComputedFilters : System.Linq.Expressions.ExpressionVisitor
{
    private static readonly MethodInfo Inject = typeof(LinqExtensions).GetMethods()
        .Single(method => method.Name == nameof(LinqExtensions.Inject) && method.GetParameters().Length == 1);

    /// <summary>What the driver compares, whose doubles are ones the documents hold with their digits.</summary>
    private static readonly SingleCasts Singles = new(number => new Doubles().KeepDigits(number));

    /// <summary>The methods that hand on the documents they are given, so that a predicate after them is still of a document.</summary>
    private static readonly HashSet<string> Passing =
    [
        nameof(Queryable.Where), nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending), nameof(Queryable.ThenBy),
        nameof(Queryable.ThenByDescending), nameof(Queryable.Skip), nameof(Queryable.Take), "AppendStage",
    ];

    /// <summary>Rewrites a predicate over a document, or the predicates of a query of documents.</summary>
    /// <param name="expression">The predicate or the query, normalized.</param>
    /// <remarks>What is left to the driver, as an embedded list's predicate is, has a double cast to a float in it as a range.</remarks>
    public static Expression Rewrite(Expression expression) => Singles.Visit(OfDocuments(expression));

    private static Expression OfDocuments(Expression expression) =>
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

    /// <summary>Reads whether every double of an expression is held with its digits: a text is not ordered as its number is, and a whole number takes no bound between two.</summary>
    private sealed class Doubles : System.Linq.Expressions.ExpressionVisitor
    {
        private bool _kept = true;

        public bool KeepDigits(Expression number)
        {
            Visit(number);
            return _kept;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            _kept &= (Nullable.GetUnderlyingType(node.Type) ?? node.Type) != typeof(double) || node.Expression is not { } owner || Nullable.GetUnderlyingType(owner.Type) is not null
                      || BsonSerializer.LookupSerializer(owner.Type) is not IBsonDocumentSerializer document || !document.TryGetMemberSerializationInfo(node.Member.Name, out var held)
                      || MongoValueRenderer.Representation(held.Serializer) is BsonType.Double or BsonType.Decimal128;
            return base.VisitMember(node);
        }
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
                                                 && FilterInterpreter.Interpret(FilterInterpreter.ToNode(predicate)) is var filter && Computes(filter, document.Type)
                ? new MongoValueRenderer(document.Type).Filter(filter)
                : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static bool Computes(QueryFilter filter, Type document) => filter switch
    {
        _ when MongoValueRenderer.Doubled(filter, document) is not null => true,
        ValueFilter or ValueInFilter or ValueTextFilter or EmptyTextFilter { OrWhiteSpace: true } => true,
        EmptyTextFilter empty => empty.Text is not ColumnValue,
        NegatedOrderFilter negated => Computes(negated.Reversed, document),
        LogicalFilter logical => logical.Operands.Any(operand => Computes(operand, document)),
        _ => false,
    };
}
