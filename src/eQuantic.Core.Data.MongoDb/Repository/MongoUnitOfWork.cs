using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Diagnostics;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;

namespace eQuantic.Core.Data.MongoDb.Repository;

/// <summary>
///     The native MongoDB unit of work. Entity writes (<c>Add</c>/<c>Modify</c>/<c>Remove</c>) are staged as
///     <c>WriteModel</c>s and flushed on <see cref="CommitAsync(System.Threading.CancellationToken)" /> as a
///     single ordered bulk write per collection — no change tracking, snapshotting or change detection.
///     Explicit multi-document transactions are a separate concern: open one with
///     <see cref="BeginTransactionAsync" /> and the commit flushes inside it.
/// </summary>
public abstract partial class MongoUnitOfWork : IQueryableUnitOfWork, IUnionQueryRunner
{
    protected readonly IServiceProvider ServiceProvider;
    protected readonly IMongoClient Client;
    protected readonly IMongoDatabase Database;

    private readonly Dictionary<Type, IPendingCollectionWrites> _pending = new();
    private readonly List<(object Entity, Type EntityType)> _generatedInserts = [];
    private IClientSessionHandle? _session;
    private bool _disposed;

    protected MongoUnitOfWork(IServiceProvider serviceProvider, IMongoClient client, IMongoDatabase database)
    {
        ServiceProvider = serviceProvider;
        Client = client;
        Database = database;
    }

    /// <summary>Gets the collection name for <typeparamref name="TEntity" /> (<c>[Entity("...")]</c>, or the type name).</summary>
    protected virtual string CollectionName<TEntity>() => MongoModeling.CollectionName(typeof(TEntity));

    internal IMongoCollection<TEntity> GetCollection<TEntity>() =>
        Database.GetCollection<TEntity>(CollectionName<TEntity>());

    private static readonly MethodInfo CollectionNameMethod = typeof(MongoUnitOfWork)
        .GetMethod(nameof(CollectionName), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    ///     The collection this unit of work keeps <paramref name="entityType" /> in — its <see cref="CollectionName{TEntity}" />,
    ///     overridden or not — for the stages that name a collection by type (a <c>$lookup</c>'s <c>from</c>).
    /// </summary>
    internal string CollectionNameOf(Type entityType) =>
        (string)CollectionNameMethod.MakeGenericMethod(entityType).Invoke(this, null)!;

    private QueryFilters? _queryFilters;
    private bool _queryFiltersResolved;
    private DataConventions? _conventions;

    /// <summary>The active write conventions — the registered <see cref="DataConventions" />, or the defaults.</summary>
    internal DataConventions Conventions =>
        _conventions ??= ServiceProvider.GetService(typeof(DataConventions)) as DataConventions ?? new DataConventions();

    /// <summary>The scope's service provider (handed to per-request convention accessors).</summary>
    internal IServiceProvider Services => ServiceProvider;

    /// <summary>The global filter registered for <typeparamref name="TEntity" /> in this scope, or <c>null</c>.</summary>
    /// <remarks>A soft-delete entity's live-rows filter is ANDed in by convention.</remarks>
    internal Expression<Func<TEntity, bool>>? GlobalFilter<TEntity>() where TEntity : class
    {
        if (!_queryFiltersResolved)
        {
            _queryFilters = ServiceProvider.GetService(typeof(QueryFilters)) as QueryFilters;
            _queryFiltersResolved = true;
        }

        return EntityLifecycle.And(
            _queryFilters?.FilterFor<TEntity>(ServiceProvider),
            EntityLifecycle.SoftDeleteFilter<TEntity>(Conventions));
    }

    // -------------------------------------------------------------- union reads

    private static readonly MethodInfo ShapedBranchMethod = typeof(MongoUnitOfWork)
        .GetMethod(nameof(ShapedBranch), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <inheritdoc />
    /// <remarks>
    ///     Runs on the server as one aggregation: the first branch's pipeline plus a <c>$unionWith</c> per
    ///     additional branch — each branch's filters (the entity's global filter included unless the branch opted
    ///     out) apply inside its own pipeline. <see cref="UnionQuery.Distinct{TResult}" /> deduplicates with a
    ///     <c>$group</c> over the combined shape; ordering and paging apply to the combined rows.
    /// </remarks>
    public async Task<IReadOnlyList<TResult>> UnionAsync<TResult>(UnionQuery<TResult> query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The same contract as everywhere else: members-or-constants projections, one shape across branches. The driver runs
        // the projections as they are written, so a cast in one is the server's.
        var targets = UnionInterpreter.InterpretAll(query.Branches, castsRun: true)[0].Bindings.Select(binding => binding.Target).ToList();

        using var activity = DataActivitySource.Instance.StartActivity("mongodb.union", ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag("db.system", "mongodb");
            activity.SetTag("equantic.union_branches", query.Branches.Count);
            activity.SetTag("equantic.union_all", query.All);
        }

        IQueryable<TResult>? combined = null;
        foreach (var branch in query.Branches)
        {
            var shaped = (IQueryable<TResult>)ShapedBranchMethod
                .MakeGenericMethod(branch.EntityType, typeof(TResult))
                .Invoke(this, [branch])!;
            combined = combined is null ? shaped : combined.Concat(shaped);
        }

        if (!query.All)
        {
            combined = combined!.Distinct();
        }

        combined = OrderCombined(combined!, query.Order, targets);

        if (query.Offset is not null && query.Limit is null)
        {
            throw new NotSupportedException("Skip without Take is not supported on a union; add Take(...).");
        }

        if (query.Offset is { } offset)
        {
            combined = combined.Skip(offset);
        }

        if (query.Limit is { } limit)
        {
            combined = combined.Take(limit);
        }

        return await combined.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One branch's pipeline: the session-bound collection, its filters, projected into the common shape.</summary>
    private IQueryable<TResult> ShapedBranch<TDocument, TResult>(UnionBranch branch)
        where TDocument : class
    {
        var collection = GetCollection<TDocument>();
        var query = _session is null ? collection.AsQueryable() : collection.AsQueryable(_session);

        // The branch's filters read as every filter does: an ordered comparison of an enum stored as its labels by the
        // members' values, text without regard to case as a regular expression.
        if (!branch.IgnoreQueryFilters && GlobalFilter<TDocument>() is { } global)
        {
            query = query.Where((Expression<Func<TDocument, bool>>)MongoPredicates.Rendered(global));
        }

        foreach (var filter in branch.Filters)
        {
            query = query.Where((Expression<Func<TDocument, bool>>)MongoPredicates.Rendered(filter));
        }

        return query.Select((Expression<Func<TDocument, TResult>>)branch.Projection);
    }

    private static IQueryable<TResult> OrderCombined<TResult>(IQueryable<TResult> combined,
        IReadOnlyList<UnionOrder> order, IReadOnlyList<string> targets)
    {
        var missing = order.FirstOrDefault(key => !targets.Contains(key.Member, StringComparer.OrdinalIgnoreCase));
        if (missing is not null)
        {
            throw new NotSupportedException($"The union projects no member '{missing.Member}' to order by.");
        }

        // A projected member holding an enum's labels orders by the value each label stands for, as C# orders the enum:
        // the order runs as stages ranking each label ($addFields of a $switch, then $sort), which LINQ has no word for.
        var sorts = order.Select(key =>
        {
            var row = Expression.Parameter(typeof(TResult), "row");
            return new MemorySort(Expression.Lambda(Expression.PropertyOrField(row, key.Member), row), key.Descending, NullsOrder.Default);
        }).ToList();
        if (sorts.Any(sort => MongoStages.SortsByLabels(sort.Key)))
        {
            return MongoStages.Append(combined, MongoStages.Sort<TResult>(sorts));
        }

        for (var index = 0; index < order.Count; index++)
        {
            var row = Expression.Parameter(typeof(TResult), "row");
            var member = Expression.PropertyOrField(row, order[index].Member);
            var selector = Expression.Lambda(member, row);
            var method = (index == 0, order[index].Descending) switch
            {
                (true, false) => nameof(Queryable.OrderBy),
                (true, true) => nameof(Queryable.OrderByDescending),
                (false, false) => nameof(Queryable.ThenBy),
                (false, true) => nameof(Queryable.ThenByDescending),
            };
            combined = combined.Provider.CreateQuery<TResult>(Expression.Call(
                typeof(Queryable), method, [typeof(TResult), member.Type],
                combined.Expression, Expression.Quote(selector)));
        }

        return combined;
    }

    // -------------------------------------------------------------- write staging (called by MongoSet)

    internal void StageInsert<TEntity>(TEntity item) where TEntity : class
    {
        EntityLifecycle.StampForInsert(item, Conventions, ServiceProvider);
        StampInitialVersion(item);
        if (MongoModeling.StoreGenerated(typeof(TEntity)).Count > 0)
        {
            _generatedInserts.Add((item, typeof(TEntity)));
        }

        Buffer<TEntity>().Add(new InsertOneModel<TEntity>(item));
    }

    internal void StageReplace<TEntity>(TEntity item) where TEntity : class
    {
        EntityLifecycle.StampForUpdate(item, Conventions, ServiceProvider);
        Buffer<TEntity>().Add(VersionedReplace(item, upsert: false), conditional: HasToken<TEntity>());
    }

    internal void StageDelete<TEntity>(TEntity item) where TEntity : class
    {
        // A soft-delete entity's Remove stamps DeletedAt and stages a replace — the document survives.
        if (EntityLifecycle.TrySoftDelete(item, Conventions, ServiceProvider))
        {
            Buffer<TEntity>().Add(VersionedReplace(item, upsert: false), conditional: HasToken<TEntity>());
            return;
        }

        if (MongoModeling.ConcurrencyMember(typeof(TEntity)) is { } token
            && Convert.ToInt64(token.GetValue(item) ?? 0L) is var version && version > 0)
        {
            var filter = Builders<TEntity>.Filter.And(IdFilter(item),
                Builders<TEntity>.Filter.Eq(new StringFieldDefinition<TEntity, long>(token.Name), version));
            Buffer<TEntity>().Add(new DeleteOneModel<TEntity>(filter), conditional: true);
            return;
        }

        Buffer<TEntity>().Add(new DeleteOneModel<TEntity>(IdFilter(item)));
    }

    /// <summary>
    ///     Stages an update of the named members only (and of the concurrency token and the update's lifecycle stamps the
    ///     model declares): one <c>$set</c> of those elements, filtered on the version read when the entity carries a
    ///     token. Every other element keeps what the document holds.
    /// </summary>
    internal void StagePartialUpdate<TEntity>(TEntity item, IReadOnlyList<string> members) where TEntity : class
    {
        var classMap = BsonClassMap.LookupClassMap(typeof(TEntity));
        var token = MongoModeling.ConcurrencyMember(typeof(TEntity));
        var generated = MongoModeling.StoreGenerated(typeof(TEntity));
        foreach (var member in members)
        {
            if (classMap.AllMemberMaps.FirstOrDefault(map => map.MemberName == member) is null)
            {
                throw new NotSupportedException($"'{typeof(TEntity).Name}' has no stored member '{member}' to modify.");
            }

            if (classMap.IdMemberMap?.MemberName == member)
            {
                throw new NotSupportedException($"'{member}' is '{typeof(TEntity).Name}''s _id, which identifies the document and is never modified.");
            }

            if (generated.Any(generatedMember => generatedMember.Property.Name == member))
            {
                throw new NotSupportedException($"'{member}' is store-generated: the store assigns it, and an update never writes it.");
            }

            if (token?.Name == member)
            {
                throw new NotSupportedException(
                    $"'{member}' is the concurrency token, which the engine bumps on every update; name the members you changed.");
            }
        }

        EntityLifecycle.StampForUpdate(item, Conventions, ServiceProvider);
        var set = new BsonDocument();
        foreach (var member in members.Concat(EntityLifecycle.UpdateStamps(typeof(TEntity), Conventions, ServiceProvider)
                     .Select(stamp => stamp.Name)
                     .Where(name => classMap.AllMemberMaps.Any(map => map.MemberName == name))).Distinct())
        {
            var property = typeof(TEntity).GetProperty(member)!;
            set[MongoFieldNames.Resolve(typeof(TEntity), property)] = MongoFieldNames.Serialize(typeof(TEntity), property, property.GetValue(item));
        }

        var filter = IdFilter(item);
        if (token is not null)
        {
            var current = Convert.ToInt64(token.GetValue(item) ?? 0L);
            token.SetValue(item, Convert.ChangeType(current + 1, Nullable.GetUnderlyingType(token.PropertyType) ?? token.PropertyType));
            // Through the member's serializer like every other element of the $set: an int token stays an int, and a
            // representation the member declares holds, so the document reads the same as a replace would leave it.
            set[MongoFieldNames.Resolve(typeof(TEntity), token)] = MongoFieldNames.Serialize(typeof(TEntity), token, token.GetValue(item));
            filter = Builders<TEntity>.Filter.And(filter,
                Builders<TEntity>.Filter.Eq(new StringFieldDefinition<TEntity, long>(MongoFieldNames.Resolve(typeof(TEntity), token)), current));
        }

        Buffer<TEntity>().Add(new UpdateOneModel<TEntity>(filter, new BsonDocument("$set", set)), conditional: token is not null);
    }

    private static bool HasToken<TEntity>() where TEntity : class =>
        MongoModeling.ConcurrencyMember(typeof(TEntity)) is not null;

    /// <summary>Sets a token entity's version to 1 when unset — the first persisted version.</summary>
    internal static void StampInitialVersion<TEntity>(TEntity item) where TEntity : class
    {
        if (MongoModeling.ConcurrencyMember(typeof(TEntity)) is { } token
            && Convert.ToInt64(token.GetValue(item) ?? 0L) == 0)
        {
            token.SetValue(item, Convert.ChangeType(1L,
                Nullable.GetUnderlyingType(token.PropertyType) ?? token.PropertyType));
        }
    }

    /// <summary>
    ///     The replace model for an entity: a token entity filters on the version it was read at and carries the
    ///     bump, so a concurrent writer's document never gets silently overwritten.
    /// </summary>
    private WriteModel<TEntity> VersionedReplace<TEntity>(TEntity item, bool upsert) where TEntity : class
    {
        if (MongoModeling.ConcurrencyMember(typeof(TEntity)) is not { } token)
        {
            return Replace(IdFilter(item), item, upsert);
        }

        var current = Convert.ToInt64(token.GetValue(item) ?? 0L);
        token.SetValue(item, Convert.ChangeType(current + 1,
            Nullable.GetUnderlyingType(token.PropertyType) ?? token.PropertyType));

        var filter = Builders<TEntity>.Filter.And(IdFilter(item),
            Builders<TEntity>.Filter.Eq(new StringFieldDefinition<TEntity, long>(token.Name), current));
        return Replace(filter, item, upsert: false);
    }

    /// <summary>
    ///     A replace of the document, which keeps the stored value of every store-generated member: an update never
    ///     writes what the store assigned (a pipeline update that takes those elements from the stored document).
    /// </summary>
    private static WriteModel<TEntity> Replace<TEntity>(FilterDefinition<TEntity> filter, TEntity item, bool upsert)
        where TEntity : class
    {
        var generated = MongoModeling.StoreGenerated(typeof(TEntity));
        return generated.Count == 0
            ? new ReplaceOneModel<TEntity>(filter, item) { IsUpsert = upsert }
            : new UpdateOneModel<TEntity>(filter,
                new KeepStoreGeneratedReplace<TEntity>(item, generated.Select(member => member.ElementName).ToList())) { IsUpsert = upsert };
    }

    private PendingCollectionWrites<TEntity> Buffer<TEntity>() where TEntity : class
    {
        if (!_pending.TryGetValue(typeof(TEntity), out var pending))
        {
            pending = new PendingCollectionWrites<TEntity>(GetCollection<TEntity>());
            _pending[typeof(TEntity)] = pending;
        }

        return (PendingCollectionWrites<TEntity>)pending;
    }

    private static FilterDefinition<TEntity> IdFilter<TEntity>(TEntity item)
    {
        var idMember = BsonClassMap.LookupClassMap(typeof(TEntity)).IdMemberMap
                       ?? throw new InvalidOperationException(
                           $"'{typeof(TEntity).Name}' has no mapped id member; a document entity must expose one (e.g. an Id property).");
        return Builders<TEntity>.Filter.Eq("_id", idMember.Getter(item!));
    }

    // -------------------------------------------------------------- commit (the single execution point)

    public int Commit() => CommitAsync().GetAwaiter().GetResult();

    public async Task<int> CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_pending.Count == 0)
        {
            return 0;
        }

        using var activity = DataActivitySource.Instance.StartActivity("mongodb.commit", ActivityKind.Client);
        activity?.SetTag("db.system", "mongodb");
        activity?.SetTag("equantic.writes", _pending.Values.Sum(pending => pending.Count));

        // The store's values go onto the entities before the writes serialize them: the inserts carry them, and
        // the commit hands them back on the entities.
        await AssignStoreGeneratedAsync(cancellationToken).ConfigureAwait(false);

        long affected = 0;
        foreach (var pending in _pending.Values)
        {
            // A taken key fails the commit as a DuplicateKeyException; the collections flushed before it stay written
            // (a MongoDB commit is one ordered bulk write per collection, atomic only inside an explicit transaction).
            affected += await MongoDuplicateKeys.TranslatingAsync(() => pending.FlushAsync(_session, cancellationToken))
                .ConfigureAwait(false);
        }

        _pending.Clear();
        return (int)affected;
    }

    public int Commit(Action<SaveOptions> options) => Commit();
    public Task<int> CommitAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);
    public int CommitAndRefreshChanges() => Commit();
    public int CommitAndRefreshChanges(Action<SaveOptions> options) => Commit();
    public Task<int> CommitAndRefreshChangesAsync(CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);
    public Task<int> CommitAndRefreshChangesAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);

    /// <summary>
    ///     Gives every staged insert the values the store assigns its store-generated members: the next numbers of
    ///     each counter (one atomic <c>$inc</c> per counter for the whole commit, outside any open transaction) and the
    ///     server's clock (read once, the same instant for every insert of the commit). The inserts stay listed until
    ///     every value is on its entity: a commit that fails reading the clock or a counter keeps them staged, and the
    ///     retried commit assigns them again (a counter advanced before the failure leaves a gap, never a repeat).
    /// </summary>
    private async Task AssignStoreGeneratedAsync(CancellationToken cancellationToken)
    {
        if (_generatedInserts.Count == 0)
        {
            return;
        }

        await AssignStoreGeneratedAsync(_generatedInserts.ToList(), cancellationToken).ConfigureAwait(false);
        _generatedInserts.Clear();
    }

    /// <summary>
    ///     Gives these inserts the values the store assigns their store-generated members. A counter advances outside the
    ///     open transaction, as a PostgreSQL sequence does: concurrent transactions inserting into one collection never
    ///     write-lock its counter until they end (which MongoDB answers with a write conflict), and a transaction that
    ///     rolls back leaves the numbers it took unused, a gap.
    /// </summary>
    internal async Task AssignStoreGeneratedAsync(IReadOnlyList<(object Entity, Type EntityType)> generatedInserts,
        CancellationToken cancellationToken)
    {
        var inserts = generatedInserts
            .SelectMany(insert => MongoModeling.StoreGenerated(insert.EntityType)
                .Select(member => (insert.Entity, insert.EntityType, Member: member)))
            .ToList();
        if (inserts.Count == 0)
        {
            return;
        }

        if (inserts.Any(insert => insert.Member.Value == Modeling.StoreValue.Clock))
        {
            var now = await MongoSequences.ServerClockAsync(Database, cancellationToken).ConfigureAwait(false);
            foreach (var insert in inserts.Where(insert => insert.Member.Value == Modeling.StoreValue.Clock))
            {
                insert.Member.Assign(insert.Entity, now);
            }
        }

        // One counter per collection this unit of work writes (its CollectionName<TEntity>(), overridden or not) and element:
        // two units that keep an entity in two collections number each one on its own.
        foreach (var counter in inserts
                     .Where(insert => insert.Member.Value == Modeling.StoreValue.Sequence)
                     .GroupBy(insert => (Collection: CollectionNameOf(insert.EntityType), insert.Member.ElementName)))
        {
            var count = counter.Count();
            var last = await MongoSequences.AdvanceAsync(Database, counter.Key.Collection, counter.Key.ElementName, count, cancellationToken)
                .ConfigureAwait(false);
            var next = last - count + 1;
            foreach (var insert in counter)
            {
                insert.Member.Assign(insert.Entity, next++);
            }
        }
    }

    /// <summary>Discards every staged (uncommitted) write.</summary>
    public void RollbackChanges()
    {
        _pending.Clear();
        _generatedInserts.Clear();
    }

    public virtual SaveOptions GetSaveOptions() => new();

    // -------------------------------------------------------------- explicit transactions (sessions)

    /// <summary>Opens a multi-document transaction; subsequent commits flush inside it. Requires a replica set.</summary>
    /// <remarks>
    ///     It reads from the primary, whatever the client's read preference: MongoDB takes a transaction's reads nowhere
    ///     else. It begins at the client's read concern and commits at the client's write concern. The exception is a client
    ///     at <c>available</c>, which MongoDB refuses in a transaction: it gets <c>local</c>, which promises more. One at
    ///     <c>linearizable</c> is left to that refusal, since every level MongoDB takes there promises less. After the
    ///     transaction, this unit of work's reads follow the client again; except at <c>available</c>, one a secondary
    ///     answers waits for it to have what the transaction wrote.
    /// </remarks>
    public async Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        // The session outlives the transaction, and its later reads ask for the writes they follow (causal consistency).
        // MongoDB refuses to be asked that at 'available', which takes what the node has.
        _session ??= await Client.StartSessionAsync(
            new ClientSessionOptions { CausalConsistency = ReadsAvailable(Database.Settings?.ReadConcern) ? false : null },
            cancellationToken).ConfigureAwait(false);
        _session.StartTransaction(new TransactionOptions(
            readConcern: ReadsAvailable(Client.Settings?.ReadConcern) ? ReadConcern.Local : null,
            readPreference: ReadPreference.Primary));
    }

    private static bool ReadsAvailable(ReadConcern? readConcern) => readConcern?.Level == ReadConcernLevel.Available;

    /// <summary>Commits the active transaction.</summary>
    public async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_session is { IsInTransaction: true })
        {
            await _session.CommitTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        await EndTransactionLocksAsync().ConfigureAwait(false);
    }

    /// <summary>Aborts the active transaction and discards staged writes.</summary>
    public async Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_session is { IsInTransaction: true })
        {
            await _session.AbortTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        RollbackChanges();
        await EndTransactionLocksAsync().ConfigureAwait(false);
    }

    // -------------------------------------------------------------- repositories / sets

    public virtual IRepository<TEntity, TKey> GetRepository<TEntity, TKey>() where TEntity : class, IEntity<TKey> =>
        (IRepository<TEntity, TKey>)ServiceProvider.GetService(typeof(IRepository<TEntity, TKey>))!;

    public IAsyncRepository<TEntity, TKey> GetAsyncRepository<TEntity, TKey>() where TEntity : class, IEntity<TKey> =>
        (IAsyncRepository<TEntity, TKey>)ServiceProvider.GetService(typeof(IAsyncRepository<TEntity, TKey>))!;

    public IQueryableRepository<TEntity, TKey> GetQueryableRepository<TEntity, TKey>() where TEntity : class, IEntity<TKey> =>
        (IQueryableRepository<TEntity, TKey>)ServiceProvider.GetService(typeof(IQueryableRepository<TEntity, TKey>))!;

    public IAsyncQueryableRepository<TEntity, TKey> GetAsyncQueryableRepository<TEntity, TKey>() where TEntity : class, IEntity<TKey> =>
        (IAsyncQueryableRepository<TEntity, TKey>)ServiceProvider.GetService(typeof(IAsyncQueryableRepository<TEntity, TKey>))!;

    public Data.Repository.ISet<TEntity> CreateSet<TEntity>() where TEntity : class, IEntity =>
        new MongoSet<TEntity>(this, GetCollection<TEntity>());

    internal IClientSessionHandle? Session => _session;

    // -------------------------------------------------------------- change-tracking hooks (mapped to the lean model)

    /// <summary>Stages the current entity as a replace (the document store has no separate "apply values" step).</summary>
    public void ApplyCurrentValues<TEntity>(TEntity original, TEntity current) where TEntity : class, IEntity =>
        StageReplace(current);

    /// <summary>No-op: the lean model does not track read entities, so there is nothing to attach.</summary>
    public void Attach<TEntity>(TEntity item) where TEntity : class, IEntity { }

    /// <summary>Stages the entity as a replace.</summary>
    public void SetModified<TEntity>(TEntity item) where TEntity : class => StageReplace(item);

    public void LoadCollection<TEntity, TElement>(TEntity item,
        System.Linq.Expressions.Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        System.Linq.Expressions.Expression<Func<TElement, bool>>? filter = null)
        where TEntity : class where TElement : class =>
        throw new NotSupportedException("MongoDB documents are self-contained; load related data via embedded documents or an explicit query.");

    public Task LoadCollectionAsync<TEntity, TElement>(TEntity item,
        System.Linq.Expressions.Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        System.Linq.Expressions.Expression<Func<TElement, bool>>? filter = null)
        where TEntity : class where TElement : class =>
        throw new NotSupportedException("MongoDB documents are self-contained; load related data via embedded documents or an explicit query.");

    public void Reload<TEntity>(TEntity item) where TEntity : class =>
        throw new NotSupportedException("The lean unit of work does not track read entities; re-query the document instead.");

    // -------------------------------------------------------------- dispose

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            ReleaseNamedLocks();
            _session?.Dispose();
        }

        _disposed = true;
    }
}

/// <summary>The strongly-typed unit of work a consumer derives for its database.</summary>
public abstract class MongoUnitOfWork<TDatabase>(IServiceProvider serviceProvider, IMongoClient client, IMongoDatabase database)
    : MongoUnitOfWork(serviceProvider, client, database)
    where TDatabase : class;
