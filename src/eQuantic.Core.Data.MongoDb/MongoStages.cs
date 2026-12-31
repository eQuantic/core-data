using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;

namespace eQuantic.Core.Data.MongoDb;

/// <summary>
///     The aggregation stages the read shapes add to a pipeline where LINQ has no word for them: a sort that places
///     nulls against MongoDB's own order (nulls and missing fields sort as the smallest value), a <c>$lookup</c> with
///     a pipeline for a shaped include, and the <c>$lookup</c> + <c>$count</c> of a relation count. Members render
///     through the driver's own serializers, so a renamed member sorts and filters by its stored name.
/// </summary>
internal static class MongoStages
{
    private const string KeyField = "__eq_key";
    private const string NullFlag = "__eq_null";
    private const string RankField = "__eq_rank";

    /// <summary>The stored field a member selector names (<c>x =&gt; x.Position</c> → <c>"Position"</c>, or its rename).</summary>
    public static string FieldName<T>(LambdaExpression selector) =>
        new ExpressionFieldDefinition<T>(Unconverted(selector)).Render(Args<T>()).FieldName;

    /// <summary>The stored field a member selector over <paramref name="type" /> names (untyped).</summary>
    public static string FieldName(Type type, LambdaExpression selector) =>
        (string)typeof(MongoStages).GetMethod(nameof(FieldName), 1, [typeof(LambdaExpression)])!
            .MakeGenericMethod(type).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [selector], null)!;

    /// <summary>The stored field a member selector over <paramref name="type" /> names, and how the driver writes it.</summary>
    public static (string Name, IBsonSerializer Serializer) Field(Type type, LambdaExpression selector) =>
        ((string, IBsonSerializer))typeof(MongoStages).GetMethod(nameof(Rendered), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [selector], null)!;

    private static (string Name, IBsonSerializer Serializer) Rendered<T>(LambdaExpression selector)
    {
        var field = new ExpressionFieldDefinition<T>(selector).Render(Args<T>());
        return (field.FieldName, field.FieldSerializer);
    }

    /// <summary>Renders a predicate over <typeparamref name="T" /> as a <c>$match</c> filter document.</summary>
    public static BsonDocument Filter<T>(LambdaExpression predicate) =>
        Builders<T>.Filter.Where((Expression<Func<T, bool>>)MongoPredicates.Rendered(predicate)).Render(Args<T>());

    /// <summary>Renders a predicate over <paramref name="type" /> as a <c>$match</c> filter document (untyped).</summary>
    public static BsonDocument Filter(Type type, LambdaExpression predicate) =>
        (BsonDocument)typeof(MongoStages).GetMethod(nameof(Filter), 1, [typeof(LambdaExpression)])!
            .MakeGenericMethod(type).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [predicate], null)!;

    /// <summary>Whether every sort places nulls where MongoDB already puts them (first ascending, last descending).</summary>
    public static bool NaturalNulls(IReadOnlyList<MemorySort> sorts) =>
        sorts.All(sort => ReadShapes.IsNullsSmallest(sort.Nulls, sort.Descending));

    /// <summary>
    ///     Whether a plain LINQ order says what the sorts mean: nulls where MongoDB puts them, no key an enum stored as its
    ///     labels, which the server would order by the labels' text where C# orders the members' values, and none computed,
    ///     which the driver computes of a null in ways of its own.
    /// </summary>
    public static bool NativeOrder(IReadOnlyList<MemorySort> sorts) =>
        NaturalNulls(sorts) && sorts.All(sort => !SortsByLabels(sort.Key) && IsTheDrivers(sort.Key));

    private static bool IsTheDrivers(LambdaExpression key)
    {
        try
        {
            return Read(key) is ColumnValue;
        }
        catch (NotSupportedException) when (IsOfTheRow(Unconverted(key).Body))
        {
            // What .NET says of a member and this library has no function for (x.PlacedAt.Millisecond), the driver may have.
            return true;
        }
    }

    private static bool IsOfTheRow(Expression member) => member switch
    {
        ParameterExpression => true,
        MemberExpression { Expression: { } owner } access => IsOfTheRow(owner) && RelationOf(owner.Type, access.Member) is null,
        _ => false,
    };

    private static RelationNavigation? RelationOf(Type owner, MemberInfo member) =>
        member is PropertyInfo property ? MongoPredicates.Navigation(owner, property) : null;

    /// <summary>Whether a key is computed for each document, which no index of a member serves.</summary>
    public static bool IsComputed(LambdaExpression key) => !IsTheDrivers(key) && Read(key) is not ColumnValue;

    /// <summary>What a sort orders by.</summary>
    private static QueryValue Read(LambdaExpression key)
    {
        try
        {
            return SortKey.Read(key, new ValueRelations(MongoPredicates.Navigation, MongoPredicates.Navigation))!;
        }
        catch (NotSupportedException refusal)
        {
            throw Refused(key, refusal);
        }
    }

    private static NotSupportedException Refused(LambdaExpression key, NotSupportedException refusal) => new(
        $"MongoDB cannot order by '{key.Body}': {refusal.Message.TrimEnd('.')}. Store the value as a member of the document, or order " +
        "the documents of a bounded read in the application.", refusal);

    /// <summary>Whether a sort key is a member whose enum is stored as its labels.</summary>
    public static bool SortsByLabels(LambdaExpression key) => MongoModeling.IsLabelEnum(Unconverted(key).Body.Type);

    /// <summary>
    ///     The stages ordering by <paramref name="sorts" />: a plain <c>$sort</c> when nulls go where MongoDB puts them,
    ///     otherwise a flag per such key (<c>{ $in: [{ $type: "$f" }, ["null", "missing"]] }</c>) sorted before the key,
    ///     then removed. A key whose enum is stored as its labels sorts by the value of the member each label stands for
    ///     (<c>{ $switch: { branches: [{ case: { $eq: ["$f", "low"] }, then: 1 }, …], default: null } }</c>), as C# orders
    ///     the enum, and that rank is removed too. A computed key is a field as well, added before the sort and removed after it.
    /// </summary>
    public static IReadOnlyList<BsonDocument> Sort<T>(IReadOnlyList<MemorySort> sorts)
    {
        var keys = new BsonDocument();
        var flags = new BsonDocument();
        var order = new BsonDocument();
        for (var index = 0; index < sorts.Count; index++)
        {
            var sort = sorts[index];
            var value = Read(sort.Key);
            string field;
            var key = field = value is ColumnValue column ? new MongoValueRenderer(typeof(T)).Field(column.Path).Name : KeyField + index;
            if (value is not ColumnValue)
            {
                keys.Add(key, Computed<T>(sort.Key, value));
            }
            else if (SortsByLabels(sort.Key))
            {
                key = RankField + index;
                flags.Add(key, Rank(Unconverted(sort.Key).Body.Type, field));
            }

            if (!ReadShapes.IsNullsSmallest(sort.Nulls, sort.Descending))
            {
                var flag = NullFlag + index;
                flags.Add(flag, new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$in", new BsonArray { new BsonDocument("$type", "$" + field), new BsonArray { "null", "missing" } }),
                    1,
                    0,
                }));

                // The flag is 1 for a null: first sorts it descending, last ascending.
                order.Add(flag, sort.Nulls == NullsOrder.First ? -1 : 1);
            }

            if (!order.Contains(key))
            {
                order.Add(key, sort.Descending ? -1 : 1);
            }
        }

        // A flag reads the key added before it.
        var added = new[] { keys, flags }.Where(fields => fields.ElementCount > 0).ToList();
        List<BsonDocument> stages = [.. added.Select(fields => new BsonDocument("$addFields", fields)), new BsonDocument("$sort", order)];
        if (added.Count > 0)
        {
            stages.Add(new BsonDocument("$project", new BsonDocument(added.SelectMany(fields => fields.Names).Select(name => new BsonElement(name, 0)))));
        }

        return stages;
    }

    private static BsonValue Computed<T>(LambdaExpression key, QueryValue value)
    {
        try
        {
            return new MongoValueRenderer(typeof(T)).Order(value);
        }
        catch (NotSupportedException refusal)
        {
            throw Refused(key, refusal);
        }
    }

    /// <summary>The value of the member each label of <paramref name="enumType" /> stands for, of the field's label; null otherwise.</summary>
    private static BsonDocument Rank(Type enumType, string field) =>
        new("$switch", new BsonDocument
        {
            {
                "branches", new BsonArray(EnumOrder.Ranks(Nullable.GetUnderlyingType(enumType) ?? enumType).Select(rank =>
                    new BsonDocument
                    {
                        { "case", new BsonDocument("$eq", new BsonArray { "$" + field, rank.Key }) },
                        { "then", rank.Value is >= long.MinValue and <= long.MaxValue && decimal.Truncate(rank.Value) == rank.Value
                            ? new BsonInt64((long)rank.Value)
                            : new BsonDecimal128(rank.Value) },
                    }))
            },
            { "default", BsonNull.Value },
        });

    /// <summary>Appends raw stages to a LINQ query, keeping its element type (and its serializer).</summary>
    public static IQueryable<T> Append<T>(IQueryable<T> query, IEnumerable<BsonDocument> stages)
    {
        var serializer = BsonSerializer.LookupSerializer<T>();
        foreach (var stage in stages)
        {
            query = query.AppendStage(new BsonDocumentPipelineStageDefinition<T, T>(stage, serializer));
        }

        return query;
    }

    /// <summary>
    ///     Appends raw stages to a LINQ query expression whose elements are <paramref name="elementType" />, keeping its
    ///     element type: the expression of the query <paramref name="provider" /> builds over it with the stages appended.
    /// </summary>
    public static Expression Append(Type elementType, IQueryProvider provider, Expression source, IEnumerable<BsonDocument> stages) =>
        (Expression)typeof(MongoStages).GetMethod(nameof(AppendTo), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(elementType).Invoke(null, BindingFlags.DoNotWrapExceptions, null, [provider, source, stages], null)!;

    private static Expression AppendTo<T>(IQueryProvider provider, Expression source, IEnumerable<BsonDocument> stages) =>
        Append(provider.CreateQuery<T>(source), stages).Expression;

    /// <summary>The element name a class-mapped member is stored under, or <c>null</c> when it is not mapped.</summary>
    public static string? ElementName(Type type, string member)
    {
        var classMap = BsonClassMap.LookupClassMap(type);
        if (classMap.IdMemberMap is { } id && string.Equals(id.MemberName, member, StringComparison.Ordinal))
        {
            return "_id";
        }

        return classMap.AllMemberMaps.FirstOrDefault(map => string.Equals(map.MemberName, member, StringComparison.Ordinal))?.ElementName;
    }

    private static RenderArgs<T> Args<T>() => new(BsonSerializer.LookupSerializer<T>(), BsonSerializer.SerializerRegistry);

    /// <summary>The key the driver orders by: a member without the cast it would compute for each document, which no index serves.</summary>
    public static LambdaExpression Native(LambdaExpression key) => SortKey.Member(key) is null ? key : Unconverted(key);

    private static LambdaExpression Unconverted(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
        {
            body = unary.Operand;
        }

        return ReferenceEquals(body, selector.Body) ? selector : Expression.Lambda(body, selector.Parameters);
    }
}
