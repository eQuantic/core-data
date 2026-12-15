using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Relational.Migration;

/// <summary>
///     The relational execution context handed to a <see cref="IMigrationBuilder.Run" /> escape hatch: it exposes
///     the open <see cref="DbConnection" /> so a migration can run any SQL when the fluent operations are not enough.
/// </summary>
/// <param name="connection">The open connection.</param>
public sealed class RelationalMigrationExecutionContext(DbConnection connection) : IMigrationExecutionContext
{
    /// <summary>The open connection.</summary>
    public DbConnection Connection { get; } = connection;
}

/// <summary>Convenience access to the connection from the provider-agnostic context.</summary>
public static class RelationalMigrationExecutionContextExtensions
{
    /// <summary>Narrows the context to the relational engine (e.g. <c>ctx.AsRelational().Connection</c>).</summary>
    /// <param name="context">The provider-agnostic context.</param>
    public static RelationalMigrationExecutionContext AsRelational(this IMigrationExecutionContext context) =>
        (RelationalMigrationExecutionContext)context;
}

/// <summary>
///     Applies provider-agnostic <see cref="MigrationOperation" />s as SQL DDL/DML: <c>CREATE TABLE</c> from the
///     model (column types from the dialect, generated keys declared), single- and multi-column indexes, keyed
///     data updates, column renames and type conversions — and hands the connection to escape-hatch steps.
/// </summary>
public sealed class RelationalMigrationExecutor : IMigrationExecutor
{
    private readonly DbDataSource _dataSource;
    private readonly SqlDialect _dialect;
    private readonly RelationalModel _model;

    /// <summary>Initializes the executor.</summary>
    public RelationalMigrationExecutor(DbDataSource dataSource, SqlDialect dialect, RelationalModel model)
    {
        _dataSource = dataSource;
        _dialect = dialect;
        _model = model;
    }

    /// <inheritdoc />
    public async Task ApplyAsync(IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken = default)
    {
        // A step that cannot run is refused before any runs, so a migration never stops half applied for a reason
        // the model already knew.
        foreach (var add in operations.OfType<AddFieldOperation>())
        {
            var configuration = _model.For(add.EntityType);
            var column = Column(configuration, add.Field.GetMemberName());
            if (column.IsRequired && !column.IsStoreGenerated && column.DefaultValue is null)
            {
                throw new InvalidOperationException(
                    $"'{configuration.EntityType.Name}.{column.Property.Name}' is required, and adding it to a table that may " +
                    "already hold rows needs the value those rows take. Declare it with [DefaultValue(...)] or Default(...).");
            }
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var context = new RelationalMigrationExecutionContext(connection);

        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (operation)
            {
                case EnsureCollectionOperation ensure:
                {
                    var configuration = _model.For(ensure.EntityType);
                    await EnsureEnumTypesAsync(connection, configuration.Columns, cancellationToken).ConfigureAwait(false);
                    await EnsurePrerequisitesAsync(connection, configuration, configuration.Columns, cancellationToken).ConfigureAwait(false);
                    await ExecuteAsync(connection, CreateTable(configuration), [], cancellationToken).ConfigureAwait(false);

                    // The model's declared search indexes are part of the table's schema where the dialect can
                    // materialize them (PostgreSQL: GIN trigram); elsewhere the declaration is a no-op by design.
                    foreach (var search in configuration.SearchColumns)
                    {
                        foreach (var sql in _dialect.SearchIndexSql(
                                     $"ix_{configuration.TableName}_{search.Column.Name}_search",
                                     _dialect.Quote(configuration.TableName), _dialect.Quote(search.Column.Name)))
                        {
                            await ExecuteAsync(connection, sql, [], cancellationToken).ConfigureAwait(false);
                        }
                    }

                    // The ordered-read declaration materializes as one multi-column index with the declared directions.
                    if (configuration.ClusteringColumns.Count > 0)
                    {
                        var list = string.Join(", ", configuration.ClusteringColumns.Select(clustering =>
                            $"{_dialect.Quote(clustering.Column.Name)}{(clustering.Descending ? " DESC" : string.Empty)}"));
                        await ExecuteAsync(connection,
                            _dialect.CreateIndexSql(_dialect.Quote($"ix_{configuration.TableName}_clustering"),
                                _dialect.Quote(configuration.TableName), list, unique: false),
                            [], cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }

                case EnsureIndexOperation index:
                    await ExecuteAsync(connection, CreateIndex(index), [], cancellationToken).ConfigureAwait(false);
                    break;
                case UpdateOperation update:
                {
                    var (sql, parameters) = Update(update);
                    await ExecuteAsync(connection, sql, parameters, cancellationToken).ConfigureAwait(false);
                    break;
                }

                case RenameFieldOperation rename:
                {
                    var configuration = _model.For(rename.EntityType);
                    // A stated pair is already in stored form and goes through verbatim. A selector has to be
                    // resolved against the model, and its target then takes the naming convention the way a
                    // hand-written rename expects.
                    var (from, to) = rename.CurrentName is { } stated
                        ? (stated, rename.NewName)
                        : (Column(configuration, rename.Field!.GetMemberName()).Name, _dialect.ColumnName(rename.NewName));
                    await ExecuteAsync(connection,
                        $"ALTER TABLE {_dialect.Quote(configuration.TableName)} RENAME COLUMN {_dialect.Quote(from)} " +
                        $"TO {_dialect.Quote(to)}", [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case AddFieldOperation add:
                {
                    var configuration = _model.For(add.EntityType);
                    var column = Column(configuration, add.Field.GetMemberName());
                    await EnsureEnumTypesAsync(connection, [column], cancellationToken).ConfigureAwait(false);
                    await EnsurePrerequisitesAsync(connection, configuration, [column], cancellationToken).ConfigureAwait(false);
                    // The column's own type, facets included: the same one CREATE TABLE, a resize and the drift
                    // check's expectation state, so an added column is sized the way the model declares it.
                    await ExecuteAsync(connection,
                        _dialect.AddColumnSql(_dialect.Quote(configuration.TableName), _dialect.Quote(column.Name),
                            _dialect.SqlType(column) + Constraints(configuration, column)), [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case DropFieldOperation drop:
                {
                    // The stored name comes as a string by design: the CLR member is usually already gone.
                    var configuration = _model.For(drop.EntityType);
                    await ExecuteAsync(connection,
                        _dialect.DropColumnSql(_dialect.Quote(configuration.TableName), _dialect.Quote(drop.Field)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case ConvertFieldOperation convert:
                {
                    var configuration = _model.For(convert.EntityType);
                    var column = Column(configuration, convert.Field.GetMemberName());
                    await ExecuteAsync(connection,
                        _dialect.AlterColumnType(_dialect.Quote(configuration.TableName), _dialect.Quote(column.Name), SqlTypeOf(convert.To)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case ResizeFieldOperation resize:
                {
                    // The size lives in the model, so the column is restated to whatever it now declares —
                    // the same statement a conversion uses, with the type read from the mapping instead of
                    // named by the caller.
                    var configuration = _model.For(resize.EntityType);
                    var column = Column(configuration, resize.Field.GetMemberName());
                    await ExecuteAsync(connection,
                        _dialect.AlterColumnType(_dialect.Quote(configuration.TableName),
                            _dialect.Quote(column.Name), _dialect.SqlType(column)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case RenameCollectionOperation move:
                    await ExecuteAsync(connection,
                        _dialect.RenameTableSql(_dialect.Quote(move.CurrentName), move.NewName),
                        [], cancellationToken).ConfigureAwait(false);
                    break;

                case DropCollectionOperation discard:
                    await ExecuteAsync(connection, _dialect.DropTableSql(_dialect.Quote(discard.Name)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;

                case RunOperation run:
                    await run.Action(context, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported migration operation '{operation.GetType().Name}'.");
            }
        }
    }

    private string CreateTable(RelationalEntityConfiguration configuration)
    {
        var columns = configuration.Columns.Select(column =>
        {
            var declaration = $"{_dialect.Quote(column.Name)} {_dialect.SqlType(column)}";
            if (column.IsRequired && !column.IsStoreGenerated && !configuration.Keys.Contains(column))
            {
                declaration += " NOT NULL";
            }

            if (!configuration.HasCompositeKey && column == configuration.Key)
            {
                if (configuration.KeyIsGenerated)
                {
                    declaration += " " + _dialect.GeneratedKeyDdl;
                }

                declaration += " PRIMARY KEY";
            }

            return declaration + (column.IsStoreGenerated ? _dialect.StoreGeneratedDdl(configuration.TableName, column) : string.Empty);
        });

        // A composite key declares at the table level; a simple one stays inline on its column.
        var body = string.Join(", ", columns);
        if (configuration.HasCompositeKey)
        {
            body += $", PRIMARY KEY ({string.Join(", ", configuration.Keys.Select(key => _dialect.Quote(key.Name)))})";
        }

        // The CHECKs go after every column, at the table level: SQL Server refuses a column-level CHECK that
        // comes before a column whose default is NEXT VALUE FOR, and the table level means the same everywhere.
        foreach (var check in configuration.Columns
                     .Select(column => _dialect.CheckConstraintSql(_dialect.Quote(column.Name), column)).OfType<string>())
        {
            body += ", " + check;
        }

        return _dialect.CreateTableSql(_dialect.Quote(configuration.TableName), body);
    }

    /// <summary>
    ///     What follows an added column's type: how the store fills it when it is store-generated, <c>NOT NULL</c> with
    ///     the value existing rows take when it is required, and its CHECK.
    /// </summary>
    private string Constraints(RelationalEntityConfiguration configuration, RelationalColumn column) =>
        (column.IsStoreGenerated ? _dialect.StoreGeneratedDdl(configuration.TableName, column)
            : column.IsRequired ? " NOT NULL DEFAULT " + _dialect.Literal(_dialect.BindValue(column.Store(column.DefaultValue)))
            : string.Empty)
        + (_dialect.CheckConstraintSql(_dialect.Quote(column.Name), column) is { } check ? " " + check : string.Empty);

    /// <summary>Creates what the store-generated columns need before their table (a sequence object).</summary>
    private async Task EnsurePrerequisitesAsync(DbConnection connection, RelationalEntityConfiguration configuration,
        IEnumerable<RelationalColumn> columns, CancellationToken cancellationToken)
    {
        foreach (var column in columns.Where(column => column.IsStoreGenerated))
        {
            foreach (var sql in _dialect.StoreGeneratedPrerequisiteSql(configuration.TableName, column))
            {
                await ExecuteAsync(connection, sql, [], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Creates the native enum types <paramref name="columns" /> use, before the DDL that uses them, and has
    ///     the driver read the types again so the rows written next can carry them.
    /// </summary>
    private async Task EnsureEnumTypesAsync(DbConnection connection, IEnumerable<RelationalColumn> columns,
        CancellationToken cancellationToken)
    {
        var created = false;
        foreach (var native in columns.Where(column => column.Converter is null)
                     .Select(column => RelationalNativeEnum.EnumOf(column.StoredType)).OfType<Type>().Distinct()
                     .Select(_dialect.NativeEnumOf).OfType<RelationalNativeEnum>())
        {
            if (_dialect.CreateEnumTypeSql(native) is { } sql)
            {
                await ExecuteAsync(connection, sql, [], cancellationToken).ConfigureAwait(false);
                created = true;
            }
        }

        if (created)
        {
            await _dialect.ReloadTypesAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    private string CreateIndex(EnsureIndexOperation operation)
    {
        var configuration = _model.For(operation.EntityType);
        if (operation.ExpireAfter is not null)
        {
            throw new NotSupportedException("Relational stores have no TTL indexes; expire rows with a scheduled delete instead.");
        }

        var keys = operation.Keys
            .Select(key => (Column: Column(configuration, key.Selector.GetMemberName()), key.Descending))
            .ToList();
        var name = operation.Name
                   ?? $"ix_{configuration.TableName}_{string.Join("_", keys.Select(key => key.Column.Name))}";
        var list = string.Join(", ", keys.Select(key => $"{_dialect.Quote(key.Column.Name)}{(key.Descending ? " DESC" : string.Empty)}"));

        return _dialect.CreateIndexSql(_dialect.Quote(name), _dialect.Quote(configuration.TableName), list,
            operation.Unique, operation.Method, FilterFragment(configuration, operation.Filter));
    }

    /// <summary>
    ///     Renders a filtered-index predicate through the same interpretation as query filters, then inlines the
    ///     bound values as literals — DDL cannot carry parameters.
    /// </summary>
    private string? FilterFragment(RelationalEntityConfiguration configuration, LambdaExpression? filter)
    {
        if (filter is null)
        {
            return null;
        }

        try
        {
            return SqlFilterRenderer.RenderInlined(_dialect, configuration, FilterInterpreter.Interpret(filter));
        }
        catch (NotSupportedException inner)
        {
            throw new NotSupportedException(
                $"The filtered-index predicate must be fully expressible in SQL. {inner.Message}", inner);
        }
    }

    private (string Sql, List<object?> Parameters) Update(UpdateOperation operation)
    {
        var configuration = _model.For(operation.EntityType);
        var parameters = new List<object?>();

        var set = string.Join(", ", operation.Sets.Select(assignment =>
        {
            // As its stored form, as every other write binds it: through the column's converter, and as JSON for a
            // JSON text column.
            var column = Column(configuration, assignment.Field.GetMemberName());
            parameters.Add(_dialect.BindValue(column.Store(assignment.Value)));
            return $"{_dialect.Quote(column.Name)} = @p{parameters.Count - 1}";
        }));

        var where = SqlFilterRenderer.Render(_dialect, configuration, FilterInterpreter.Interpret(operation.Predicate), parameters);
        return ($"UPDATE {_dialect.Quote(configuration.TableName)} SET {set} WHERE {where}", parameters);
    }

    private static RelationalColumn Column(RelationalEntityConfiguration configuration, string memberName) =>
        configuration.ColumnFor(memberName)
        ?? throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{memberName}'.");

    private string SqlTypeOf(MigrationFieldType type) => type switch
    {
        MigrationFieldType.String => _dialect.SqlType(typeof(string)),
        MigrationFieldType.Boolean => _dialect.SqlType(typeof(bool)),
        MigrationFieldType.Int32 => _dialect.SqlType(typeof(int)),
        MigrationFieldType.Int64 => _dialect.SqlType(typeof(long)),
        MigrationFieldType.Double => _dialect.SqlType(typeof(double)),
        MigrationFieldType.Decimal => _dialect.SqlType(typeof(decimal)),
        MigrationFieldType.DateTime => _dialect.SqlType(typeof(DateTime)),
        MigrationFieldType.Guid => _dialect.SqlType(typeof(Guid)),
        _ => throw new NotSupportedException($"Cannot convert a relational column to '{type}'."),
    };

    /// <summary>
    ///     Runs a statement. The parameters arrive already through the dialect's <see cref="SqlDialect.BindValue" />,
    ///     and each is typed the way the unit of work types it (<see cref="SqlDialect.ConfigureParameter" />): a JSON
    ///     member or a dictionary document set by an update has to reach PostgreSQL as <c>jsonb</c>.
    /// </summary>
    private async Task ExecuteAsync(DbConnection connection, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        for (var index = 0; index < parameters.Count; index++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index;
            parameter.Value = parameters[index] ?? DBNull.Value;
            _dialect.ConfigureParameter(parameter, parameters[index]);
            command.Parameters.Add(parameter);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Tracks applied migrations in a <c>_migrations</c> table.</summary>
public sealed class RelationalMigrationHistory : IMigrationHistory
{
    private readonly DbDataSource _dataSource;
    private readonly SqlDialect _dialect;

    /// <summary>Initializes the history.</summary>
    public RelationalMigrationHistory(DbDataSource dataSource, SqlDialect dialect)
    {
        _dataSource = dataSource;
        _dialect = dialect;
    }

    private string Table => _dialect.Quote("_migrations");

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = _dialect.CreateTableSql(Table,
            $"{_dialect.Quote("id")} {_dialect.SqlType(typeof(string))} PRIMARY KEY, " +
            $"{_dialect.Quote("title")} {_dialect.SqlType(typeof(string))}, " +
            $"{_dialect.Quote("date")} {_dialect.SqlType(typeof(DateTime))}, " +
            $"{_dialect.Quote("applied_at")} {_dialect.SqlType(typeof(DateTime))}");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> GetAppliedIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_dialect.Quote("id")} FROM {Table}";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public async Task RecordAsync(AppliedMigration migration, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO {Table} VALUES (@p0, @p1, @p2, @p3)";
        var values = new object?[]
        {
            migration.Id, migration.Title,
            DateTime.SpecifyKind(migration.Date, DateTimeKind.Utc), DateTime.UtcNow,
        };
        for (var index = 0; index < values.Length; index++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index;
            parameter.Value = values[index] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
///     Discovers the migrations marked with <see cref="MigrationAttribute" /> across the supplied assemblies,
///     orders them by timestamp, skips the recorded ones and applies the rest through the executor.
/// </summary>
public sealed class RelationalMigrationRunner : IMigrationRunner
{
    private readonly IMigrationExecutor _executor;
    private readonly IMigrationHistory _history;
    private readonly IReadOnlyList<System.Reflection.Assembly> _assemblies;
    private readonly Data.Migration.MigrationSource? _source;

    /// <summary>Initializes the runner.</summary>
    public RelationalMigrationRunner(IMigrationExecutor executor, IMigrationHistory history,
        IEnumerable<System.Reflection.Assembly> assemblies, Data.Migration.MigrationSource? source = null)
    {
        _executor = executor;
        _history = history;
        _assemblies = assemblies.Distinct().ToArray();
        _source = source;
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        await _history.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);

        var pending = Data.Migration.MigrationDiscovery.Pending(_assemblies, _source);
        if (pending.Count == 0)
        {
            return 0;
        }

        var applied = new HashSet<string>(await _history.GetAppliedIdsAsync(cancellationToken).ConfigureAwait(false));

        var count = 0;
        foreach (var (attribute, migration) in pending)
        {
            if (applied.Contains(attribute.Id))
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var builder = new MigrationBuilder();
            migration.Up(builder);

            await _executor.ApplyAsync(builder.Operations, cancellationToken).ConfigureAwait(false);
            await _history
                .RecordAsync(new AppliedMigration(attribute.Id, attribute.Title, attribute.Date, DateTime.UtcNow), cancellationToken)
                .ConfigureAwait(false);

            count++;
        }

        return count;
    }
}
