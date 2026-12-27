using eQuantic.Core.Data.Cassandra.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Migration;

/// <summary>
///     The Cassandra execution context handed to a <see cref="IMigrationBuilder.Run" /> escape hatch: it exposes
///     the <see cref="ISession" /> so a migration can run any CQL when the fluent operations are not enough.
/// </summary>
public sealed class CassandraMigrationExecutionContext : IMigrationExecutionContext
{
    private readonly CassandraMigrationOptions? _options;

    /// <summary>A context over a session, under the default <see cref="CassandraMigrationOptions" />.</summary>
    /// <param name="session">The session.</param>
    public CassandraMigrationExecutionContext(ISession session)
        : this(session, null)
    {
    }

    /// <summary>A context over a session.</summary>
    /// <param name="session">The session.</param>
    /// <param name="options">How the migration's statements run, or <c>null</c> for the defaults.</param>
    public CassandraMigrationExecutionContext(ISession session, CassandraMigrationOptions? options)
    {
        Session = session;
        _options = options;
    }

    /// <summary>The session.</summary>
    public ISession Session { get; }

    /// <summary>
    ///     Executes a statement on <see cref="Session" /> as the migration's own steps are: it waits for its answer as long as
    ///     <see cref="CassandraMigrationOptions.StatementTimeout" /> says, and is sent once. One executed on the session itself
    ///     waits as long as the session waits for a query.
    /// </summary>
    /// <param name="cql">The statement's text.</param>
    /// <param name="values">The values of its <c>?</c> placeholders.</param>
    /// <returns>The statement's rows.</returns>
    public Task<RowSet> ExecuteAsync(string cql, params object?[] values) =>
        CassandraMigrationStatements.ExecuteAsync(Session, _options, cql, values);
}

/// <summary>Convenience access to the Cassandra session from the provider-agnostic context.</summary>
public static class CassandraMigrationExecutionContextExtensions
{
    /// <summary>Narrows the context to Cassandra (e.g. <c>ctx.AsCassandra().Session</c>).</summary>
    /// <param name="context">The provider-agnostic context.</param>
    public static CassandraMigrationExecutionContext AsCassandra(this IMigrationExecutionContext context) =>
        (CassandraMigrationExecutionContext)context;
}

/// <summary>
///     Applies provider-agnostic <see cref="MigrationOperation" />s to Cassandra as CQL DDL: it creates tables
///     (with the partition/clustering keys and column types from the model) and single-column secondary indexes,
///     runs keyed data updates, and hands the session to escape-hatch steps. Cassandra's rigid schema means
///     column type changes (and other document-store data mutations) are reported as not supported.
/// </summary>
/// <remarks>
///     Every statement waits for its answer as long as <see cref="CassandraMigrationOptions.StatementTimeout" /> says, not
///     as long as the session waits for a query. A step the cluster applied after the client stopped waiting is found
///     applied when the migration runs again: the statements that create or drop a table or an index say <c>IF [NOT]
///     EXISTS</c>, and an <c>ALTER TABLE</c> the cluster refuses is held to the table's columns, and passes when they
///     are already as it would leave them.
/// </remarks>
public sealed class CassandraMigrationExecutor : IMigrationExecutor
{
    private readonly ISession _session;
    private readonly CassandraModel _model;
    private readonly CassandraMigrationOptions? _options;
    private readonly CassandraMigrationExecutionContext _context;

    /// <summary>Initializes the executor with the default <see cref="CassandraMigrationOptions" />.</summary>
    /// <param name="session">The session.</param>
    /// <param name="model">The Cassandra model.</param>
    public CassandraMigrationExecutor(ISession session, CassandraModel model)
        : this(session, model, null)
    {
    }

    /// <summary>Initializes the executor.</summary>
    /// <param name="session">The session.</param>
    /// <param name="model">The Cassandra model.</param>
    /// <param name="options">How the migration's statements run, or <c>null</c> for the defaults.</param>
    public CassandraMigrationExecutor(ISession session, CassandraModel model, CassandraMigrationOptions? options)
    {
        _session = session;
        _model = model;
        _options = options;
        _context = new CassandraMigrationExecutionContext(session, options);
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
                {
                    var configuration = _model.For(ensure.EntityType);
                    await ExecuteAsync(CreateTable(configuration)).ConfigureAwait(false);

                    // The model's declared search indexes are part of the table's schema: LIKE pushdown needs them.
                    foreach (var search in configuration.SearchColumns)
                    {
                        await ExecuteAsync(CreateSearchIndex(configuration, search)).ConfigureAwait(false);
                    }

                    break;
                }
                case EnsureIndexOperation index:
                    await ExecuteAsync(CreateIndex(index)).ConfigureAwait(false);
                    break;
                case AddFieldOperation add:
                {
                    var configuration = _model.For(add.EntityType);
                    var member = add.Field.GetMemberName();
                    var column = configuration.Columns.FirstOrDefault(candidate =>
                                     CassandraEntityConfiguration.Same(candidate.Member, member))
                                 ?? throw new NotSupportedException(
                                     $"'{add.EntityType.Name}' has no mapped column '{member}' to add.");
                    await AlterAsync(configuration, $"ADD {column.Name} {column.CqlType}",
                        columns => columns.TryGetValue(Stored(column.Name), out var type)
                                   && type == CassandraDatabaseSnapshotSource.Normalize(column.CqlType)).ConfigureAwait(false);
                    break;
                }

                case DropFieldOperation drop:
                    await AlterAsync(_model.For(drop.EntityType), $"DROP {drop.Field}",
                        columns => columns.Count > 0 && !columns.ContainsKey(Stored(drop.Field))).ConfigureAwait(false);
                    break;
                case UpdateOperation update:
                {
                    var (cql, values) = Update(update);
                    await ExecuteAsync(cql, values).ConfigureAwait(false);
                    break;
                }

                case RenameFieldOperation rename:
                {
                    var configuration = _model.For(rename.EntityType);
                    var from = rename.CurrentName ?? configuration.ColumnFor(rename.Field!.GetMemberName());
                    await AlterAsync(configuration, $"RENAME {from} TO {rename.NewName}",
                        columns => !columns.ContainsKey(Stored(from)) && columns.ContainsKey(Stored(rename.NewName))).ConfigureAwait(false);
                    break;
                }

                case ConvertFieldOperation:
                    throw new NotSupportedException(
                        "Cassandra cannot change a column's type; add a new column and backfill it with a Run step instead.");
                case DropCollectionOperation discard:
                    await ExecuteAsync($"DROP TABLE IF EXISTS {discard.Name}").ConfigureAwait(false);
                    break;

                case RenameCollectionOperation:
                    throw new NotSupportedException(
                        "Cassandra cannot rename a table: there is no ALTER that does it, and the rows are laid " +
                        "out under the old name. Create the new table, copy the data across, and drop the old one " +
                        "once the readers have moved.");

                case ResizeFieldOperation:
                    throw new NotSupportedException(
                        "Cassandra has no sized types to resize — a text column holds what it holds. Nothing needs " +
                        "doing here; remove the step.");

                case RunOperation run:
                    await run.Action(_context, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported migration operation '{operation.GetType().Name}'.");
            }
        }
    }

    private Task<RowSet> ExecuteAsync(string cql, params object?[] values) =>
        CassandraMigrationStatements.ExecuteAsync(_session, _options, cql, values);

    /// <summary>
    ///     Alters the entity's table. CQL has no <c>IF NOT EXISTS</c> for a column (Cassandra 4.1 brought one, and older
    ///     clusters refuse it), so an <c>ALTER</c> whose change is already there is refused: one an earlier run sent and
    ///     stopped waiting for, or one the table was created with. A refusal is therefore held to the table's columns: when
    ///     they are as the step would leave them it is done, and otherwise the refusal stands. The columns are read after
    ///     the refusal, not before the statement, so a change that lands in between is seen too.
    /// </summary>
    /// <param name="configuration">The entity's mapping.</param>
    /// <param name="change">What follows <c>ALTER TABLE &lt;table&gt;</c>.</param>
    /// <param name="applied">Whether the table's columns, each with its type, are as the step would leave them.</param>
    private async Task AlterAsync(CassandraEntityConfiguration configuration, string change,
        Func<IReadOnlyDictionary<string, string>, bool> applied)
    {
        try
        {
            await ExecuteAsync($"ALTER TABLE {configuration.TableName} {change}").ConfigureAwait(false);
        }
        catch (InvalidQueryException)
        {
            if (!applied(await ColumnsAsync(configuration.TableName).ConfigureAwait(false)))
            {
                throw;
            }
        }
    }

    /// <summary>The columns the cluster holds for a table, by stored name, each with its type. None when the table is not there.</summary>
    private async Task<IReadOnlyDictionary<string, string>> ColumnsAsync(string table)
    {
        if (_session.Keyspace is not { } keyspace)
        {
            return new Dictionary<string, string>();
        }

        var rows = await ExecuteAsync(
            "SELECT column_name, type FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?",
            keyspace, Stored(table)).ConfigureAwait(false);
        return rows.ToDictionary(row => row.GetValue<string>("column_name"),
            row => CassandraDatabaseSnapshotSource.Normalize(row.GetValue<string>("type")), StringComparer.Ordinal);
    }

    /// <summary>An identifier as the cluster stores it: folded to lower case, unless it is quoted.</summary>
    private static string Stored(string identifier) =>
        identifier is ['"', .. var quoted, '"'] ? quoted.Replace("\"\"", "\"", StringComparison.Ordinal) : identifier.ToLowerInvariant();

    private static string CreateTable(CassandraEntityConfiguration configuration)
    {
        var columns = string.Join(", ", configuration.Columns.Select(column => $"{column.Name} {column.CqlType}"));
        var partition = "(" + string.Join(", ", configuration.PartitionKeys) + ")";
        var clustering = configuration.ClusteringKeys.Count > 0
            ? ", " + string.Join(", ", configuration.ClusteringKeys.Select(key => key.Column))
            : string.Empty;

        var cql = $"CREATE TABLE IF NOT EXISTS {configuration.TableName} ({columns}, PRIMARY KEY ({partition}{clustering}))";

        var with = new List<string>();
        if (configuration.ClusteringKeys.Count > 0)
        {
            with.Add("CLUSTERING ORDER BY ("
                     + string.Join(", ", configuration.ClusteringKeys.Select(key => $"{key.Column} {(key.Descending ? "DESC" : "ASC")}"))
                     + ")");
        }

        if (configuration.DefaultTtlSeconds is { } ttl)
        {
            with.Add($"default_time_to_live = {ttl}");
        }

        if (with.Count > 0)
        {
            cql += " WITH " + string.Join(" AND ", with);
        }

        return cql;
    }

    private string CreateIndex(EnsureIndexOperation operation)
    {
        if (operation.Method != IndexMethod.Default)
        {
            throw new NotSupportedException(
                $"Cassandra has no '{operation.Method}' index structure; declare LIKE search with SearchIndex(...) on the model, " +
                "or use the cluster's native tooling via Run(...).");
        }

        if (operation.Filter is not null)
        {
            throw new NotSupportedException(
                "Cassandra has no filtered indexes; model the access pattern with the primary key instead.");
        }

        if (operation.ExpireAfter is not null)
        {
            throw new NotSupportedException(
                "Cassandra has no TTL indexes; write expiring rows with CommitAsync(o => o.WithTtl(...)), or set the " +
                "table's default_time_to_live via Run(...).");
        }

        if (operation.Keys.Count != 1)
        {
            throw new NotSupportedException(
                "Cassandra secondary indexes are single-column; a composite index is not supported (model the access pattern with the primary key or a Run step).");
        }

        var configuration = _model.For(operation.EntityType);
        return $"CREATE INDEX IF NOT EXISTS ON {configuration.TableName} ({configuration.ColumnFor(operation.Keys[0].Selector.GetMemberName())})";
    }

    private static string CreateSearchIndex(CassandraEntityConfiguration configuration, CassandraSearchColumn search) =>
        $"CREATE CUSTOM INDEX IF NOT EXISTS {configuration.TableName}_{search.Column}_search " +
        $"ON {configuration.TableName} ({search.Column}) " +
        "USING 'org.apache.cassandra.index.sasi.SASIIndex' " +
        $"WITH OPTIONS = {{'mode': '{(search.Mode == CassandraSearchMode.Contains ? "CONTAINS" : "PREFIX")}'" +
        (search.CaseInsensitive
            ? ", 'analyzer_class': 'org.apache.cassandra.index.sasi.analyzer.NonTokenizingAnalyzer', 'case_sensitive': 'false'"
            : string.Empty) +
        "}";

    private (string Cql, object?[] Values) Update(UpdateOperation operation)
    {
        var configuration = _model.For(operation.EntityType);
        var (where, whereValues, allowFiltering) = CassandraCqlRenderer.Render(configuration, FilterInterpreter.Interpret(operation.Predicate));
        if (allowFiltering)
        {
            throw new NotSupportedException("A Cassandra migration Update requires the primary key; it cannot filter on non-key columns.");
        }

        var set = string.Join(", ", operation.Sets.Select(assignment => $"{configuration.ColumnFor(assignment.Field.GetMemberName())} = ?"));
        var values = operation.Sets.Select(assignment => assignment.Value).Concat(whereValues).ToArray();
        return ($"UPDATE {configuration.TableName} SET {set} WHERE {where}", values);
    }
}
