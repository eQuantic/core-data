using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Linq.Expressions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Migration;

/// <summary>
///     Applies provider-agnostic <see cref="MigrationOperation" />s to MongoDB through the driver: it creates
///     collections and indexes, converts and renames fields across existing documents, runs data updates and
///     hands the raw database to escape-hatch steps. Typed member selectors are resolved to their stored BSON
///     element names (honouring <c>[BsonElement]</c> / class maps), so a migration never spells a field as a string.
/// </summary>
/// <remarks>
///     Each step takes effect as it runs, and a migration that stopped before it was recorded runs again whole. A step then
///     finds the change an earlier run made, and passes when the database is already as it would leave it. What a
///     <see cref="RunOperation" /> does runs again as it was written.
///     <para>
///         Each step waits for a majority of the replica set, whatever the client's write concern, as the record does
///         (<see cref="MongoMigrationHistory" />): a failover then leaves no record of a migration without its steps.
///     </para>
/// </remarks>
public sealed class MongoMigrationExecutor : IMigrationExecutor
{
    private static readonly MethodInfo ApplyUpdateMethod =
        typeof(MongoMigrationExecutor).GetMethod(nameof(ApplyUpdateAsync), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>What the server answers a rename whose old name is not there.</summary>
    private const int NamespaceNotFound = 26;

    private readonly IMongoDatabase _database;
    private readonly Func<Type, string> _collectionName;
    private readonly MongoMigrationExecutionContext _context;

    /// <summary>Initializes the executor for a database.</summary>
    /// <param name="database">The target database.</param>
    /// <param name="collectionName">
    ///     Resolves an entity type to its collection name; defaults to the type name, matching the repository's
    ///     default (<c>MongoUnitOfWork.CollectionName</c>).
    /// </param>
    public MongoMigrationExecutor(IMongoDatabase database, Func<Type, string>? collectionName = null)
    {
        _database = database.OnMajority();
        _collectionName = collectionName ?? MongoModeling.CollectionName;
        _context = new MongoMigrationExecutionContext(_database);
    }

    /// <inheritdoc />
    public async Task ApplyAsync(IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken = default)
    {
        await StartFromAMajorityAsync(cancellationToken).ConfigureAwait(false);

        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (operation)
            {
                case EnsureCollectionOperation ensure:
                    await EnsureCollectionAsync(ensure, cancellationToken).ConfigureAwait(false);
                    break;
                case EnsureIndexOperation index:
                    await EnsureIndexAsync(index, cancellationToken).ConfigureAwait(false);
                    break;
                case AddFieldOperation add:
                    await AddFieldAsync(add, cancellationToken).ConfigureAwait(false);
                    break;
                case DropFieldOperation drop:
                    await Collection(drop.EntityType).UpdateManyAsync(
                        FilterDefinition<BsonDocument>.Empty,
                        Builders<BsonDocument>.Update.Unset(drop.Field),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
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
                    await _database.DropCollectionAsync(discard.Name, cancellationToken).ConfigureAwait(false);
                    break;

                case RenameCollectionOperation move:
                    await RenameCollectionAsync(move, cancellationToken).ConfigureAwait(false);
                    break;

                case ResizeFieldOperation:
                    // A document's field has whatever size its value needs; there is no declaration to restate.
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

    /// <summary>
    ///     Waits until a majority has what the primary holds. A step passes over what it finds already made, and an earlier
    ///     run that was cut short may have left it on the primary alone: a failover would then take it back, after this run
    ///     passed over it. An update that matches nothing changes nothing, creates nothing, and is acknowledged once a
    ///     majority has every write before it. The runner's lock does as much when it is taken, but not every runner has one.
    /// </summary>
    private Task StartFromAMajorityAsync(CancellationToken cancellationToken) =>
        _database.GetCollection<BsonDocument>(MongoMigrationHistory.DefaultCollectionName).UpdateOneAsync(
            Builders<BsonDocument>.Filter.In("_id", Array.Empty<BsonValue>()),
            Builders<BsonDocument>.Update.Unset("_"),
            cancellationToken: cancellationToken);

    private async Task EnsureCollectionAsync(EnsureCollectionOperation operation, CancellationToken cancellationToken)
    {
        var name = _collectionName(operation.EntityType);
        var options = new ListCollectionNamesOptions { Filter = Builders<BsonDocument>.Filter.Eq("name", name) };
        using var cursor = await _database.ListCollectionNamesAsync(options, cancellationToken).ConfigureAwait(false);
        var existing = await cursor.AnyAsync(cancellationToken).ConfigureAwait(false);
        if (!existing)
        {
            await _database.CreateCollectionAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // The model's TTL declaration is part of the collection's schema: each document expires that long after
        // its date member (MongoDB's per-document TTL — the index carries expireAfterSeconds).
        if (MongoModeling.TimeToLive(operation.EntityType) is { } ttl)
        {
            var member = operation.EntityType.GetProperty(ttl.Member)
                         ?? throw new InvalidOperationException(
                             $"'{operation.EntityType.Name}' declares TTL on '{ttl.Member}', which is not a property.");
            var element = MongoFieldNames.Resolve(operation.EntityType, member);
            var keys = Builders<BsonDocument>.IndexKeys.Ascending(element);
            var indexOptions = new CreateIndexOptions
            {
                Name = $"ttl_{element}",
                ExpireAfter = TimeSpan.FromSeconds(ttl.Seconds),
            };
            await _database.GetCollection<BsonDocument>(name).Indexes
                .CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, indexOptions), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        // The ordered-read declaration materializes as one compound index with the declared directions.
        var clustering = MongoModeling.ClusteringKeys(operation.EntityType);
        if (clustering.Count > 0)
        {
            IndexKeysDefinition<BsonDocument>? clusteringKeys = null;
            foreach (var (memberName, descending) in clustering)
            {
                var member = operation.EntityType.GetProperty(memberName)
                             ?? throw new InvalidOperationException(
                                 $"'{operation.EntityType.Name}' clusters by '{memberName}', which is not a property.");
                var element = MongoFieldNames.Resolve(operation.EntityType, member);
                var next = descending
                    ? Builders<BsonDocument>.IndexKeys.Descending(element)
                    : Builders<BsonDocument>.IndexKeys.Ascending(element);
                clusteringKeys = clusteringKeys is null ? next : Builders<BsonDocument>.IndexKeys.Combine(clusteringKeys, next);
            }

            await _database.GetCollection<BsonDocument>(name).Indexes
                .CreateOneAsync(new CreateIndexModel<BsonDocument>(clusteringKeys,
                    new CreateIndexOptions { Name = "ix_clustering" }), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task EnsureIndexAsync(EnsureIndexOperation operation, CancellationToken cancellationToken)
    {
        if (operation.Method == IndexMethod.Gin)
        {
            throw new NotSupportedException(
                "MongoDB has no GIN structure (that is PostgreSQL); default indexes already cover documents and arrays.");
        }

        var collection = Collection(operation.EntityType);

        var keys = new BsonDocument();
        foreach (var key in operation.Keys)
        {
            var field = MongoFieldNames.Resolve(operation.EntityType, key.Selector);
            keys.Add(field, operation.Method == IndexMethod.Text ? "text" : key.Descending ? -1 : 1);
        }

        var options = new CreateIndexOptions<BsonDocument> { Unique = operation.Unique };
        if (operation.ExpireAfter is { } expireAfter)
        {
            options.ExpireAfter = expireAfter;
        }

        if (operation.Name is { } name)
        {
            options.Name = name;
        }

        if (operation.Filter is { } filter)
        {
            // The typed predicate renders through the driver, exactly as a query filter would.
            options.PartialFilterExpression = (FilterDefinition<BsonDocument>)RenderFilterMethod
                .MakeGenericMethod(operation.EntityType).Invoke(null, [filter])!;
        }

        var model = new CreateIndexModel<BsonDocument>(keys, options);
        await collection.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static readonly System.Reflection.MethodInfo RenderFilterMethod = typeof(MongoMigrationExecutor)
        .GetMethod(nameof(RenderFilter), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

    private static FilterDefinition<BsonDocument> RenderFilter<TEntity>(LambdaExpression filter)
    {
        var typed = (Expression<Func<TEntity, bool>>)filter;
        var registry = BsonSerializer.SerializerRegistry;
        var rendered = Builders<TEntity>.Filter.Where(typed)
            .Render(new RenderArgs<TEntity>(registry.GetSerializer<TEntity>(), registry));
        return new BsonDocumentFilterDefinition<BsonDocument>(rendered.AsBsonDocument);
    }

    private async Task ConvertFieldAsync(ConvertFieldOperation operation, CancellationToken cancellationToken)
    {
        var collection = Collection(operation.EntityType);
        var field = MongoFieldNames.Resolve(operation.EntityType, operation.Field);

        var convert = new BsonDocument("$convert", new BsonDocument
        {
            { "input", "$" + field },
            { "to", ToConvertTypeName(operation.To) },
            { "onError", "$" + field },
            { "onNull", BsonNull.Value },
        });

        PipelineDefinition<BsonDocument, BsonDocument> pipeline = new BsonDocument[]
        {
            new("$set", new BsonDocument(field, convert)),
        };

        var update = new PipelineUpdateDefinition<BsonDocument>(pipeline);
        await collection.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, update, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Writes a newly mapped field into the documents that predate it, when the model says what they hold.
    ///     <para>
    ///         A collection needs no declaration to accept a new field — documents gain one on write. What it does
    ///         need is the documents already there: absent the field, deserialization hands the application
    ///         <c>default(T)</c>, and a zero or an <c>Unspecified</c> date is indistinguishable from a value
    ///         somebody meant. Declaring <c>[DefaultValue]</c> on the member is what turns that silence into a
    ///         value; without it this stays the no-op it has to be, because guessing would be worse.
    ///     </para>
    /// </summary>
    private async Task AddFieldAsync(AddFieldOperation operation, CancellationToken cancellationToken)
    {
        var member = MemberVocabulary.Find(operation.EntityType, operation.Field.GetMemberName());
        if (!MemberVocabulary.TryDefaultValue(member, out var value) || member is null)
        {
            return;
        }

        var field = MongoFieldNames.Resolve(operation.EntityType, member);
        await Collection(operation.EntityType).UpdateManyAsync(
            Builders<BsonDocument>.Filter.Exists(field, false),
            Builders<BsonDocument>.Update.Set(field,
                MongoFieldNames.Serialize(operation.EntityType, member, value)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task RenameFieldAsync(RenameFieldOperation operation, CancellationToken cancellationToken)
    {
        var collection = Collection(operation.EntityType);
        var field = operation.CurrentName ?? MongoFieldNames.Resolve(operation.EntityType, operation.Field!);
        var update = Builders<BsonDocument>.Update.Rename(field, operation.NewName);
        await collection.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, update, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Renames a collection. The server refuses a rename that is already made, for want of the old name: one an earlier
    ///     run made and did not record, or one the database was created after. So a refusal is held to the collections there
    ///     are: with the old name gone and the new one there the step is done, and otherwise (both, or neither) the refusal
    ///     stands. They are read after the refusal, not before the rename, so one that lands in between is seen too. Only that
    ///     refusal is held to them: a rename that was made and got no majority fails with the same names there.
    /// </summary>
    private async Task RenameCollectionAsync(RenameCollectionOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            await _database.RenameCollectionAsync(operation.CurrentName, operation.NewName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MongoCommandException refusal) when (refusal.Code == NamespaceNotFound)
        {
            // A view is listed as a collection is. One under the old name is still there, and no rename leaves one under the new.
            var filter = Builders<BsonDocument>.Filter;
            var options = new ListCollectionNamesOptions
            {
                Filter = filter.Eq("name", operation.CurrentName) | (filter.Eq("name", operation.NewName) & filter.Ne("type", "view")),
            };
            using var cursor = await _database.ListCollectionNamesAsync(options, cancellationToken).ConfigureAwait(false);
            var names = await cursor.ToListAsync(cancellationToken).ConfigureAwait(false);
            if (names.Contains(operation.CurrentName) || !names.Contains(operation.NewName))
            {
                throw;
            }
        }
    }

    private async Task ApplyUpdateAsync<TEntity>(UpdateOperation operation, CancellationToken cancellationToken)
    {
        var collection = _database.GetCollection<TEntity>(_collectionName(typeof(TEntity)));
        var filter = (Expression<Func<TEntity, bool>>)operation.Predicate;

        var set = new BsonDocument();
        foreach (var assignment in operation.Sets)
        {
            set.Add(
                MongoFieldNames.Resolve(typeof(TEntity), assignment.Field),
                MongoFieldNames.Serialize(typeof(TEntity), assignment.Field.GetMember(), assignment.Value));
        }

        var update = new BsonDocumentUpdateDefinition<TEntity>(new BsonDocument("$set", set));
        await collection.UpdateManyAsync(filter, update, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // -------------------------------------------------------------- helpers

    private IMongoCollection<BsonDocument> Collection(Type entityType) =>
        _database.GetCollection<BsonDocument>(_collectionName(entityType));

    private static string ToConvertTypeName(MigrationFieldType type) => type switch
    {
        MigrationFieldType.String => "string",
        MigrationFieldType.Boolean => "bool",
        MigrationFieldType.Int32 => "int",
        MigrationFieldType.Int64 => "long",
        MigrationFieldType.Double => "double",
        MigrationFieldType.Decimal => "decimal",
        MigrationFieldType.DateTime => "date",
        MigrationFieldType.ObjectId => "objectId",
        _ => throw new NotSupportedException(
            $"Converting a field to '{type}' is not supported by the MongoDB $convert operator."),
    };
}
