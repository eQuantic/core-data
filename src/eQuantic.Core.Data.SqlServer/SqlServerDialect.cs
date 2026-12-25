using eQuantic.Core.Data.Relational;

namespace eQuantic.Core.Data.SqlServer;

/// <summary>
///     SQL Server's SQL flavour: snake_case naming, <c>[bracketed]</c> identifiers, <c>OFFSET/FETCH</c> paging
///     (which demands an ORDER BY — the engine adds a deterministic key order when the query has none),
///     <c>IDENTITY</c> keys read back with <c>OUTPUT INSERTED</c>, and <c>(1=0)</c> for the empty-IN literal.
///     Array columns do not exist: a list of scalars is stored as a JSON array in checked text, and a test of what it
///     holds reads it with <c>OPENJSON</c> (compatibility level 130 or later). Row-wise tuple comparisons do not exist
///     either; those clauses degrade to the gated client-side residual.
/// </summary>
public class SqlServerDialect : SqlDialect
{
    /// <summary>Initializes the dialect (T-SQL date parts instead of <c>EXTRACT</c>).</summary>
    public SqlServerDialect() =>
        Functions
            .Map("Year", (column, _) => $"YEAR({column})")
            .Map("Month", (column, _) => $"MONTH({column})")
            .Map("Day", (column, _) => $"DAY({column})");

    /// <inheritdoc />
    public override int MaxIdentifierLength => 128;

    /// <inheritdoc />
    public override string System => "mssql";

    /// <inheritdoc />
    public override bool TransactionalDdl => true;

    /// <inheritdoc />
    public override SqlNamedLocks NamedLocks => SqlServerNamedLocks.Instance;

    /// <inheritdoc />
    public override string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    /// <inheritdoc />
    public override string GeneratedKeyDdl => "IDENTITY(1,1)";

    /// <inheritdoc />
    /// <remarks>
    ///     <c>sys.columns</c> rather than <c>information_schema</c>, and the type composed here rather than
    ///     afterwards: only this query knows that <c>max_length</c> counts bytes, so an <c>nvarchar(450)</c>
    ///     reports 900, and that -1 is how <c>max</c> is stored.
    /// </remarks>
    public override string? IntrospectColumnsSql =>
        """
        SELECT t.name, c.name,
               ty.name + CASE
                   WHEN ty.name IN ('nvarchar', 'nchar')
                       THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length / 2 AS varchar(11))) + ')'
                   WHEN ty.name IN ('varchar', 'char', 'varbinary', 'binary')
                       THEN '(' + IIF(c.max_length = -1, 'max', CAST(c.max_length AS varchar(11))) + ')'
                   WHEN ty.name IN ('decimal', 'numeric')
                       THEN '(' + CAST(c.precision AS varchar(11)) + ',' + CAST(c.scale AS varchar(11)) + ')'
                   WHEN ty.name IN ('datetime2', 'datetimeoffset', 'time')
                       THEN '(' + CAST(c.scale AS varchar(11)) + ')'
                   ELSE '' END,
               c.is_nullable, c.collation_name
        FROM sys.columns c
        JOIN sys.tables t ON t.object_id = c.object_id
        JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE s.name = SCHEMA_NAME()
        """;

    /// <inheritdoc />
    public override bool RequiresOrderByForLimit => true;

    /// <inheritdoc />
    public override string FalseLiteral => "(1=0)";

    /// <inheritdoc />
    /// <remarks>SQL Server's <c>LIKE</c> also reads <c>[</c> as the start of a character class.</remarks>
    public override string LikeWildcards => "%_[";

    /// <inheritdoc />
    public override string LimitClause(string limitParameter, string? offsetParameter) =>
        $"OFFSET {offsetParameter ?? "0"} ROWS FETCH NEXT {limitParameter} ROWS ONLY";

    /// <inheritdoc />
    /// <remarks><c>OFFSET … ROWS</c> without <c>FETCH</c>: every row after the offset, under the ORDER BY it requires.</remarks>
    public override string OffsetClause(string offsetParameter) => $"OFFSET {offsetParameter} ROWS";

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, string? returningKey) =>
        returningKey is null
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : $"INSERT INTO {quotedTable} ({columns}) OUTPUT INSERTED.{returningKey} VALUES ({values})";

    /// <inheritdoc />
    public override bool ReadsBackInsertedValues => true;

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, IReadOnlyList<string> returning,
        string? keyPredicate = null) =>
        returning.Count == 0
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : $"INSERT INTO {quotedTable} ({columns}) OUTPUT {string.Join(", ", returning.Select(column => "INSERTED." + column))} VALUES ({values})";

    /// <inheritdoc />
    public override string AlterColumnType(string quotedTable, string quotedColumn, string sqlType) =>
        $"ALTER TABLE {quotedTable} ALTER COLUMN {quotedColumn} {sqlType}";

    /// <inheritdoc />
    public override string AlterColumnType(string quotedTable, string quotedColumn, string sqlType, bool required) =>
        AlterColumnType(quotedTable, quotedColumn, sqlType) + (required ? " NOT NULL" : " NULL");

    /// <inheritdoc />
    /// <remarks>
    ///     Windows collations of version 100, which every supported release has, sorting by the rules most languages of
    ///     Western Europe share.
    /// </remarks>
    public override string? Collation(eQuantic.Core.Data.Modeling.TextComparison comparison) => comparison switch
    {
        eQuantic.Core.Data.Modeling.TextComparison.CaseSensitive => "Latin1_General_100_CS_AS_KS_WS_SC",
        eQuantic.Core.Data.Modeling.TextComparison.Ordinal => "Latin1_General_100_BIN2",
        _ => null,
    };

    /// <inheritdoc />
    /// <remarks>
    ///     Errors 2627 (a primary key or unique constraint) and 2601 (a unique index); the name is read from the
    ///     message, the only place SQL Server gives it.
    /// </remarks>
    public override eQuantic.Core.Data.Repository.DuplicateKeyException? DuplicateKey(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is Microsoft.Data.SqlClient.SqlException sql
                && sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().FirstOrDefault(error => error.Number is 2627 or 2601) is { } error)
            {
                return new eQuantic.Core.Data.Repository.DuplicateKeyException(ConstraintName(error.Number, error.Message), exception);
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>Error 208 (<c>Invalid object name</c>); a table the account may not read is 229.</remarks>
    public override bool IsMissingTable(Exception exception) =>
        exception is Microsoft.Data.SqlClient.SqlException { Number: 208 };

    /// <summary>
    ///     The name in <c>Violation of UNIQUE KEY constraint 'name'.</c> (2627) or <c>… with unique index 'name'.</c> (2601).
    /// </summary>
    private static string? ConstraintName(int number, string message)
    {
        var marker = number == 2601 ? "unique index '" : "constraint '";
        var start = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = message.IndexOf('\'', start);
        return end > start ? message[start..end] : null;
    }

    /// <inheritdoc />
    public override bool IsDeadlock(Exception exception) =>
        exception is Microsoft.Data.SqlClient.SqlException sql && sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(error => error.Number is 1205 or 1222);

    /// <inheritdoc />
    /// <remarks>SQL Server binds at most 2100 parameters per request.</remarks>
    public override int MaxParameters => 2000;

    /// <inheritdoc />
    /// <remarks>
    ///     <c>MERGE … WITH (HOLDLOCK) … OUTPUT INSERTED</c>: <c>HOLDLOCK</c> keeps the range the target falls in locked
    ///     from the match to the insert, so two merges of one target cannot both insert it — without it <c>MERGE</c> is
    ///     not race-free. The source names its columns apart from the table's, so the conflict filter's columns are the
    ///     target's.
    /// </remarks>
    public override bool UpsertsInOneStatement => true;

    /// <inheritdoc />
    public override string UpsertExistingRow(string quotedTable) => "[target]";

    /// <inheritdoc />
    public override string UpsertSql(string quotedTable, IReadOnlyList<string> insertColumns, IReadOnlyList<string> insertValues,
        IReadOnlyList<string> targetColumns, IReadOnlyList<string> targetValues, string? conflictFilter,
        IReadOnlyList<string> assignments, IReadOnlyList<string> returning)
    {
        var sources = targetColumns.Select((_, index) => $"[__eq_on{index}]").ToList();
        var on = string.Join(" AND ", targetColumns.Select((column, index) => $"[target].{column} = [source].{sources[index]}"));
        return $"MERGE INTO {quotedTable} WITH (HOLDLOCK) AS [target] " +
               $"USING (VALUES ({string.Join(", ", targetValues)})) AS [source] ({string.Join(", ", sources)}) " +
               $"ON {on}" + (conflictFilter is null ? string.Empty : $" AND {conflictFilter}") +
               $" WHEN MATCHED THEN UPDATE SET {string.Join(", ", assignments)}" +
               $" WHEN NOT MATCHED THEN INSERT ({string.Join(", ", insertColumns)}) VALUES ({string.Join(", ", insertValues)})" +
               $" OUTPUT {string.Join(", ", returning.Select(column => "INSERTED." + column))};";
    }

    /// <inheritdoc />
    /// <remarks>
    ///     One insert per row, each in <c>TRY…CATCH</c> that swallows only errors 2627 and 2601: a duplicate key
    ///     ends its own statement and leaves the transaction committable, so the batch carries on and counts the rows
    ///     it inserted. Any other error is thrown again.
    /// </remarks>
    public override string? InsertSkippingDuplicatesSql(string quotedTable, string columns, IReadOnlyList<string> rows) =>
        "DECLARE @inserted int = 0; " +
        string.Concat(rows.Select(row =>
            $"BEGIN TRY INSERT INTO {quotedTable} ({columns}) VALUES {row}; SET @inserted += 1; END TRY " +
            "BEGIN CATCH IF ERROR_NUMBER() NOT IN (2601, 2627) THROW; END CATCH; ")) +
        "SELECT @inserted;";

    /// <inheritdoc />
    public override string? UpdateReturningSql(string quotedTable, string set, string where, IReadOnlyList<string> returning) =>
        $"UPDATE {quotedTable} SET {set} OUTPUT {string.Join(", ", returning.Select(column => "INSERTED." + column))} WHERE {where}";

    /// <inheritdoc />
    /// <remarks>
    ///     SQL Server has no <c>RENAME</c> statement; it calls <c>sp_rename</c>, whose second argument is the new
    ///     name alone — schema-qualifying or bracketing it renames the table to something containing brackets.
    /// </remarks>
    public override string RenameTableSql(string quotedTable, string target) =>
        $"EXEC sp_rename '{quotedTable}', '{target}'";

    /// <inheritdoc />
    /// <remarks>SQL Server has no <c>RESTRICT</c>: its <c>NO ACTION</c> refuses the delete the same way.</remarks>
    protected override string OnDeleteSql(OnDelete onDelete) =>
        onDelete == OnDelete.Restrict ? "NO ACTION" : base.OnDeleteSql(onDelete);

    /// <inheritdoc />
    /// <remarks>SQL Server renames a column with <c>sp_rename</c> too, naming it as <c>table.column</c>.</remarks>
    public override string RenameColumnSql(string quotedTable, string column, string target) =>
        $"EXEC sp_rename '{quotedTable}.{Quote(column)}', '{target}', 'COLUMN'";

    /// <inheritdoc />
    /// <remarks>
    ///     The statement runs through <c>EXEC</c>: SQL Server refuses <c>NEXT VALUE FOR</c> (a store-generated
    ///     column's sequence default) in a <c>CREATE TABLE</c> that sits directly under an <c>IF</c>.
    /// </remarks>
    public override string CreateTableSql(string quotedTable, string columnsDdl) =>
        $"IF OBJECT_ID(N'{quotedTable}', 'U') IS NULL EXEC(N'{$"CREATE TABLE {quotedTable} ({columnsDdl})".Replace("'", "''")}')";

    /// <inheritdoc />
    public override string CreateIndexSql(string quotedName, string quotedTable, string columns, bool unique,
        eQuantic.Core.Data.Migration.IndexMethod method, string? filter)
    {
        if (method != eQuantic.Core.Data.Migration.IndexMethod.Default)
        {
            throw new NotSupportedException(
                $"SQL Server has no '{method}' index structure; use a default index, or the store's native tooling via Run(...).");
        }

        // SQL Server has no CREATE INDEX IF NOT EXISTS; the migration history guards re-runs.
        return $"CREATE {(unique ? "UNIQUE " : string.Empty)}INDEX {quotedName} ON {quotedTable} ({columns})"
               + (filter is not null ? $" WHERE {filter}" : string.Empty);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     SQL Server booleans are <c>bit</c>: literals inline as <c>1</c>/<c>0</c>. Text inlines as Unicode
    ///     (<c>N'…'</c>), as a bound value travels: a plain literal would pass through the database's code page.
    /// </remarks>
    public override string Literal(object? value) => value switch
    {
        bool flag => flag ? "1" : "0",
        string text => TextLiteral(text),
        _ => base.Literal(value),
    };

    /// <summary>The sized text type — <c>nvarchar(n)</c> on SQL Server.</summary>
    /// <param name="length">The maximum length.</param>
    /// <remarks><c>nvarchar(n)</c> takes 4000 characters at most.</remarks>
    protected override string SizedTextType(int length) => length > 4000 ? "nvarchar(max)" : $"nvarchar({length})";

    /// <inheritdoc />
    /// <remarks><c>varbinary(n)</c> takes 8000 bytes at most.</remarks>
    protected override string SizedBinaryType(int length) => length > 8000 ? "varbinary(max)" : $"varbinary({length})";

    /// <inheritdoc />
    public override bool UniqueIndexesHoldOneNull => true;

    /// <inheritdoc />
    public override bool SupportsBulkInsert => true;

    /// <inheritdoc />
    /// <remarks>
    ///     <c>SqlBulkCopy</c> — the bulk-load API of the SQL Server client, streaming rows to the server without
    ///     a statement per row. Column mappings are explicit (ordinal to name), so the row order the engine
    ///     produces is authoritative regardless of the table's physical column order.
    /// </remarks>
    public override async Task<long> BulkInsertAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction, string quotedTable,
        IReadOnlyList<RelationalColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken)
    {
        using var bulk = new Microsoft.Data.SqlClient.SqlBulkCopy(
            (Microsoft.Data.SqlClient.SqlConnection)connection,
            Microsoft.Data.SqlClient.SqlBulkCopyOptions.Default,
            (Microsoft.Data.SqlClient.SqlTransaction?)transaction)
        {
            DestinationTableName = quotedTable,
        };

        var table = new System.Data.DataTable();
        for (var index = 0; index < columns.Count; index++)
        {
            table.Columns.Add(columns[index].Name, BoundType(columns[index]));
            bulk.ColumnMappings.Add(index, columns[index].Name);
        }

        foreach (var row in rows)
        {
            table.Rows.Add(row.Select(value => value ?? DBNull.Value).ToArray());
        }

        await bulk.WriteToServerAsync(table, cancellationToken).ConfigureAwait(false);
        return rows.Count;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     <c>datetime2(p)</c> holds a wall time with no zone, so a date declared with its zone is the same column,
    ///     holding UTC. No precision is the store's own: seven digits.
    /// </remarks>
    public override string DateSqlType(bool withoutZone, int precision) =>
        precision >= 0 ? $"datetime2({precision})" : "datetime2";

    /// <inheritdoc />
    /// <remarks>
    ///     A time type without its scale is the store's default of seven digits, which the catalogue reports:
    ///     <c>datetime2</c> and <c>datetime2(7)</c> are one type.
    /// </remarks>
    public override string NormalizeStoredType(string storedType)
    {
        var normalized = base.NormalizeStoredType(storedType);
        return normalized is "datetime2" or "datetimeoffset" or "time" ? normalized + "(7)" : normalized;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Decimal arithmetic has 38 digits to share, and what the operands claim before the point the quotient loses after
    ///     it: a whole number becomes a decimal with room for its twenty digits and no more.
    /// </remarks>
    internal override string Widened(string value, Type from, Type to) =>
        to == typeof(decimal) ? $"CAST({value} AS decimal(20, 0))" : base.Widened(value, from, to);

    /// <inheritdoc />
    public override string SqlType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying.IsEnum)
        {
            return NativeEnumOf(underlying) is { } native ? EnumSqlType(native) : "int";
        }

        // SQL Server keeps JSON as text, held to being JSON by an ISJSON check (CheckConstraintSql).
        if (IsDocumentColumn(underlying))
        {
            return "nvarchar(max)";
        }

        return underlying switch
        {
            // nvarchar(450) keeps strings within the index key-size limit.
            _ when underlying == typeof(string) => "nvarchar(450)",
            _ when underlying == typeof(Guid) => "uniqueidentifier",
            _ when underlying == typeof(bool) => "bit",
            _ when underlying == typeof(byte) => "tinyint",
            _ when underlying == typeof(short) => "smallint",
            _ when underlying == typeof(int) => "int",
            _ when underlying == typeof(long) => "bigint",
            _ when underlying == typeof(float) => "real",
            _ when underlying == typeof(double) => "float",
            _ when underlying == typeof(decimal) => "decimal(18,6)",
            _ when underlying == typeof(DateTime) => "datetime2",
            _ when underlying == typeof(DateTimeOffset) => "datetimeoffset",
            _ when underlying == typeof(TimeSpan) => "time",
            _ when underlying == typeof(byte[]) => "varbinary(max)",
            _ => throw new NotSupportedException($"No SQL Server type mapping for '{underlying.Name}'."),
        };
    }

    /// <inheritdoc />
    public override object? BindValue(object? value) => value switch
    {
        Enum enumValue when NativeEnumOf(enumValue.GetType()) is null => Convert.ToInt32(enumValue),
        _ => base.BindValue(value),
    };

    /// <inheritdoc />
    /// <remarks>
    ///     SqlClient sends an untyped null as <c>nvarchar</c>, which SQL Server converts to every type but
    ///     <c>varbinary</c>.
    /// </remarks>
    public override object? NullValue(Type storedType) =>
        // Boxed on purpose: SqlBinary converts from byte[], so a bare null in the other branch would become one as well.
        storedType == typeof(byte[]) ? (object)global::System.Data.SqlTypes.SqlBinary.Null : null;

    /// <inheritdoc />
    public override bool StoresListsAsJson => true;

    /// <inheritdoc />
    /// <remarks><c>OPENJSON</c> gives each element's own text, so the element looked for is bound as its text too.</remarks>
    public override string ListItem(string json)
    {
        using var document = global::System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.ValueKind == global::System.Text.Json.JsonValueKind.String
            ? document.RootElement.GetString()!
            : document.RootElement.GetRawText();
    }

    /// <inheritdoc />
    /// <remarks>
    ///     A binary collation compares the text exactly, by case, whatever the database's; the lengths are compared as well
    ///     because <c>=</c> ignores trailing spaces under every collation. A null list, like a null element looked for,
    ///     answers NULL, which <c>EXISTS</c> alone would turn into false, and its negation into a match.
    /// </remarks>
    public override string CollectionContains(string column, string parameter, bool key) =>
        key
            ? base.CollectionContains(column, parameter, key)
            : $"1 = CASE WHEN {column} IS NULL OR {parameter} IS NULL THEN NULL " +
              $"WHEN EXISTS (SELECT 1 FROM OPENJSON({column}) AS [eqcd_item] " +
              $"WHERE [eqcd_item].[value] = {parameter} COLLATE Latin1_General_100_BIN2 " +
              $"AND DATALENGTH([eqcd_item].[value]) = DATALENGTH({parameter})) THEN 1 ELSE 0 END";

    /// <inheritdoc />
    public override string TextLiteral(string text) => "N'" + text.Replace("'", "''") + "'";

    /// <inheritdoc />
    /// <remarks>
    ///     SqlClient sends a <c>DateTime</c> as <c>datetime</c> unless told otherwise, and <c>datetime</c> keeps a
    ///     three-hundredth of a second: <c>.124</c> arrives as <c>.123</c>. Every date this dialect stores is a
    ///     <c>datetime2</c>, so a date binds as one, and keeps what it holds.
    /// </remarks>
    public override void ConfigureParameter(global::System.Data.Common.DbParameter parameter, object? value)
    {
        if (value is DateTime)
        {
            parameter.DbType = global::System.Data.DbType.DateTime2;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     An enum stored as its labels is held to them, and a JSON member's text to being JSON. A JSON member may
    ///     hold a scalar, which <c>ISJSON</c> accepts only with the <c>VALUE</c> type of SQL Server 2022; wrapped in
    ///     brackets, any JSON value is an array that every <c>ISJSON</c> since SQL Server 2016 accepts.
    /// </remarks>
    public override string? CheckConstraintSql(string quotedColumn, RelationalColumn column) =>
        base.CheckConstraintSql(quotedColumn, column)
        ?? ((column.IsJsonText || (column.Converter is null && IsDocumentColumn(column.StoredType)))
            ? $"CHECK (ISJSON(CONCAT(N'[', {quotedColumn}, N']')) = 1)"
            : null);

    /// <inheritdoc />
    public override string ClockSql(Type type) =>
        (Nullable.GetUnderlyingType(type) ?? type) == typeof(DateTimeOffset) ? "SYSDATETIMEOFFSET()" : "SYSUTCDATETIME()";

    /// <inheritdoc />
    /// <remarks>
    ///     A sequence object rather than an identity: a table holds one identity column, which a generated key
    ///     may already be.
    /// </remarks>
    public override string SequenceDdl(string table, RelationalColumn column) =>
        $"DEFAULT (NEXT VALUE FOR {Quote(SequenceName(table, column))})";

    /// <inheritdoc />
    public override IReadOnlyList<string> StoreGeneratedPrerequisiteSql(string table, RelationalColumn column) =>
        column.StoreDefaultSql is null && column.StoreValue == eQuantic.Core.Data.Modeling.StoreValue.Sequence
            ?
            [
                $"IF OBJECT_ID(N'{SequenceName(table, column).Replace("'", "''")}', N'SO') IS NULL " +
                $"CREATE SEQUENCE {Quote(SequenceName(table, column))} AS {SqlType(column.StoredType)} START WITH 1 INCREMENT BY 1",
            ]
            : [];

    private static string SequenceName(string table, RelationalColumn column) => $"{table}_{column.Name}_seq";

    /// <inheritdoc />
    /// <remarks>
    ///     SQL Server locks rows by table hint: <c>UPDLOCK</c> holds them for the transaction, <c>ROWLOCK</c> keeps the lock to
    ///     the rows, and <c>READPAST</c> leaves out the rows another transaction holds.
    /// </remarks>
    public override string RowLockTableHint(bool skipLocked) =>
        skipLocked ? " WITH (UPDLOCK, ROWLOCK, READPAST)" : " WITH (UPDLOCK, ROWLOCK)";

    /// <inheritdoc />
    /// <remarks>The lock is the table hint (<see cref="RowLockTableHint" />); nothing ends the statement.</remarks>
    public override string RowLockClause(bool skipLocked) => string.Empty;
}
