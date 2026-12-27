using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;

namespace eQuantic.Core.Data.CosmosDb.Migration;

/// <summary>
///     Applies provider-agnostic <see cref="MigrationOperation" />s to Azure Cosmos DB through the SDK: it
///     creates containers (with their partition key and TTL), declares composite indexes, converts and renames
///     fields and runs data updates by querying the affected items and patching them, and hands the raw database
///     to escape-hatch steps. Typed member selectors are resolved to camelCase paths (matching the serializer).
/// </summary>
/// <remarks>
///     Each step takes effect as it runs, and a migration that stopped before it was recorded runs again whole. A step then
///     finds the change an earlier run made, and passes when the database is already as it would leave it. What a
///     <see cref="RunOperation" /> does runs again as it was written.
/// </remarks>
public sealed class CosmosMigrationExecutor : IMigrationExecutor
{
    private static readonly MethodInfo ApplyUpdateMethod =
        typeof(CosmosMigrationExecutor).GetMethod(nameof(ApplyUpdateAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly Database _database;
    private readonly CosmosModel _model;
    private readonly CosmosMigrationExecutionContext _context;

    /// <summary>Initializes the executor.</summary>
    /// <param name="database">The target database.</param>
    /// <param name="model">The Cosmos model (container names, partition keys and ids per entity).</param>
    public CosmosMigrationExecutor(Database database, CosmosModel model)
    {
        _database = database;
        _model = model;
        _context = new CosmosMigrationExecutionContext(database);
    }

    /// <inheritdoc />
    public async Task ApplyAsync(IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken = default)
    {
        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (operation)
            {
                case EnsureCollectionOperation ensure:
                    await EnsureContainerAsync(ensure, cancellationToken).ConfigureAwait(false);
                    break;
                case EnsureIndexOperation index:
                    await EnsureCompositeIndexAsync(index, cancellationToken).ConfigureAwait(false);
                    break;
                case AddFieldOperation add:
                    await AddFieldAsync(add, cancellationToken).ConfigureAwait(false);
                    break;
                case DropFieldOperation:
                    throw new NotSupportedException(
                        "Cosmos DB has no set-based update to unset a field; remove the property (writes drop it per " +
                        "document), or rewrite the documents with a Run(...) step.");
                case ConvertFieldOperation convert:
                    await ConvertFieldAsync(convert, cancellationToken).ConfigureAwait(false);
                    break;
                case RenameFieldOperation rename:
                    await RenameFieldAsync(rename, cancellationToken).ConfigureAwait(false);
                    break;
                case UpdateOperation update:
                    await ((Task)ApplyUpdateMethod.MakeGenericMethod(update.EntityType).Invoke(this, [update, cancellationToken])!)
                        .ConfigureAwait(false);
                    break;
                case DropCollectionOperation discard:
                    await DropContainerAsync(discard, cancellationToken).ConfigureAwait(false);
                    break;

                case RenameCollectionOperation:
                    throw new NotSupportedException(
                        "Cosmos DB cannot rename a container: the name is fixed when it is created. Create the new " +
                        "container, copy the documents across, and delete the old one once the readers have moved.");

                case ResizeFieldOperation:
                    // A document's property has whatever size its value needs; there is no declaration to restate.
                    break;

                case RunOperation run:
                    await run.Action(_context, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported migration operation '{operation.GetType().Name}'.");
            }
        }
    }

    // -------------------------------------------------------------- operations

    private async Task EnsureContainerAsync(EnsureCollectionOperation operation, CancellationToken cancellationToken)
    {
        var configuration = _model.For(operation.EntityType);
        var properties = configuration.HasHierarchicalPartitionKey
            ? new ContainerProperties(configuration.ContainerName, (IReadOnlyList<string>)configuration.PartitionKeyPaths.ToList())
            : new ContainerProperties(configuration.ContainerName, configuration.PartitionKeyPaths[0]);
        if (configuration.DefaultTimeToLiveSeconds is { } ttl)
        {
            properties.DefaultTimeToLive = ttl;
        }

        // The model's ordered-read declaration (two or more paths) lands as a composite index on the policy.
        if (configuration.ClusteringPaths.Count > 1)
        {
            var composite = new Collection<CompositePath>();
            foreach (var (path, descending) in configuration.ClusteringPaths)
            {
                composite.Add(new CompositePath
                {
                    Path = path,
                    Order = descending ? CompositePathSortOrder.Descending : CompositePathSortOrder.Ascending,
                });
            }

            properties.IndexingPolicy.CompositeIndexes.Add(composite);
        }

        await _database.CreateContainerIfNotExistsAsync(properties, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureCompositeIndexAsync(EnsureIndexOperation operation, CancellationToken cancellationToken)
    {
        if (operation.Method != IndexMethod.Default)
        {
            throw new NotSupportedException(
                $"Cosmos DB has no '{operation.Method}' index structure; indexing is declared on the container's policy via Run(...).");
        }

        if (operation.Filter is not null)
        {
            throw new NotSupportedException(
                "Cosmos DB has no filtered indexes; include/exclude paths on the container's indexing policy via Run(...).");
        }

        if (operation.ExpireAfter is not null)
        {
            throw new NotSupportedException(
                "Cosmos DB expires documents with the container's DefaultTimeToLive (declared on the model), not a TTL index.");
        }

        // Cosmos indexes every path by default, so a single-key index needs no declaration; only composite
        // indexes (used by multi-field ORDER BY) must be added to the container's indexing policy.
        if (operation.Keys.Count < 2)
        {
            return;
        }

        var container = _database.GetContainer(_model.For(operation.EntityType).ContainerName);
        var properties = (await container.ReadContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Resource;

        var composite = new Collection<CompositePath>();
        foreach (var key in operation.Keys)
        {
            composite.Add(new CompositePath
            {
                Path = FieldPath(key.Selector),
                Order = key.Descending ? CompositePathSortOrder.Descending : CompositePathSortOrder.Ascending,
            });
        }

        var paths = composite.Select(path => (path.Path, path.Order)).ToList();
        var exists = properties.IndexingPolicy.CompositeIndexes.Any(existing =>
            existing.Select(path => (path.Path, path.Order)).SequenceEqual(paths));
        if (!exists)
        {
            properties.IndexingPolicy.CompositeIndexes.Add(composite);
            await container.ReplaceContainerAsync(properties, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Writes a newly mapped field into the documents that predate it, when the model says what they hold.
    ///     <para>
    ///         A container needs no declaration to accept a new field. What it needs is the documents already
    ///         there: absent the field, deserialization hands the application <c>default(T)</c>, which reads as a
    ///         value somebody chose. <c>[DefaultValue]</c> on the member is what says otherwise; without it this
    ///         stays a no-op, because there is nothing to write.
    ///     </para>
    ///     <para>
    ///         Cosmos has no set-based update, so this costs one read and one patch per document that lacks the
    ///         field — the price is real and it is the reason the query filters on absence rather than rewriting
    ///         everything.
    ///     </para>
    /// </summary>
    private async Task AddFieldAsync(AddFieldOperation operation, CancellationToken cancellationToken)
    {
        var member = MemberVocabulary.Find(operation.EntityType, operation.Field.GetMemberName());
        if (!MemberVocabulary.TryDefaultValue(member, out var value))
        {
            return;
        }

        var configuration = _model.For(operation.EntityType);
        var container = _database.GetContainer(configuration.ContainerName);
        var field = FieldElement(operation.Field);
        var partitionField = FlatPartitionField(configuration);
        var declared = Held(member!, value, CosmosStoredForms.Of(_database.Client));

        var query = new QueryDefinition(
            $"SELECT c[\"id\"], c[\"{partitionField}\"] FROM c WHERE NOT IS_DEFINED(c[\"{field}\"])");

        await ForEachDocumentAsync(container, query, async (_, id, partitionKey) =>
        {
            await container.PatchItemAsync<JsonObject>(id, partitionKey,
                [PatchOperation.Add("/" + field, declared)], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }, partitionField, cancellationToken).ConfigureAwait(false);
    }

    private async Task ConvertFieldAsync(ConvertFieldOperation operation, CancellationToken cancellationToken)
    {
        var configuration = _model.For(operation.EntityType);
        var container = _database.GetContainer(configuration.ContainerName);
        var field = FieldElement(operation.Field);
        var partitionField = FlatPartitionField(configuration);

        var query = new QueryDefinition(
            $"SELECT c[\"id\"], c[\"{partitionField}\"], c[\"{field}\"] FROM c WHERE {TypeCheck(operation.From)}(c[\"{field}\"])");

        await ForEachDocumentAsync(container, query, async (document, id, partitionKey) =>
        {
            var converted = ConvertScalar(document[field], operation.From, operation.To);
            await container.PatchItemAsync<JsonObject>(id, partitionKey,
                [PatchOperation.Set("/" + field, converted)], cancellationToken: cancellationToken).ConfigureAwait(false);
        }, partitionField, cancellationToken).ConfigureAwait(false);
    }

    private async Task RenameFieldAsync(RenameFieldOperation operation, CancellationToken cancellationToken)
    {
        var configuration = _model.For(operation.EntityType);
        var container = _database.GetContainer(configuration.ContainerName);
        var field = operation.CurrentName ?? FieldElement(operation.Field!);
        var partitionField = FlatPartitionField(configuration);

        var query = new QueryDefinition(
            $"SELECT c[\"id\"], c[\"{partitionField}\"] FROM c WHERE IS_DEFINED(c[\"{field}\"])");

        await ForEachDocumentAsync(container, query, async (_, id, partitionKey) =>
        {
            await container.PatchItemAsync<JsonObject>(id, partitionKey,
                [PatchOperation.Move("/" + field, "/" + operation.NewName)], cancellationToken: cancellationToken).ConfigureAwait(false);
        }, partitionField, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Drops a container. One that is not there leaves nothing to drop: an earlier run dropped it and did not record it, or
    ///     the database was created after it left the model. The 404 does not say that by itself, since a database that is not
    ///     there answers the same, so the database is read, and its own 404 is what the step then fails with.
    /// </summary>
    private async Task DropContainerAsync(DropCollectionOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            await _database.GetContainer(operation.Name).DeleteContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException missing) when (missing.StatusCode == HttpStatusCode.NotFound)
        {
            await _database.ReadAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyUpdateAsync<TEntity>(UpdateOperation operation, CancellationToken cancellationToken) where TEntity : class
    {
        var configuration = _model.For(typeof(TEntity));
        var container = _database.GetContainer(configuration.ContainerName);
        var forms = CosmosStoredForms.Of(_database.Client);
        var predicate = CosmosPredicates.Rendered((Expression<Func<TEntity, bool>>)operation.Predicate, _model, forms);
        var patch = operation.Sets
            .Select(assignment => PatchOperation.Set(FieldPath(assignment.Field),
                Unconverted(assignment.Field.Body) is MemberExpression { Member: var member } ? Held(member, assignment.Value, forms) : assignment.Value))
            .ToList();

        var items = await CosmosQueries.ReadAsync(CosmosQueries.Open<TEntity>(container).Where(predicate), cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(items.Select(item => container.PatchItemAsync<TEntity>(
                configuration.GetId(item), configuration.GetPartitionKey(item), patch, cancellationToken: cancellationToken)))
            .ConfigureAwait(false);
    }

    // -------------------------------------------------------------- helpers

    private static async Task ForEachDocumentAsync(Container container, QueryDefinition query,
        Func<JsonObject, string, PartitionKey, Task> apply, string partitionField, CancellationToken cancellationToken)
    {
        using var iterator = container.GetItemQueryIterator<JsonObject>(query);
        while (iterator.HasMoreResults)
        {
            foreach (var document in await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = document["id"]!.GetValue<string>();
                await apply(document, id, ToPartitionKey(document[partitionField])).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     The flat partition-key field the per-document data operations read back. A hierarchical key has no
    ///     single field to read — those migrations rewrite documents through <c>Run(...)</c> instead.
    /// </summary>
    private static string FlatPartitionField(CosmosEntityConfiguration configuration) =>
        configuration.HasHierarchicalPartitionKey
            ? throw new NotSupportedException(
                $"'{configuration.EntityType.Name}' declares a hierarchical partition key; this per-document migration " +
                "cannot address items through a single field — rewrite the documents with a Run(...) step.")
            : configuration.PartitionKeyPaths[0].TrimStart('/');

    /// <summary>
    ///     A value as a document holds it for the member it is given to, which may be of another type: an attribute gives a zero to a
    ///     decimal, or its number or its name to an enum, and C# widens the member a set names (<c>Set(x => x.Stars, 5)</c>, of a short).
    /// </summary>
    private static object? Held(MemberInfo member, object? value, CosmosStoredForms forms)
    {
        var type = CosmosStoredForms.TypeOf(member);
        if (value is null || type.IsInstanceOfType(value))
        {
            return forms.Stored(member, value);
        }

        switch (value)
        {
            case DateTimeOffset moment when type == typeof(DateTime):
                return forms.Stored(member, moment.UtcDateTime);
            case DateTime date when type == typeof(DateTimeOffset):
                return forms.Stored(member, new DateTimeOffset(date));
            case string name when type.IsEnum && Enum.GetNames(type).Contains(name):
                return forms.Stored(member, Enum.Parse(type, name));
            case var _ when (value is Enum || ValueInterpreter.IsNumber(value.GetType())) && (type.IsEnum || ValueInterpreter.IsNumber(type)):
                var isWhole = type.IsEnum || ValueInterpreter.Integral(type);
                return isWhole && (CosmosNumber.IsNaN(value) || CosmosNumber.As(type, value).Beside != 0)
                    ? throw new NotSupportedException(string.Create(CultureInfo.InvariantCulture, $"The migration gives '{member.Name}' {value}, which a '{type.Name}' cannot be."))
                    : forms.Stored(member, isWhole ? CosmosNumber.As(type, value).Value : Convert.ChangeType(value, type, CultureInfo.InvariantCulture));
            default:
                // A default may be declared in the form a document holds: the label of an enum, or a date's text.
                return forms.Reads(member, value) ? value
                    : throw new NotSupportedException(string.Create(CultureInfo.InvariantCulture, $"The migration gives '{member.Name}' '{value}', which the converter of the member does not read."));
        }
    }

    private static Expression Unconverted(Expression expression) =>
        expression is UnaryExpression { NodeType: ExpressionType.Convert } conversion ? Unconverted(conversion.Operand) : expression;

    private static string FieldPath(LambdaExpression selector) =>
        "/" + string.Join("/", CosmosNaming.StoredPath(selector));

    private static string FieldElement(LambdaExpression selector) =>
        string.Join(".", CosmosNaming.StoredPath(selector));

    private static PartitionKey ToPartitionKey(JsonNode? node) => node?.GetValueKind() switch
    {
        null or System.Text.Json.JsonValueKind.Null => PartitionKey.Null,
        System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => new PartitionKey(node.GetValue<bool>()),
        System.Text.Json.JsonValueKind.Number => new PartitionKey(node.GetValue<double>()),
        _ => new PartitionKey(node!.GetValue<string>()),
    };

    private static string TypeCheck(MigrationFieldType type) => type switch
    {
        MigrationFieldType.String or MigrationFieldType.DateTime or MigrationFieldType.Guid or MigrationFieldType.ObjectId => "IS_STRING",
        MigrationFieldType.Boolean => "IS_BOOL",
        MigrationFieldType.Int32 or MigrationFieldType.Int64 or MigrationFieldType.Double or MigrationFieldType.Decimal => "IS_NUMBER",
        _ => throw new NotSupportedException($"Cannot test for the migration field type '{type}'."),
    };

    private static object? ConvertScalar(JsonNode? node, MigrationFieldType from, MigrationFieldType to)
    {
        if (node is null)
        {
            return null;
        }

        var text = from == MigrationFieldType.String
            ? node.GetValue<string>()
            : node.GetValue<double>().ToString(CultureInfo.InvariantCulture);

        return to switch
        {
            MigrationFieldType.String => text,
            MigrationFieldType.Boolean => Convert.ToBoolean(text, CultureInfo.InvariantCulture),
            MigrationFieldType.Int32 => Convert.ToInt32(text, CultureInfo.InvariantCulture),
            MigrationFieldType.Int64 => Convert.ToInt64(text, CultureInfo.InvariantCulture),
            MigrationFieldType.Double => Convert.ToDouble(text, CultureInfo.InvariantCulture),
            MigrationFieldType.Decimal => Convert.ToDecimal(text, CultureInfo.InvariantCulture),
            _ => throw new NotSupportedException($"Converting a field to '{to}' is not supported by the Cosmos migration executor."),
        };
    }
}
