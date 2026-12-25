using System.Data.Common;
using System.Diagnostics;
using System.Linq.Expressions;
using eQuantic.Core.Data.Diagnostics;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace eQuantic.Core.Data.Relational.Repository;

/// <summary>
///     The native relational unit of work over a <see cref="DbDataSource" />. Entity writes are staged and
///     flushed on <see cref="CommitAsync(System.Threading.CancellationToken)" /> as one <see cref="DbBatch" />
///     wrapped in a transaction — the commit is <b>atomic</b> (this is a relational store: a failed write rolls
///     the flush back). Database-generated keys are read back into the entities on insert. An explicit
///     transaction (<see cref="BeginTransactionAsync" />) spans multiple commits: each commit flushes into it —
///     visible to this unit of work's own reads — and <see cref="CommitTransactionAsync" /> makes it durable.
/// </summary>
public abstract partial class RelationalUnitOfWork : IQueryableUnitOfWork, IUnionQueryRunner
{
    protected readonly IServiceProvider ServiceProvider;
    protected readonly DbDataSource DataSource;

    internal SqlDialect Dialect { get; }
    internal RelationalModel Model { get; }

    private readonly List<PendingWrite> _pending = [];
    private readonly RelationalResilienceOptions? _resilience;
    private DbConnection? _connection;
    private DbTransaction? _transaction;
    private DbTransaction? _localTransaction;
    private QueryFilters? _queryFilters;
    private bool _queryFiltersResolved;
    private DataConventions? _conventions;

    /// <summary>The active write conventions — the registered <see cref="DataConventions" />, or the defaults.</summary>
    internal DataConventions Conventions =>
        _conventions ??= ServiceProvider.GetService(typeof(DataConventions)) as DataConventions ?? new DataConventions();

    /// <summary>The scope's service provider (handed to per-request convention accessors).</summary>
    internal IServiceProvider Services => ServiceProvider;
    private bool _disposed;

    protected RelationalUnitOfWork(IServiceProvider serviceProvider, DbDataSource dataSource, SqlDialect dialect, RelationalModel model)
    {
        ServiceProvider = serviceProvider;
        DataSource = dataSource;
        Dialect = dialect;
        Model = model;
        _resilience = serviceProvider.GetService(typeof(RelationalResilienceOptions)) as RelationalResilienceOptions;
    }

    /// <summary>
    ///     Runs an operation under the transient-retry policy — a no-op without one, for a commit without the
    ///     commit opt-in, and inside an explicit transaction (a broken transaction cannot be resumed).
    /// </summary>
    internal async Task<T> RetryAsync<T>(bool write, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        var enabled = _resilience is { MaxRetries: > 0 } policy
                      && (!write || policy.RetryCommits)
                      && _transaction is null;
        return enabled
            ? await RelationalResilience.ExecuteAsync(_resilience!, operation, ResetConnectionAsync, cancellationToken).ConfigureAwait(false)
            : await operation(cancellationToken).ConfigureAwait(false);
    }

    private async Task ResetConnectionAsync()
    {
        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // The connection is already broken; disposal noise carries no information.
            }

            _connection = null;
        }
    }

    internal RelationalEntityConfiguration Configuration<TEntity>() => Model.For(typeof(TEntity));

    /// <summary>The model's relations for one statement: a filter across them renders as a correlated <c>EXISTS</c>.</summary>
    internal RelationalRelations Relations => new(Model, GlobalFilter);

    /// <summary>
    ///     The relations a read projects and sorts across: a read that ignores the global filters sees the related rows they
    ///     hide too.
    /// </summary>
    internal RelationalRelations RelationsRead(bool ignoreQueryFilters) => new(Model, GlobalFilter, readsHidden: ignoreQueryFilters);

    /// <summary>The global filter registered for <typeparamref name="TEntity" /> in this scope, or <c>null</c>.</summary>
    internal Expression<Func<TEntity, bool>>? GlobalFilter<TEntity>() where TEntity : class =>
        (Expression<Func<TEntity, bool>>?)GlobalFilter(typeof(TEntity));

    /// <summary>The global filter registered for <paramref name="entityType" /> in this scope, or <c>null</c> — union branches resolve per branch.</summary>
    /// <remarks>A soft-delete entity's live-rows filter is ANDed in by convention.</remarks>
    internal LambdaExpression? GlobalFilter(Type entityType)
    {
        if (!_queryFiltersResolved)
        {
            _queryFilters = ServiceProvider.GetService(typeof(QueryFilters)) as QueryFilters;
            _queryFiltersResolved = true;
        }

        return EntityLifecycle.And(
            _queryFilters?.FilterFor(entityType, ServiceProvider),
            EntityLifecycle.SoftDeleteFilter(entityType, Conventions));
    }

    // -------------------------------------------------------------- union reads

    /// <inheritdoc />
    /// <remarks>
    ///     Renders one <c>SELECT</c> per branch — each branch's filters (the entity's global filter included
    ///     unless the branch opted out) push into its <c>WHERE</c> — combined with <c>UNION</c>/<c>UNION ALL</c>
    ///     on the store; ordering and paging apply to the combined rows. A branch filter SQL cannot express is
    ///     rejected with guidance: a union cannot run part of a branch client-side.
    /// </remarks>
    public async Task<IReadOnlyList<TResult>> UnionAsync<TResult>(UnionQuery<TResult> query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (sql, parameters, shape) = RelationalUnion.Build(Dialect, Model, query, GlobalFilter);

        using var activity = DataActivitySource.Instance.StartActivity($"{Dialect.System}.union", ActivityKind.Client);
        if (activity is not null)
        {
            activity.SetTag("db.system", Dialect.System);
            activity.SetTag("equantic.union_branches", query.Branches.Count);
            activity.SetTag("equantic.union_all", query.All);
        }

        var projector = new RelationalProjector<TResult>(
            shape.Bindings.Select(binding => binding.Target).ToList(), shape.ConstructorProjection);
        return await RetryAsync<IReadOnlyList<TResult>>(write: false, async _ =>
        {
            var results = new List<TResult>();
            await using var command = await CommandAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var values = new object?[shape.Bindings.Count];
                for (var index = 0; index < values.Length; index++)
                {
                    values[index] = RelationalMaterializer.ChangeValue(
                        reader.IsDBNull(index) ? null : RelationalMaterializer.Read(reader, index), projector.TargetType(index));
                }

                results.Add(projector.Create(values));
            }

            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    // -------------------------------------------------------------- connection / command plumbing

    internal async ValueTask<DbConnection> ConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
        {
            _connection = DataSource.CreateConnection();
            await _connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return _connection;
    }

    /// <summary>Creates a command bound to this unit of work's connection and (when open) its transaction.</summary>
    internal async ValueTask<DbCommand> CommandAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction ?? _localTransaction;
        for (var index = 0; index < parameters.Count; index++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index;
            parameter.Value = parameters[index] ?? DBNull.Value;
            Dialect.ConfigureParameter(parameter, parameters[index]);
            command.Parameters.Add(parameter);
        }

        // Every command the engine creates funnels through here, so the logging/metrics seam wraps once and
        // catches everything — reads, aggregates, set-based writes, includes.
        return new Diagnostics.LoggingDbCommand(command, CommandLogger, Dialect.System,
            Conventions.EnableSensitiveDataLogging);
    }

    private ILogger? _commandLogger;

    /// <summary>The command-log category: <c>eQuantic.Core.Data.{provider}.Command</c> (a null logger without DI logging).</summary>
    internal ILogger CommandLogger =>
        _commandLogger ??= (ServiceProvider.GetService(typeof(ILoggerFactory)) as ILoggerFactory)
            ?.CreateLogger($"eQuantic.Core.Data.{Dialect.System}.Command")
            ?? NullLogger.Instance;

    // -------------------------------------------------------------- immediate writes: atomicity and outcomes

    /// <summary>Whether an explicit transaction is open: an immediate write joins it.</summary>
    internal bool InExplicitTransaction => _transaction is not null;

    /// <summary>
    ///     Runs an immediate write that takes several statements as one atomic unit: inside the open explicit
    ///     transaction when there is one, in a transaction of its own otherwise (committed when the work returns,
    ///     rolled back when it throws). Commands created meanwhile join it, and the named locks taken for it
    ///     (<see cref="LockForTransactionAsync" />) end with it.
    /// </summary>
    internal async Task<T> AtomicallyAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        if (_transaction is not null || _localTransaction is not null)
        {
            return await work().ConfigureAwait(false);
        }

        var connection = await ConnectionAsync(cancellationToken).ConfigureAwait(false);
        _localTransaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await work().ConfigureAwait(false);
            await _localTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            try
            {
                await _localTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The store already rolled it back (a deadlock victim's transaction is gone); the original
                // failure is the one worth reporting.
            }

            throw;
        }
        finally
        {
            try
            {
                await _localTransaction.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _localTransaction = null;

                // The locks taken for this transaction (an upsert's on its target) end with it, as an explicit
                // transaction's do.
                await EndLocalTransactionLocksAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Runs a write and turns the store's "key taken" refusal into <see cref="DuplicateKeyException" /> (the
    ///     driver's exception inside); any other failure passes through untouched.
    /// </summary>
    internal async Task<T> TranslatingAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not DuplicateKeyException && Dialect.DuplicateKey(exception) is { } duplicate)
        {
            throw duplicate;
        }
    }

    // -------------------------------------------------------------- write staging

    internal void StageInsert<TEntity>(TEntity item) where TEntity : class
    {
        EntityLifecycle.StampForInsert(item, Conventions, ServiceProvider);
        _pending.Add(new PendingWrite(Configuration<TEntity>(), PendingWriteKind.Insert, item));
    }

    internal void StageUpdate<TEntity>(TEntity item) where TEntity : class
    {
        EntityLifecycle.StampForUpdate(item, Conventions, ServiceProvider);
        _pending.Add(new PendingWrite(Configuration<TEntity>(), PendingWriteKind.Update, item));
    }

    /// <summary>
    ///     Stages an update of the named members only (and of the concurrency token and the update's lifecycle stamps
    ///     the model declares): every other stored column keeps what it holds.
    /// </summary>
    internal void StagePartialUpdate<TEntity>(TEntity item, IReadOnlyList<string> members) where TEntity : class
    {
        var configuration = Configuration<TEntity>();
        var columns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            var column = configuration.ColumnFor(member)
                         ?? throw new NotSupportedException($"'{typeof(TEntity).Name}' has no mapped member '{member}' to modify.");
            if (configuration.Keys.Contains(column))
            {
                throw new NotSupportedException(
                    $"'{member}' is part of '{typeof(TEntity).Name}''s key, which identifies the row and is never modified.");
            }

            if (column.IsStoreGenerated)
            {
                throw new NotSupportedException(
                    $"'{member}' is store-generated: the store assigns it, and an update never writes it.");
            }

            if (column == configuration.ConcurrencyToken)
            {
                throw new NotSupportedException(
                    $"'{member}' is the concurrency token, which the engine bumps on every update; name the members you changed.");
            }

            columns.Add(column.Name);
        }

        EntityLifecycle.StampForUpdate(item, Conventions, ServiceProvider);
        foreach (var stamp in EntityLifecycle.UpdateStamps(typeof(TEntity), Conventions, ServiceProvider))
        {
            if (configuration.ColumnFor(stamp.Name) is { } stampColumn)
            {
                columns.Add(stampColumn.Name);
            }
        }

        _pending.Add(new PendingWrite(configuration, PendingWriteKind.Update, item) { Members = columns });
    }

    internal void StageDelete<TEntity>(TEntity item) where TEntity : class =>
        _pending.Add(EntityLifecycle.TrySoftDelete(item, Conventions, ServiceProvider)
            ? new PendingWrite(Configuration<TEntity>(), PendingWriteKind.Update, item)
            : new PendingWrite(Configuration<TEntity>(), PendingWriteKind.Delete, item));

    // -------------------------------------------------------------- commit (atomic flush)

    public int Commit() => CommitAsync().GetAwaiter().GetResult();

    public int Commit(Action<SaveOptions> options) => Commit();

    public Task<int> CommitAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);

    public async Task<int> CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_pending.Count == 0)
        {
            return 0;
        }

        var writes = InsertsAfterWhatFreesTheirValues(OrderedByForeignKeys(_pending));
        _pending.Clear();

        using var activity = DataActivitySource.Instance.StartActivity($"{Dialect.System}.commit", ActivityKind.Client);
        activity?.SetTag("db.system", Dialect.System);
        activity?.SetTag("equantic.writes", writes.Count);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Behind the RetryCommits opt-in, a transient failure re-runs the whole flush (its transaction rolled back).
            // A taken key rolls the flush back like any other failure, and reaches the caller as DuplicateKeyException.
            var flushed = await TranslatingAsync(() =>
                RetryAsync(write: true, _ => FlushAsync(writes, cancellationToken), cancellationToken)).ConfigureAwait(false);

            DataMetrics.Commits.Add(1, new KeyValuePair<string, object?>("db.system", Dialect.System));
            DataMetrics.Writes.Add(flushed, new KeyValuePair<string, object?>("db.system", Dialect.System));
            if (CommandLogger.IsEnabled(LogLevel.Information))
            {
                CommandLogger.Log(LogLevel.Information, DataEvents.CommitExecuted,
                    "Committed {Writes} staged write(s) ({Elapsed:0.0} ms)", flushed, stopwatch.Elapsed.TotalMilliseconds);
            }

            return flushed;
        }
        catch (DuplicateKeyException refusal) when (OrderedRefusal(writes, refusal) is { } explained)
        {
            throw explained;
        }
        catch (ConcurrencyConflictException conflict)
        {
            DataMetrics.ConcurrencyConflicts.Add(1, new KeyValuePair<string, object?>("db.system", Dialect.System));
            CommandLogger.Log(LogLevel.Warning, DataEvents.ConcurrencyConflict, conflict,
                "Concurrency conflict: expected {Expected} row(s), affected {Affected} — the flush rolled back",
                conflict.Expected, conflict.Affected);
            throw;
        }
    }

    private async Task<int> FlushAsync(List<PendingWrite> writes, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Inside an explicit transaction the flush joins it (durable on CommitTransactionAsync); otherwise the
        // flush runs in its own transaction — a relational commit is atomic. A single-statement flush skips the
        // local transaction entirely: one statement is atomic on its own, so the semantics are identical and the
        // BEGIN/COMMIT round trips are saved (the same optimization EF Core applies to one-statement saves).
        var local = _transaction is null && writes.Count > 1
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            await using var batch = connection.CreateBatch();
            batch.Transaction = _transaction ?? local;

            var returning = new List<PendingWrite>();
            var bumped = new List<(PendingWrite Write, object NewVersion)>();
            foreach (var write in writes)
            {
                var command = batch.CreateBatchCommand();
                if (Render(write, command, bumped))
                {
                    returning.Add(write);
                }

                batch.BatchCommands.Add(command);
            }

            long affected;
            if (returning.Count == 0)
            {
                affected = await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    foreach (var write in returning)
                    {
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            AssignReadBack(write, reader);
                        }

                        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await reader.CloseAsync().ConfigureAwait(false);
                    affected = reader.RecordsAffected;
                }
            }

            // The optimistic-concurrency check: every staged write targets exactly one row, so a shortfall means
            // a versioned row changed (or vanished) under us. Nothing is durably applied — this flush rolls back.
            if (bumped.Count > 0 && affected >= 0 && affected < writes.Count)
            {
                throw new ConcurrencyConflictException(writes.Count, affected);
            }

            if (local is not null)
            {
                await local.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            // Only now do the rows hold the new versions. A COMMIT that fails rolls them back, and the entities have to
            // keep the ones they were read with: they are what a retried flush matches the rows against.
            foreach (var (write, newVersion) in bumped)
            {
                write.Configuration.ConcurrencyToken!.Property.SetValue(write.Entity, newVersion);
            }
        }
        catch
        {
            // A failure the driver raised while writing (a value it refused to bind) can leave the transaction gone
            // with the session: rolling it back then throws ObjectDisposedException, which would replace the failure
            // the caller needs to see.
            if (local is not null)
            {
                await RollbackQuietlyAsync(local).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            if (local is not null)
            {
                try
                {
                    await local.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // A transaction on a broken session cannot be disposed cleanly; the server already ended it.
                }
            }
        }

        return writes.Count;
    }

    // -------------------------------------------------------------- bulk load

    /// <summary>
    ///     Loads entities through the store's <b>native bulk mechanism</b> — PostgreSQL binary <c>COPY</c>,
    ///     SQL Server <c>SqlBulkCopy</c>, MySQL's bulk loader — bypassing the staged flush entirely: the rows go
    ///     straight to the server with no statement per row. Runs <b>immediately</b> (like the other set-based
    ///     writes), joins an open explicit transaction when there is one, and applies the lifecycle stamps
    ///     (<c>CreatedAt</c>/<c>UpdatedAt</c> and the WHO members) exactly as a staged insert would.
    ///     <para>
    ///         The honest limits: generated keys are not read back (bulk paths do not return them — assign
    ///         client-side keys), concurrency tokens are stamped but not checked (there is nothing to conflict
    ///         with on an insert), and a dialect without a native path <b>refuses</b> instead of quietly running
    ///         an ordinary batch, because "bulk" that is secretly row-by-row is exactly the kind of hidden cost
    ///         this engine does not ship — stage and <c>Commit()</c> there, which already batches.
    ///     </para>
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="entities">The entities to load.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows loaded.</returns>
    public async Task<long> BulkInsertAsync<TEntity>(IEnumerable<TEntity> entities,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var configuration = Model.For(typeof(TEntity));
        if (!Dialect.SupportsBulkInsert)
        {
            throw new NotSupportedException(
                $"{Dialect.System} has no native bulk-load path; stage the entities and Commit() — the flush " +
                "already batches them into one round trip.");
        }

        var materialized = entities as IReadOnlyList<TEntity> ?? entities.ToList();
        if (materialized.Count == 0)
        {
            return 0;
        }

        // A generated key or a store-generated column has no value to send and none comes back, so it is simply
        // not part of the load: the store assigns it.
        var columns = configuration.Columns
            .Where(column => !(configuration.KeyIsGenerated && column == configuration.Key) && !column.IsStoreGenerated)
            .ToList();

        var rows = new List<object?[]>(materialized.Count);
        foreach (var entity in materialized)
        {
            EntityLifecycle.StampForInsert(entity, Conventions, ServiceProvider);
            EntityLifecycle.StampForUpdate(entity, Conventions, ServiceProvider);
            rows.Add(columns.Select(column => Dialect.BindValue(column.Read(entity))).ToArray());
        }

        using var activity = DataActivitySource.Instance.StartActivity($"{Dialect.System}.bulk_insert", ActivityKind.Client);
        activity?.SetTag("db.system", Dialect.System);
        activity?.SetTag("equantic.writes", rows.Count);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var connection = await ConnectionAsync(cancellationToken).ConfigureAwait(false);
        var loaded = await TranslatingAsync(() => Dialect.BulkInsertAsync(connection, _transaction,
            Dialect.Quote(configuration.TableName), columns, rows, cancellationToken)).ConfigureAwait(false);

        DataMetrics.Writes.Add(loaded, new KeyValuePair<string, object?>("db.system", Dialect.System));
        if (CommandLogger.IsEnabled(LogLevel.Information))
        {
            CommandLogger.Log(LogLevel.Information, DataEvents.CommandExecuted,
                "Bulk-loaded {Rows} row(s) into {Table} ({Elapsed:0.0} ms)",
                loaded, configuration.TableName, stopwatch.Elapsed.TotalMilliseconds);
        }

        return loaded;
    }

    // -------------------------------------------------------------- raw SQL escape hatch

    /// <summary>
    ///     Runs arbitrary SQL and materializes each row into <typeparamref name="TResult" /> <b>by column
    ///     name</b> — the typed escape hatch for the query the engine cannot express (window functions, CTEs,
    ///     vendor extensions, a reporting shape that is nobody's entity). Values convert into the target member
    ///     the same way entity materialization converts them; result columns with no matching member are
    ///     ignored, and members with no matching column keep their default.
    ///     <para>
    ///         The SQL is yours: no global query filter, no soft-delete filter and no pushdown analysis apply.
    ///         Parameters bind positionally as <c>@p0, @p1…</c> — never interpolate values into the text.
    ///     </para>
    /// </summary>
    /// <typeparam name="TResult">The result shape (a DTO, a record, or the entity itself).</typeparam>
    /// <param name="sql">The SQL text.</param>
    /// <param name="parameters">The values bound as <c>@p0…</c>, in order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The materialized rows.</returns>
    public Task<IReadOnlyList<TResult>> QueryAsync<TResult>(string sql, IReadOnlyList<object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TResult : new() =>
        RetryAsync<IReadOnlyList<TResult>>(write: false, async _ =>
        {
            await using var command = await CommandAsync(sql,
                (parameters ?? []).Select(Dialect.BindValue).ToList(), cancellationToken).ConfigureAwait(false);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var results = new List<TResult>();
            var binder = RelationalRowBinder<TResult>.For(reader);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(binder.Bind(reader));
            }

            return results;
        }, cancellationToken);

    /// <summary>
    ///     Runs arbitrary non-query SQL (DDL, a vendor-specific statement, a maintenance command) and reports
    ///     the rows affected. The SQL is yours — parameters bind positionally as <c>@p0…</c>.
    /// </summary>
    /// <param name="sql">The SQL text.</param>
    /// <param name="parameters">The values bound as <c>@p0…</c>, in order.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows affected.</returns>
    public Task<int> ExecuteAsync(string sql, IReadOnlyList<object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        RetryAsync(write: true, async _ =>
        {
            await using var command = await CommandAsync(sql,
                (parameters ?? []).Select(Dialect.BindValue).ToList(), cancellationToken).ConfigureAwait(false);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public int CommitAndRefreshChanges() => Commit();
    public int CommitAndRefreshChanges(Action<SaveOptions> options) => Commit();
    public Task<int> CommitAndRefreshChangesAsync(CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);
    public Task<int> CommitAndRefreshChangesAsync(Action<SaveOptions> options, CancellationToken cancellationToken = default) => CommitAsync(cancellationToken);

    /// <summary>Discards every staged (uncommitted) write.</summary>
    public void RollbackChanges() => _pending.Clear();

    public virtual SaveOptions GetSaveOptions() => new();

    // -------------------------------------------------------------- explicit transactions

    /// <summary>Opens a transaction: subsequent commits flush into it (visible to this unit of work's reads) until it is committed or rolled back.</summary>
    public async Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is null)
        {
            var connection = await ConnectionAsync(cancellationToken).ConfigureAwait(false);
            _transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Flushes any staged writes into the transaction and makes it durable. The transaction ends either way: a
    ///     commit that fails (a flush refused, a deferred constraint checked at <c>COMMIT</c>, a session lost) rolls
    ///     back what it had not made durable, and the named locks taken inside it end with it. A key the store refuses
    ///     at <c>COMMIT</c> reaches the caller as <see cref="DuplicateKeyException" />, as it does from a flush.
    /// </summary>
    public async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is not { } transaction)
        {
            return;
        }

        try
        {
            await CommitAsync(cancellationToken).ConfigureAwait(false);
            await TranslatingAsync(async () =>
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(transaction).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await EndTransactionAsync(transaction).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Rolls the transaction back and discards staged writes. The transaction and its named locks end even when the
    ///     rollback itself fails (a session already lost, whose transaction the server rolled back with it).
    /// </summary>
    public async Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        _pending.Clear();
        if (_transaction is not { } transaction)
        {
            await EndTransactionLocksAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await EndTransactionAsync(transaction).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Forgets the explicit transaction and ends the named locks taken inside it. The transaction is cleared first,
    ///     so a lock released by statement (MySQL's <c>RELEASE_LOCK</c>) runs outside it; a lock the store would have
    ///     kept is never left counted as held.
    /// </summary>
    private async Task EndTransactionAsync(DbTransaction transaction)
    {
        _transaction = null;
        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // A transaction on a broken session cannot be disposed cleanly; the server already ended it.
        }

        await EndTransactionLocksAsync().ConfigureAwait(false);
    }

    /// <summary>Rolls back a transaction whose commit failed; the commit's failure is the one worth reporting.</summary>
    private static async Task RollbackQuietlyAsync(DbTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Already rolled back by the server (a refused COMMIT, a lost session), or nothing left to undo.
        }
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
        new RelationalSet<TEntity>(this);

    // -------------------------------------------------------------- change-tracking hooks (mapped to the lean model)

    /// <summary>Stages the current entity as a full-row update by key.</summary>
    public void ApplyCurrentValues<TEntity>(TEntity original, TEntity current) where TEntity : class, IEntity =>
        StageUpdate(current);

    /// <summary>No-op: the lean model does not track read entities.</summary>
    public void Attach<TEntity>(TEntity item) where TEntity : class, IEntity { }

    /// <summary>Stages the entity as a full-row update by key.</summary>
    public void SetModified<TEntity>(TEntity item) where TEntity : class => StageUpdate(item);

    public void LoadCollection<TEntity, TElement>(TEntity item,
        Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        Expression<Func<TElement, bool>>? filter = null)
        where TEntity : class where TElement : class =>
        throw new NotSupportedException("The lean relational unit of work does not track navigations; query the related set explicitly.");

    public Task LoadCollectionAsync<TEntity, TElement>(TEntity item,
        Expression<Func<TEntity, IEnumerable<TElement>>> navigationProperty,
        Expression<Func<TElement, bool>>? filter = null)
        where TEntity : class where TElement : class =>
        throw new NotSupportedException("The lean relational unit of work does not track navigations; query the related set explicitly.");

    public void Reload<TEntity>(TEntity item) where TEntity : class =>
        throw new NotSupportedException("The lean unit of work does not track read entities; re-query the row instead.");

    // -------------------------------------------------------------- write rendering

    /// <summary>Renders one staged write into a batch command; true when the command reads back a generated key.</summary>
    private bool Render(PendingWrite write, DbBatchCommand command, List<(PendingWrite Write, object NewVersion)> bumped)
    {
        var configuration = write.Configuration;
        var key = configuration.Key;
        var token = configuration.ConcurrencyToken;
        var parameters = new List<object?>();

        string Bind(object? value)
        {
            parameters.Add(Dialect.BindValue(value));
            return "@p" + (parameters.Count - 1);
        }

        var returning = false;
        switch (write.Kind)
        {
            case PendingWriteKind.Insert:
            {
                // What the store assigns is not sent: it is read back, the generated key first.
                var columns = configuration.Columns
                    .Where(column => !(configuration.KeyIsGenerated && column == key) && !column.IsStoreGenerated)
                    .ToList();
                var readBack = ReadBack(configuration);
                var names = string.Join(", ", columns.Select(column => Dialect.Quote(column.Name)));
                var values = string.Join(", ", columns.Select(column => Bind(Dialect.Written(column, column.Read(write.Entity)))));
                // A dialect without RETURNING reads the row back by its key, in the same batch.
                var keyPredicate = readBack.Count == 0 || !Dialect.ReadsBackByKey
                    ? null
                    : !configuration.KeyIsGenerated
                        ? string.Join(" AND ", configuration.Keys.Select(part => $"{Dialect.Quote(part.Name)} = {Bind(part.Read(write.Entity))}"))
                        : Dialect.LastGeneratedKeySql is { } generated ? $"{Dialect.Quote(key.Name)} = {generated}" : null;
                command.CommandText = Dialect.InsertSql(Dialect.Quote(configuration.TableName), names, values,
                    readBack.Select(column => Dialect.Quote(column.Name)).ToList(), keyPredicate);
                returning = readBack.Count > 0;
                break;
            }

            case PendingWriteKind.Update:
            {
                // The token it read goes into the WHERE; the bumped value goes into the SET (written back on success).
                // A store-generated column keeps the value the store assigned: an update never writes it. A
                // member-scoped update writes the members it names and nothing else.
                var columns = configuration.Columns
                    .Where(column => !configuration.Keys.Contains(column) && column != token && !column.IsStoreGenerated)
                    .Where(column => write.Members is null || write.Members.Contains(column.Name))
                    .ToList();
                var assignments = columns.Select(column =>
                    $"{Dialect.Quote(column.Name)} = {Bind(Dialect.Written(column, column.Read(write.Entity)))}").ToList();
                var where = string.Empty;
                if (token is not null)
                {
                    var current = token.Property.GetValue(write.Entity);
                    var next = NextVersion(current, token.Property.PropertyType);
                    bumped.Add((write, next));
                    assignments.Add($"{Dialect.Quote(token.Name)} = {Bind(next)}");
                    where = $" AND {Dialect.Quote(token.Name)} = {Bind(current)}";
                }

                var set = string.Join(", ", assignments);

                command.CommandText =
                    $"UPDATE {Dialect.Quote(configuration.TableName)} SET {set} " +
                    $"WHERE {KeyWhere(configuration, write.Entity, Bind)}" + where;
                break;
            }

            case PendingWriteKind.Delete:
            {
                command.CommandText =
                    $"DELETE FROM {Dialect.Quote(configuration.TableName)} " +
                    $"WHERE {KeyWhere(configuration, write.Entity, Bind)}";
                if (token is not null)
                {
                    bumped.Add((write, token.Property.GetValue(write.Entity)!));
                    command.CommandText += $" AND {Dialect.Quote(token.Name)} = {Bind(token.Property.GetValue(write.Entity))}";
                }

                break;
            }
        }

        for (var index = 0; index < parameters.Count; index++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index;
            parameter.Value = parameters[index] ?? DBNull.Value;
            Dialect.ConfigureParameter(parameter, parameters[index]);
            command.Parameters.Add(parameter);
        }

        return returning;
    }

    /// <summary>The WHERE addressing one row by its (possibly composite) key.</summary>
    private string KeyWhere(RelationalEntityConfiguration configuration, object entity, Func<object?, string> bind) =>
        string.Join(" AND ", configuration.Keys.Select(key =>
            $"{Dialect.Quote(key.Name)} = {bind(key.Property.GetValue(entity))}"));

    /// <summary>The next token value: integers increment, Guids renew.</summary>
    internal static object NextVersion(object? current, Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(int))
        {
            return ((int?)current ?? 0) + 1;
        }

        if (underlying == typeof(long))
        {
            return ((long?)current ?? 0L) + 1L;
        }

        return Guid.NewGuid();
    }

    /// <summary>The columns an insert reads back, in the order it returns them: a generated key, then the store-generated columns.</summary>
    private static List<RelationalColumn> ReadBack(RelationalEntityConfiguration configuration)
    {
        var columns = new List<RelationalColumn>();
        if (configuration.KeyIsGenerated)
        {
            columns.Add(configuration.Key);
        }

        columns.AddRange(configuration.Columns.Where(column => column.IsStoreGenerated));
        return columns;
    }

    /// <summary>Assigns the values an insert returned onto its entity, column by column in <see cref="ReadBack" />'s order.</summary>
    private static void AssignReadBack(PendingWrite write, DbDataReader reader)
    {
        var columns = ReadBack(write.Configuration);
        for (var ordinal = 0; ordinal < columns.Count; ordinal++)
        {
            var column = columns[ordinal];
            var value = reader.IsDBNull(ordinal)
                ? null
                : RelationalMaterializer.Cell(column, RelationalMaterializer.Read(reader, ordinal), column.Property.PropertyType);
            column.Property.SetValue(write.Entity, value);
        }
    }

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
            _transaction?.Dispose();
            _connection?.Dispose();
        }

        _disposed = true;
    }

    /// <summary>
    ///     The staged writes in an order the model's foreign keys accept: the insert of a referenced row before the insert or
    ///     update of a row that references it, and the delete of a referencing row before the delete of the row it
    ///     references. Writes with no such dependency keep their staged order, and so does a set whose dependencies form a
    ///     cycle (the store then reports what it refuses). <see cref="InsertsAfterWhatFreesTheirValues" /> runs over the result.
    /// </summary>
    private static List<PendingWrite> OrderedByForeignKeys(List<PendingWrite> staged)
    {
        if (staged.Count < 2 || !staged.Any(write => write.Configuration.ForeignKeys.Count > 0))
        {
            return staged.ToList();
        }

        // The rows each write inserts or deletes, by entity and key: a referencing write looks up the row it points at.
        var inserted = new Dictionary<(Type, object), List<int>>();
        var deleted = new Dictionary<(Type, object), List<int>>();
        for (var index = 0; index < staged.Count; index++)
        {
            var write = staged[index];
            if (write.Kind == PendingWriteKind.Update || write.Configuration.HasCompositeKey
                || write.Configuration.Key.Store(write.Configuration.Key.Property.GetValue(write.Entity)) is not { } key)
            {
                continue;
            }

            var rows = write.Kind == PendingWriteKind.Insert ? inserted : deleted;
            var at = (write.Configuration.EntityType, key);
            if (!rows.TryGetValue(at, out var writes))
            {
                rows[at] = writes = [];
            }

            writes.Add(index);
        }

        var after = new List<int>[staged.Count];
        var waiting = new int[staged.Count];
        for (var index = 0; index < staged.Count; index++)
        {
            after[index] = [];
        }

        for (var index = 0; index < staged.Count; index++)
        {
            var write = staged[index];
            foreach (var foreignKey in write.Configuration.ForeignKeys)
            {
                // An update of a referencing row may move its reference off a row this flush deletes (to null, or to
                // another row): its previous reference is not known here, so it goes before every delete of that entity.
                if (write.Kind == PendingWriteKind.Update)
                {
                    foreach (var principal in deleted.Where(entry => entry.Key.Item1 == foreignKey.PrincipalType)
                                 .SelectMany(entry => entry.Value).Where(principal => principal != index))
                    {
                        after[index].Add(principal);
                        waiting[principal]++;
                    }
                }

                if (foreignKey.Column.Store(foreignKey.Column.Property.GetValue(write.Entity)) is not { } reference)
                {
                    continue;
                }

                if (write.Kind != PendingWriteKind.Delete && inserted.TryGetValue((foreignKey.PrincipalType, reference), out var principals))
                {
                    foreach (var principal in principals.Where(principal => principal != index))
                    {
                        after[principal].Add(index);
                        waiting[index]++;
                    }
                }
                else if (write.Kind == PendingWriteKind.Delete && deleted.TryGetValue((foreignKey.PrincipalType, reference), out var removed))
                {
                    foreach (var principal in removed.Where(principal => principal != index))
                    {
                        after[index].Add(principal);
                        waiting[principal]++;
                    }
                }
            }
        }

        // The earliest staged write whose dependencies are written goes next, so unrelated writes keep their order.
        var ready = new SortedSet<int>(Enumerable.Range(0, staged.Count).Where(index => waiting[index] == 0));
        var ordered = new List<PendingWrite>(staged.Count);
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            ordered.Add(staged[next]);
            foreach (var dependent in after[next])
            {
                if (--waiting[dependent] == 0)
                {
                    ready.Add(dependent);
                }
            }
        }

        return ordered.Count == staged.Count ? ordered : staged.ToList();
    }

    private enum PendingWriteKind
    {
        Insert,
        Update,
        Delete,
    }

    private sealed record PendingWrite(RelationalEntityConfiguration Configuration, PendingWriteKind Kind, object Entity)
    {
        /// <summary>The columns a member-scoped update writes, or <c>null</c> for every column.</summary>
        public IReadOnlySet<string>? Members { get; init; }
    }
}

/// <summary>The strongly-typed unit of work a consumer derives for its database.</summary>
public abstract class RelationalUnitOfWork<TDatabase>(IServiceProvider serviceProvider, DbDataSource dataSource, SqlDialect dialect, RelationalModel model)
    : RelationalUnitOfWork(serviceProvider, dataSource, dialect, model)
    where TDatabase : class;
