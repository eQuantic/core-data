using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions;

namespace eQuantic.Core.Data.Relational.Migration;

/// <summary>
///     The relational execution context handed to a <see cref="IMigrationBuilder.Run" /> escape hatch: it exposes
///     the open <see cref="DbConnection" /> so a migration can run any SQL when the fluent operations are not enough,
///     and the migration's <see cref="Transaction" /> on the engines that run a migration in one.
/// </summary>
public sealed class RelationalMigrationExecutionContext : IMigrationExecutionContext
{
    private readonly RelationalMigrationOptions? _options;

    /// <summary>A context over an open connection, outside any transaction.</summary>
    /// <param name="connection">The open connection.</param>
    public RelationalMigrationExecutionContext(DbConnection connection)
        : this(connection, null)
    {
    }

    /// <summary>A context over an open connection, inside the migration's transaction.</summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="transaction">The migration's transaction, or <c>null</c> when it runs outside one.</param>
    public RelationalMigrationExecutionContext(DbConnection connection, DbTransaction? transaction)
        : this(connection, transaction, null)
    {
    }

    /// <summary>A context over an open connection, whose commands take the migrations' timeout.</summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="transaction">The migration's transaction, or <c>null</c> when it runs outside one.</param>
    /// <param name="options">How long a migration's command may take, or <c>null</c> for the default.</param>
    public RelationalMigrationExecutionContext(DbConnection connection, DbTransaction? transaction, RelationalMigrationOptions? options)
    {
        Connection = connection;
        Transaction = transaction;
        _options = options;
    }

    /// <summary>
    ///     The open connection. A command created on it by hand waits as long as the connection string says;
    ///     <see cref="CreateCommand" /> gives it the migrations' timeout.
    /// </summary>
    public DbConnection Connection { get; }

    /// <summary>
    ///     The migration's transaction: on PostgreSQL and SQL Server a migration runs in one, and its steps and its
    ///     record commit together. <c>null</c> on MySQL and MariaDB, which commit DDL implicitly. A command created on
    ///     <see cref="Connection" /> by hand has to carry it on SQL Server; <see cref="CreateCommand" /> sets it.
    /// </summary>
    public DbTransaction? Transaction { get; }

    /// <summary>
    ///     A command on the connection, inside the migration's transaction when it runs in one, with the migrations' timeout
    ///     (<see cref="RelationalMigrationOptions.CommandTimeout" />).
    /// </summary>
    /// <param name="sql">The command's text.</param>
    public DbCommand CreateCommand(string sql) => RelationalMigrationOptions.CreateCommand(_options, Connection, Transaction, sql);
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
    private readonly RelationalMigrationOptions? _options;

    /// <summary>Initializes the executor.</summary>
    public RelationalMigrationExecutor(DbDataSource dataSource, SqlDialect dialect, RelationalModel model)
        : this(dataSource, dialect, model, null)
    {
    }

    /// <summary>Initializes the executor, whose commands take the migrations' timeout.</summary>
    /// <param name="dataSource">The data source its connections come from.</param>
    /// <param name="dialect">The engine's dialect.</param>
    /// <param name="model">The model the steps are resolved against.</param>
    /// <param name="options">How long a migration's command may take, or <c>null</c> for the default.</param>
    public RelationalMigrationExecutor(DbDataSource dataSource, SqlDialect dialect, RelationalModel model,
        RelationalMigrationOptions? options)
    {
        _dataSource = dataSource;
        _dialect = dialect;
        _model = model;
        _options = options;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     On a connection of its own, outside any transaction. The runner applies a migration on its connection, in the
    ///     migration's transaction where the engine runs DDL in one.
    /// </remarks>
    public async Task ApplyAsync(IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ApplyAsync(operations, connection, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Applies the steps on an open connection, inside <paramref name="transaction" /> when one is given.</summary>
    internal async Task ApplyAsync(IReadOnlyList<MigrationOperation> operations, DbConnection connection,
        DbTransaction? transaction, CancellationToken cancellationToken)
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

        var context = new RelationalMigrationExecutionContext(connection, transaction, _options);
        var repeatable = _dialect.RepeatableSteps;

        // The tables this migration creates get their foreign keys once all of its tables exist, so the order of its
        // EnsureCollection steps does not matter. A table that already existed is left as it is. Where the steps of a
        // migration that failed stay, a table is created with its foreign keys instead: one left without them by a run that
        // was cut would look, to the next one, like a table that already existed.
        var referencing = operations.OfType<EnsureCollectionOperation>()
            .Select(ensure => _model.For(ensure.EntityType))
            .Where(configuration => configuration.ForeignKeys.Count > 0)
            .Distinct()
            .ToList();
        var constrained = repeatable is null ? referencing : [];
        if (constrained.Count > 0 && await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } before)
        {
            constrained = constrained.Where(configuration => !before.HasTable(configuration.TableName)).ToList();
        }

        foreach (var operation in operations)
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (operation)
            {
                case EnsureCollectionOperation ensure:
                {
                    var configuration = _model.For(ensure.EntityType);
                    await EnsureEnumTypesAsync(connection, transaction, configuration.Columns, cancellationToken).ConfigureAwait(false);
                    await EnsurePrerequisitesAsync(connection, transaction, configuration, configuration.Columns, cancellationToken).ConfigureAwait(false);
                    await CreateTableAsync(context, repeatable, configuration, cancellationToken).ConfigureAwait(false);

                    // The model's declared search indexes are part of the table's schema where the dialect can
                    // materialize them (PostgreSQL: GIN trigram); elsewhere the declaration is a no-op by design.
                    foreach (var search in configuration.SearchColumns)
                    {
                        foreach (var sql in _dialect.SearchIndexSql(
                                     $"ix_{configuration.TableName}_{search.Column.Name}_search",
                                     _dialect.Quote(configuration.TableName), _dialect.Quote(search.Column.Name)))
                        {
                            await ExecuteAsync(connection, transaction, sql, [], cancellationToken).ConfigureAwait(false);
                        }
                    }

                    // The ordered-read declaration materializes as one multi-column index with the declared directions.
                    if (configuration.ClusteringColumns.Count > 0)
                    {
                        var list = string.Join(", ", configuration.ClusteringColumns.Select(clustering =>
                            $"{_dialect.Quote(clustering.Column.Name)}{(clustering.Descending ? " DESC" : string.Empty)}"));
                        var name = $"ix_{configuration.TableName}_clustering";
                        await CreateIndexAsync(context, repeatable, configuration.TableName, name,
                            quotedTable => _dialect.CreateIndexSql(_dialect.Quote(name), quotedTable, list, unique: false),
                            cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }

                case EnsureIndexOperation index:
                {
                    var (table, name, sql) = CreateIndex(index);
                    await CreateIndexAsync(context, repeatable, table, name, sql, cancellationToken).ConfigureAwait(false);
                    break;
                }

                case UpdateOperation update:
                {
                    var (sql, parameters) = Update(update);
                    await ExecuteAsync(connection, transaction, sql, parameters, cancellationToken).ConfigureAwait(false);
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
                    // A table created after the rename joined the model already has the new name.
                    if (await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } renamed
                        && !renamed.Has(configuration.TableName, from) && renamed.Has(configuration.TableName, to))
                    {
                        break;
                    }

                    await ExecuteAsync(connection, transaction,
                        _dialect.RenameColumnSql(_dialect.Quote(configuration.TableName), from, to), [], cancellationToken)
                        .ConfigureAwait(false);
                    break;
                }

                case AddFieldOperation add:
                {
                    var configuration = _model.For(add.EntityType);
                    var column = Column(configuration, add.Field.GetMemberName());
                    // A table created after the member joined the model already has its column.
                    if (await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } added
                        && added.Has(configuration.TableName, column.Name))
                    {
                        break;
                    }

                    await EnsureEnumTypesAsync(connection, transaction, [column], cancellationToken).ConfigureAwait(false);
                    await EnsurePrerequisitesAsync(connection, transaction, configuration, [column], cancellationToken).ConfigureAwait(false);
                    // The column's own type, facets included: the same one CREATE TABLE, a resize and the drift
                    // check's expectation state, so an added column is sized the way the model declares it.
                    await ExecuteAsync(connection, transaction,
                        _dialect.AddColumnSql(_dialect.Quote(configuration.TableName), _dialect.Quote(column.Name),
                            _dialect.ColumnSqlType(column) + Constraints(configuration, column)), [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case DropFieldOperation drop:
                {
                    // The stored name comes as a string by design: the CLR member is usually already gone.
                    var configuration = _model.For(drop.EntityType);
                    // A table created after the member left the model never had its column.
                    if (await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } dropped
                        && dropped.HasTable(configuration.TableName) && !dropped.Has(configuration.TableName, drop.Field))
                    {
                        break;
                    }

                    await ExecuteAsync(connection, transaction,
                        _dialect.DropColumnSql(_dialect.Quote(configuration.TableName), _dialect.Quote(drop.Field)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case ConvertFieldOperation convert:
                {
                    var configuration = _model.For(convert.EntityType);
                    var column = Column(configuration, convert.Field.GetMemberName());
                    await ExecuteAsync(connection, transaction,
                        _dialect.AlterColumnType(_dialect.Quote(configuration.TableName), _dialect.Quote(column.Name),
                            SqlTypeOf(convert.To), IsNotNull(configuration, column)),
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
                    await ExecuteAsync(connection, transaction,
                        _dialect.AlterColumnType(_dialect.Quote(configuration.TableName),
                            _dialect.Quote(column.Name), _dialect.ColumnSqlType(column), IsNotNull(configuration, column)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case RenameCollectionOperation move:
                {
                    // A database created after the rename joined the model already has the table under its new name.
                    if (await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } moved
                        && !moved.HasTable(move.CurrentName) && moved.HasTable(move.NewName))
                    {
                        break;
                    }

                    await ExecuteAsync(connection, transaction,
                        _dialect.RenameTableSql(_dialect.Quote(move.CurrentName), move.NewName),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case DropCollectionOperation discard:
                {
                    // A database created after the table left the model never had it.
                    if (await CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } discarded
                        && !discarded.HasTable(discard.Name))
                    {
                        break;
                    }

                    await ExecuteAsync(connection, transaction, _dialect.DropTableSql(_dialect.Quote(discard.Name)),
                        [], cancellationToken).ConfigureAwait(false);
                    break;
                }

                case RunOperation run:
                    await run.Action(context, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported migration operation '{operation.GetType().Name}'.");
            }
        }

        foreach (var configuration in constrained)
        {
            foreach (var foreignKey in configuration.ForeignKeys)
            {
                var principal = _model.For(foreignKey.PrincipalType);
                await ExecuteAsync(connection, transaction,
                    _dialect.AddForeignKeySql(_dialect.Quote(configuration.TableName),
                        _dialect.Quote(configuration.ForeignKeyName(foreignKey, principal)), _dialect.Quote(foreignKey.Column.Name),
                        _dialect.Quote(principal.TableName), _dialect.Quote(principal.Key.Name), foreignKey.OnDelete),
                    [], cancellationToken).ConfigureAwait(false);
            }
        }

        if (repeatable is not null && referencing.Count > 0)
        {
            // On every run, and not only the one that created the table: the next one finds the table there.
            var ensured = referencing.Select(configuration => configuration.TableName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (table, principal) in await repeatable.DanglingReferencesAsync(context, cancellationToken).ConfigureAwait(false))
            {
                if (ensured.Contains(table))
                {
                    throw new InvalidOperationException(
                        $"The table '{table}' references '{principal}', which does not exist once the migration's steps have run. " +
                        $"Create '{principal}' in this migration, or in one before it.");
                }
            }
        }
    }

    /// <summary>
    ///     Creates a table that is not there yet: with its foreign keys in the same statement where the steps of a migration
    ///     that failed stay, and otherwise without them, for the end of the migration to add.
    /// </summary>
    private async Task CreateTableAsync(RelationalMigrationExecutionContext context, SqlRepeatableSteps? repeatable,
        RelationalEntityConfiguration configuration, CancellationToken cancellationToken)
    {
        if (repeatable is not null && configuration.ForeignKeys.Count > 0)
        {
            var now = await CatalogAsync(context.Connection, context.Transaction, cancellationToken).ConfigureAwait(false);
            if (now?.HasTable(configuration.TableName) != true)
            {
                var principals = configuration.ForeignKeys.Select(foreignKey => _model.For(foreignKey.PrincipalType)).ToList();
                var sql = CreateTable(configuration, configuration.ForeignKeys.Zip(principals, (foreignKey, principal) =>
                    _dialect.ForeignKeySql(_dialect.Quote(configuration.ForeignKeyName(foreignKey, principal)),
                        _dialect.Quote(foreignKey.Column.Name), _dialect.Quote(principal.TableName),
                        _dialect.Quote(principal.Key.Name), foreignKey.OnDelete)));
                if (principals.All(principal => principal == configuration || now?.HasTable(principal.TableName) == true))
                {
                    await ExecuteAsync(context.Connection, context.Transaction, sql, [], cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await repeatable.CreateReferencingTableAsync(context, sql, cancellationToken).ConfigureAwait(false);
                }

                return;
            }
        }

        await ExecuteAsync(context.Connection, context.Transaction, CreateTable(configuration, []), [], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Creates an index, unless an earlier run of the migration left it where its steps stay.</summary>
    private async Task CreateIndexAsync(RelationalMigrationExecutionContext context, SqlRepeatableSteps? repeatable, string table,
        string name, Func<string, string> sql, CancellationToken cancellationToken)
    {
        if (repeatable is not null
            && await repeatable.HasIndexAsync(context, table, name, sql, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await ExecuteAsync(context.Connection, context.Transaction, sql(_dialect.Quote(table)), [], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The table an entity is mapped to, as the catalogue names it.</summary>
    internal string TableOf(Type entityType) => _model.For(entityType).TableName;

    /// <summary>
    ///     The tables of the schema in use, read from the engine's catalogue through the dialect's own query (the one the
    ///     drift check reads). Compared ignoring case, as MySQL on a case-insensitive file system names them.
    /// </summary>
    internal async Task<IReadOnlySet<string>> ExistingTablesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (_dialect.IntrospectColumnsSql is null)
        {
            throw new NotSupportedException(
                $"{_dialect.GetType().Name} cannot read its catalogue (SqlDialect.IntrospectColumnsSql), so a baseline migration " +
                "cannot tell whether its tables exist.");
        }

        return (await CatalogAsync(connection, null, cancellationToken).ConfigureAwait(false))!.Tables;
    }

    /// <summary>
    ///     The schema's tables and their columns as the catalogue holds them now, inside the migration's transaction (so a
    ///     step sees what the steps before it did). <c>null</c> when the dialect cannot read its catalogue, and a step then
    ///     runs as it is declared. Names compare ignoring case, as MySQL on a case-insensitive file system gives them.
    /// </summary>
    private async Task<SchemaCatalog?> CatalogAsync(DbConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (_dialect.IntrospectColumnsSql is not { } sql)
        {
            return null;
        }

        await using var command = RelationalMigrationOptions.CreateCommand(_options, connection, transaction, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var columns = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var table = reader.GetString(0);
            if (!columns.TryGetValue(table, out var names))
            {
                columns[table] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            names.Add(reader.GetString(1));
        }

        return new SchemaCatalog(columns);
    }

    /// <summary>The tables of the schema in use, and each one's columns.</summary>
    private sealed class SchemaCatalog(Dictionary<string, HashSet<string>> columns)
    {
        public IReadOnlySet<string> Tables { get; } = new HashSet<string>(columns.Keys, StringComparer.OrdinalIgnoreCase);

        public bool HasTable(string table) => columns.ContainsKey(table);

        public bool Has(string table, string column) => columns.TryGetValue(table, out var names) && names.Contains(column);
    }

    private string CreateTable(RelationalEntityConfiguration configuration, IEnumerable<string> foreignKeys)
    {
        var columns = configuration.Columns.Select(column =>
        {
            var declaration = $"{_dialect.Quote(column.Name)} {_dialect.ColumnSqlType(column)}";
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

        // The model's own checks, named, their predicates rendered as a filtered index's are (values inlined).
        foreach (var check in configuration.Checks)
        {
            body += $", CONSTRAINT {_dialect.Quote(check.Name)} CHECK (" +
                    SqlFilterRenderer.RenderInlined(_dialect, configuration, FilterInterpreter.Interpret(check.Predicate)) + ")";
        }

        body += string.Concat(foreignKeys.Select(foreignKey => ", " + foreignKey));

        return _dialect.CreateTableSql(_dialect.Quote(configuration.TableName), body);
    }

    /// <summary>
    ///     What follows an added column's type: how the store fills it when it is store-generated, <c>NOT NULL</c> with
    ///     the value existing rows take when it is required, and its CHECK.
    /// </summary>
    private string Constraints(RelationalEntityConfiguration configuration, RelationalColumn column) =>
        (column.IsStoreGenerated ? _dialect.StoreGeneratedDdl(configuration.TableName, column)
            : column.IsRequired ? " NOT NULL DEFAULT " +
                                  _dialect.DefaultSql(column, _dialect.Literal(_dialect.BindValue(column.Store(column.DefaultValue))))
            : string.Empty)
        + (_dialect.CheckConstraintSql(_dialect.Quote(column.Name), column) is { } check ? " " + check : string.Empty);

    /// <summary>Creates what the store-generated columns need before their table (a sequence object).</summary>
    private async Task EnsurePrerequisitesAsync(DbConnection connection, DbTransaction? transaction,
        RelationalEntityConfiguration configuration,
        IEnumerable<RelationalColumn> columns, CancellationToken cancellationToken)
    {
        foreach (var column in columns.Where(column => column.IsStoreGenerated))
        {
            foreach (var sql in _dialect.StoreGeneratedPrerequisiteSql(configuration.TableName, column))
            {
                await ExecuteAsync(connection, transaction, sql, [], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Creates the native enum types <paramref name="columns" /> use, before the DDL that uses them, and has
    ///     the driver read the types again so the rows written next can carry them.
    /// </summary>
    private async Task EnsureEnumTypesAsync(DbConnection connection, DbTransaction? transaction, IEnumerable<RelationalColumn> columns,
        CancellationToken cancellationToken)
    {
        var created = false;
        foreach (var native in columns.Where(column => column.Converter is null)
                     .Select(column => RelationalNativeEnum.EnumOf(column.StoredType)).OfType<Type>().Distinct()
                     .Select(_dialect.NativeEnumOf).OfType<RelationalNativeEnum>())
        {
            if (_dialect.CreateEnumTypeSql(native) is { } sql)
            {
                await ExecuteAsync(connection, transaction, sql, [], cancellationToken).ConfigureAwait(false);
                created = true;
            }
        }

        if (created)
        {
            await _dialect.ReloadTypesAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The index a step declares: its table, its name, and the statement creating it on the table it is given, quoted.</summary>
    private (string Table, string Name, Func<string, string> Sql) CreateIndex(EnsureIndexOperation operation)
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

        var filter = Filled(operation, configuration, keys.Select(key => key.Column), FilterFragment(configuration, operation.Filter));

        return (configuration.TableName, name, quotedTable => _dialect.CreateIndexSql(_dialect.Quote(name), quotedTable, list,
            operation.Unique, operation.Method, filter));
    }

    /// <summary>
    ///     The index's predicate, held to the rows whose key is not null when it is unique and the store would keep one
    ///     null alone (<see cref="SqlDialect.UniqueIndexesHoldOneNull" />).
    /// </summary>
    private string? Filled(EnsureIndexOperation operation, RelationalEntityConfiguration configuration,
        IEnumerable<RelationalColumn> keys, string? filter)
    {
        if (!operation.Unique || !_dialect.UniqueIndexesHoldOneNull)
        {
            return filter;
        }

        var filled = keys
            .Where(column => !column.IsRequired && !column.IsStoreGenerated && !configuration.Keys.Contains(column)
                             && (!column.StoredType.IsValueType || Nullable.GetUnderlyingType(column.StoredType) is not null))
            .Select(column => $"{_dialect.Quote(column.Name)} IS NOT NULL")
            .Where(condition => filter?.Contains(condition, StringComparison.Ordinal) != true);
        var conditions = (filter is null ? [] : new[] { filter }).Concat(filled).ToList();
        return conditions.Count == 0 ? null : string.Join(" AND ", conditions);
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
            parameters.Add(_dialect.BindValue(_dialect.Written(column, column.Store(assignment.Value))));
            return $"{_dialect.Quote(column.Name)} = @p{parameters.Count - 1}";
        }));

        var where = SqlFilterRenderer.Render(_dialect, configuration, FilterInterpreter.Interpret(operation.Predicate), parameters);
        return ($"UPDATE {_dialect.Quote(configuration.TableName)} SET {set} WHERE {where}", parameters);
    }

    /// <summary>Whether the migrations create the column <c>NOT NULL</c>, a key's by the store's own rule.</summary>
    private static bool IsNotNull(RelationalEntityConfiguration configuration, RelationalColumn column) =>
        column.IsRequired || column.IsStoreGenerated || configuration.Keys.Contains(column);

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
    private async Task ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql,
        IReadOnlyList<object?> parameters, CancellationToken cancellationToken)
    {
        await using var command = RelationalMigrationOptions.CreateCommand(_options, connection, transaction, sql);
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
    /// <summary>Initializes the history.</summary>
    public RelationalMigrationHistory(DbDataSource dataSource, SqlDialect dialect)
        : this(dataSource, dialect, null)
    {
    }

    /// <summary>Initializes the history, whose commands, and the runner's for its lock, take the migrations' timeout.</summary>
    /// <param name="dataSource">The data source its connections come from.</param>
    /// <param name="dialect">The engine's dialect.</param>
    /// <param name="options">How long a migration's command may take, or <c>null</c> for the default.</param>
    public RelationalMigrationHistory(DbDataSource dataSource, SqlDialect dialect, RelationalMigrationOptions? options)
    {
        DataSource = dataSource;
        Dialect = dialect;
        Options = options;
    }

    /// <summary>The data source the history, and the runner that uses it, open their connections from.</summary>
    internal DbDataSource DataSource { get; }

    /// <summary>The engine's dialect.</summary>
    internal SqlDialect Dialect { get; }

    /// <summary>How long the commands of a run may take, or <c>null</c> for the default.</summary>
    internal RelationalMigrationOptions? Options { get; }

    private string Table => Dialect.Quote("_migrations");

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureCreatedAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates the history's table on an open connection, when it does not exist.</summary>
    internal async Task EnsureCreatedAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = RelationalMigrationOptions.CreateCommand(Options, connection, null, Dialect.CreateTableSql(Table,
            $"{Dialect.Quote("id")} {Dialect.SqlType(typeof(string))} PRIMARY KEY, " +
            $"{Dialect.Quote("title")} {Dialect.SqlType(typeof(string))}, " +
            $"{Dialect.Quote("date")} {Dialect.SqlType(typeof(DateTime))}, " +
            $"{Dialect.Quote("applied_at")} {Dialect.SqlType(typeof(DateTime))}"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> GetAppliedIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetAppliedIdsAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (DbException missing) when (Dialect.IsMissingTable(missing))
        {
            return [];
        }
    }

    /// <summary>Reads the applied migrations' ids on an open connection.</summary>
    internal async Task<IReadOnlyCollection<string>> GetAppliedIdsAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = RelationalMigrationOptions.CreateCommand(Options, connection, null,
            $"SELECT {Dialect.Quote("id")} FROM {Table}");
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
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await RecordAsync(migration, connection, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records a migration on an open connection, inside <paramref name="transaction" /> when one is given.</summary>
    internal async Task RecordAsync(AppliedMigration migration, DbConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = RelationalMigrationOptions.CreateCommand(Options, connection, transaction,
            $"INSERT INTO {Table} VALUES (@p0, @p1, @p2, @p3)");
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
/// <remarks>
///     With the relational executor and history (what <c>AddRelationalMigrations</c> registers), a run holds the
///     engine's named lock from before it reads the history until its last migration is recorded, so runners started
///     together apply each migration once; applies each migration and records it in one transaction where the engine
///     runs DDL in one (<see cref="SqlDialect.TransactionalDdl" />); and adopts a schema that already holds a pending
///     baseline (<see cref="MigrationAttribute.Baseline" />) by recording it without running it. With other
///     implementations it applies and records each migration through them, as they do, and refuses a pending baseline,
///     which only the relational ones can adopt.
/// </remarks>
public sealed class RelationalMigrationRunner : IMigrationRunner
{
    /// <summary>The named lock a run holds: every runner over the database takes the same one.</summary>
    internal const string LockName = "eQuantic.Core.Data.Migrations";

    /// <summary>How long one attempt at the lock may wait on the server, or how long to wait before polling again.</summary>
    private static readonly TimeSpan LockSlice = TimeSpan.FromMilliseconds(500);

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
    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        _executor is RelationalMigrationExecutor executor && _history is RelationalMigrationHistory history
            ? RunGuardedAsync(executor, history, cancellationToken)
            : RunThroughAsync(cancellationToken);

    /// <summary>A run on one connection: the lock, a transaction per migration, and the baselines adopted.</summary>
    private async Task<int> RunGuardedAsync(RelationalMigrationExecutor executor, RelationalMigrationHistory history,
        CancellationToken cancellationToken)
    {
        var dialect = history.Dialect;
        await using var connection = await history.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var locked = await LockAsync(connection, history, cancellationToken).ConfigureAwait(false);
        try
        {
            // Under the lock: the table is created once, and the history read is the one the last runner left.
            await history.EnsureCreatedAsync(connection, cancellationToken).ConfigureAwait(false);

            var pending = Data.Migration.MigrationDiscovery.Pending(_assemblies, _source);
            if (pending.Count == 0)
            {
                return 0;
            }

            var applied = new HashSet<string>(await history.GetAppliedIdsAsync(connection, cancellationToken).ConfigureAwait(false));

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
                MigrationBaseline.Check(attribute, builder.Operations);
                var adopted = attribute.Baseline
                              && await AdoptsAsync(connection, executor, attribute, builder.Operations, cancellationToken)
                                  .ConfigureAwait(false);

                // Not cancelled once begun: a migration that started commits or rolls back as a whole.
                var transaction = dialect.TransactionalDdl
                    ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
                    : null;
                try
                {
                    if (!adopted)
                    {
                        await executor.ApplyAsync(builder.Operations, connection, transaction, cancellationToken).ConfigureAwait(false);
                    }

                    await history.RecordAsync(new AppliedMigration(attribute.Id, attribute.Title, attribute.Date, DateTime.UtcNow),
                        connection, transaction, cancellationToken).ConfigureAwait(false);
                    if (transaction is not null)
                    {
                        if (dialect.DeferredChecksSql is { } checks)
                        {
                            await using var command = RelationalMigrationOptions.CreateCommand(history.Options, connection, transaction, checks);
                            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        }

                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await transaction.EndAsync().ConfigureAwait(false);
                }

                count++;
            }

            return count;
        }
        finally
        {
            if (locked)
            {
                await UnlockAsync(connection, history).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A run through executor and history that are not the relational ones: each as they do it.</summary>
    private async Task<int> RunThroughAsync(CancellationToken cancellationToken)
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
            MigrationBaseline.Check(attribute, builder.Operations);
            if (attribute.Baseline)
            {
                throw new InvalidOperationException(
                    $"The baseline migration '{attribute.Id}' is adopted by the relational executor and history " +
                    "(what AddRelationalMigrations registers), which this runner was not given: it would run against a schema " +
                    "that may already hold it.");
            }

            await _executor.ApplyAsync(builder.Operations, cancellationToken).ConfigureAwait(false);
            await _history
                .RecordAsync(new AppliedMigration(attribute.Id, attribute.Title, attribute.Date, DateTime.UtcNow), cancellationToken)
                .ConfigureAwait(false);

            count++;
        }

        return count;
    }

    /// <summary>
    ///     Whether a pending baseline is adopted: every table it ensures exists (it is recorded without running), none
    ///     does (it runs), or only some do (refused, naming them).
    /// </summary>
    private static async Task<bool> AdoptsAsync(DbConnection connection, RelationalMigrationExecutor executor,
        MigrationAttribute attribute, IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken)
    {
        // Every table the baseline touches, an index's included: a baseline of indexes alone is adopted when their
        // tables exist, rather than run against them.
        var tables = operations
            .Select(operation => executor.TableOf(operation.EntityType))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tables.Count == 0)
        {
            return false;
        }

        var existing = await executor.ExistingTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        var found = tables.Where(existing.Contains).ToList();
        if (found.Count == tables.Count)
        {
            return true;
        }

        if (found.Count == 0)
        {
            return false;
        }

        throw new InvalidOperationException(
            $"The baseline migration '{attribute.Id}' finds only part of its schema: {string.Join(", ", found)} " +
            $"{(found.Count == 1 ? "exists" : "exist")}, and {string.Join(", ", tables.Except(found))} " +
            $"{(tables.Count - found.Count == 1 ? "does" : "do")} not. A baseline is adopted when all of its tables exist, " +
            "and applied when none does: bring the database to one of the two, or move what is missing to a migration after it.");
    }

    /// <summary>
    ///     Takes the run's named lock for the connection's session, waiting for another run to release it. <c>false</c>
    ///     when the dialect has no named locks (the run then goes unguarded, as it always did there). The migrations'
    ///     timeout is for the server to answer each attempt; the wait for the other run has none, since it lasts as long as
    ///     that run's migrations do.
    /// </summary>
    private static async Task<bool> LockAsync(DbConnection connection, RelationalMigrationHistory history,
        CancellationToken cancellationToken)
    {
        if (history.Dialect.NamedLocks is not { } mechanism)
        {
            return false;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var answer = await ScalarAsync(connection, history,
                mechanism.Acquire(LockName, inTransaction: false, mechanism.WaitsOnServer ? LockSlice : TimeSpan.Zero),
                cancellationToken).ConfigureAwait(false);
            if (mechanism.Acquired(answer, LockName))
            {
                return true;
            }

            // An attempt that did not wait out its slice on the server (one that polls, or MySQL's GET_LOCK, which
            // waits whole seconds and so not at all for half of one) waits the rest here, rather than ask again at once.
            var rest = LockSlice - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (rest > TimeSpan.Zero)
            {
                await Task.Delay(rest, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Releases the run's lock. A failure is not reported over the run's own outcome: it means the session is gone,
    ///     and the server released the lock with it. A driver says so with an exception of its own, or, on a connection the
    ///     step that failed already lost, with an <see cref="InvalidOperationException" />.
    /// </summary>
    private static async Task UnlockAsync(DbConnection connection, RelationalMigrationHistory history)
    {
        try
        {
            await ScalarAsync(connection, history, history.Dialect.NamedLocks!.Release(LockName, inTransaction: false),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception lost) when (lost is DbException or InvalidOperationException)
        {
        }
    }

    private static async Task<object?> ScalarAsync(DbConnection connection, RelationalMigrationHistory history,
        SqlLockStatement statement, CancellationToken cancellationToken)
    {
        var dialect = history.Dialect;
        await using var command = RelationalMigrationOptions.CreateCommand(history.Options, connection, null, statement.Sql);
        for (var index = 0; index < statement.Parameters.Count; index++)
        {
            var value = dialect.BindValue(statement.Parameters[index]);
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + index;
            parameter.Value = value ?? DBNull.Value;
            dialect.ConfigureParameter(parameter, value);
            command.Parameters.Add(parameter);
        }

        var answer = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return answer is DBNull ? null : answer;
    }
}
