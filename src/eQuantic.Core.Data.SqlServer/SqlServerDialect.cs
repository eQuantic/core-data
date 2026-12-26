using System.Globalization;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Translation;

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
            .Ship("Year", (column, _) => $"YEAR({column})")
            .Ship("Month", (column, _) => $"MONTH({column})")
            .Ship("Day", (column, _) => $"DAY({column})");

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
    internal override bool MayHold(object? value) => value switch
    {
        double number => double.IsFinite(number),
        float number => !float.IsNaN(number),
        _ => true,
    };

    /// <summary>What stands for a float's infinity: past any float, multiplied by one or divided by one, and still a double when squared.</summary>
    private const double Infinite = 1E150;

    /// <inheritdoc />
    internal override object? Compared(object? value) =>
        value is float number && float.IsInfinity(number) ? Math.CopySign(Infinite, number) : base.Compared(value);

    /// <inheritdoc />
    internal override object? Computed(object value) => Compared(value);

    /// <inheritdoc />
    /// <remarks>
    ///     SQL Server booleans are <c>bit</c>: literals inline as <c>1</c>/<c>0</c>. Text inlines as Unicode
    ///     (<c>N'…'</c>), as a bound value travels: a plain literal would pass through the database's code page. A float is
    ///     cast: <c>1E-05</c> alone is a double.
    /// </remarks>
    public override string Literal(object? value) => value switch
    {
        float single => $"CAST({((double)single).ToString("E16", global::System.Globalization.CultureInfo.InvariantCulture)} AS real)",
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
    ///     Two floats are computed as floats, and one that was cast from a double as the double it is held as: a float past the
    ///     largest fails the statement, and the server has no infinity. <see cref="Infinite" /> stands for it.
    /// </remarks>
    internal override string InItsDigits(string value, Type type, bool casts, bool alone) =>
        !casts || (Nullable.GetUnderlyingType(type) ?? type) != typeof(float) ? value
        : value.Length <= (alone ? LongestWrittenAlone : LongestWrittenAgain) ? Single(value)
        // Written once, by its half: one past the largest float is past it still, and one past twice as much fails the statement.
        : alone ? $"(CAST(CAST({value} * 5E-1 AS real) AS float) * 2E0)"
        // The optimizer writes a subquery's value wherever its name is, but for one it aggregates.
        : $"(SELECT {Single("r.n")} FROM (SELECT MAX(q.m) AS n FROM (VALUES ({value})) AS q(m)) AS r)";

    /// <summary>How long a number is written again in a check, which takes no subquery.</summary>
    private const int LongestWrittenAlone = 8000;

    /// <inheritdoc />
    internal override bool AggregatesSubqueries => false;

    /// <summary>The float a double is. The server has the largest one end where its digits do, and C# halfway to the next.</summary>
    private static string Single(string number) =>
        $"ISNULL(CAST(TRY_CAST({number} AS real) AS float), SIGN({number}) * CASE WHEN ABS({number}) < 3.4028235677973366E38 THEN 3.4028234663852886E38 ELSE 1E150 END)";

    /// <inheritdoc />
    /// <remarks>
    ///     Decimal arithmetic has 38 digits to share, and what the operands claim before the point the quotient loses after
    ///     it: a whole number becomes a decimal with room for its twenty digits and no more.
    /// </remarks>
    internal override string Widened(string value, Type from, Type to) =>
        WidenedValue.Drops(from, to) && from != typeof(decimal) && from != typeof(decimal?)
            ? Single(value)
            : to == typeof(decimal) ? $"CAST({value} AS decimal(20, 0))" : base.Widened(value, from, to);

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
    internal override bool KeepsOffsets => true;

    /// <inheritdoc />
    internal override string Truncated(string value) => $"ROUND({value}, 0, 1)";

    /// <inheritdoc />
    internal override string Rounded(string number) => $"ROUND({number}, 0)";

    /// <inheritdoc />
    /// <remarks>By its bytes: <c>LEN</c> leaves the trailing spaces out.</remarks>
    internal override string TextLength(string text) => $"(DATALENGTH(CAST({text} AS nvarchar(max))) / 2)";

    /// <inheritdoc />
    /// <remarks>A comparison pads the shorter text, so one of spaces equals an empty one.</remarks>
    internal override string IsEmpty(string text) => $"({text} = N'' AND DATALENGTH({text}) = 0)";

    /// <inheritdoc />
    internal override string IsBlank(string text, Func<object?, string> bind) =>
        $"PATINDEX({bind($"%[^{WhiteSpace.All}]%")}, {text} COLLATE {ByCharacter}) = 0";

    /// <inheritdoc />
    internal override string WholeText(string value) => $"CAST({value} AS nvarchar(20))";

    /// <inheritdoc />
    internal override string Concatenated(IReadOnlyList<string> parts) => $"({string.Join(" + ", parts)})";

    /// <inheritdoc />
    internal override string HasPart(string text, TextMatch match, string part) => match == TextMatch.Contains
        ? $"(CHARINDEX({part}, {text}) > 0 OR DATALENGTH({part}) = 0)"
        : base.HasPart(text, match, part);

    /// <inheritdoc />
    /// <remarks>
    ///     <c>TRIM</c> takes off spaces alone, and one that takes others came with later versions: the first character that is
    ///     not white space is found instead, from either end. A replacement goes by the characters themselves, as C# does, and
    ///     its answer has the column's collation again.
    /// </remarks>
    internal override string Compute(SqlFunction call)
    {
        switch (call.Function)
        {
            case ValueFunction.Substring:
                return $"SUBSTRING({call[0]}, {FromOne(call)}, {(call.Count > 2 ? call[2] : "2147483647")})";
            case ValueFunction.Replace:
                return $"REPLACE({call[0]} COLLATE {ByCharacter}, {call[1]}, {(call.Argument(2) is ConstantValue { Value: null } ? "N''" : call[2])}) COLLATE {call.Collation ?? "DATABASE_DEFAULT"}";
            case ValueFunction.Trim:
                return TrimmedEnd(TrimmedStart(call[0]));
            case ValueFunction.TrimStart:
                return TrimmedStart(call[0]);
            case ValueFunction.TrimEnd:
                return TrimmedEnd(call[0]);
            case ValueFunction.Year:
                return Part("year");
            case ValueFunction.Month:
                return Part("month");
            case ValueFunction.Day:
                return Part("day");
            case ValueFunction.Hour:
                return Part("hour");
            case ValueFunction.Minute:
                return Part("minute");
            case ValueFunction.Second:
                return Part("second");
            case ValueFunction.DayOfYear:
                return Part("dayofyear");
            case ValueFunction.DayOfWeek:
                // Whatever day the session starts its week on.
                return $"(({Part("weekday")} + @@DATEFIRST - 1) % 7)";
            case ValueFunction.Date:
                return $"CAST(CAST({call[0]} AS date) AS datetime2)";
            case ValueFunction.AddMonths:
                return $"DATEADD(month, {call.Known(1)?.ToString(CultureInfo.InvariantCulture) ?? call[1]}, {call[0]})";
            case ValueFunction.AddTicks:
                return Later(call.Known(1)!.Value);
            case ValueFunction.AddDays:
                return Computed("day", 86400);
            case ValueFunction.AddHours:
                return Computed("hour", 3600);
            case ValueFunction.AddMinutes:
                return Computed("minute", 60);
            case ValueFunction.AddSeconds:
                return Computed("second", 1);
            default:
                return base.Compute(call);
        }

        string Part(string field) => $"DATEPART({field}, {call[0]})";

        // The first character that is none of the letters, a mark that is none of them standing at the end. A pattern has no
        // way to write a closing bracket in a set, so one is read as another of the letters, or as no character there is.
        string First(string text)
        {
            var bracket = call.Letters.Contains(']');
            var others = call.Letters.Replace("]", string.Empty);
            var stand = others.Length > 0 ? others[0] : '\uffff';
            var set = (others.Contains('-') ? "-" : string.Empty) + (others.Length > 0 ? others.Replace("-", string.Empty) : stand.ToString());
            var end = (char)Enumerable.Range('0', char.MaxValue - '0').First(mark => !call.Letters.Contains((char)mark));
            return $"PATINDEX({call.Bind($"%[^{set}]%")}, ({(bracket ? $"REPLACE({text}, N']', {call.Bind(stand.ToString())})" : text)} + N'{end}') COLLATE {ByCharacter})";
        }

        string TrimmedStart(string text) => $"SUBSTRING({text}, {First(text)}, 2147483647)";

        string TrimmedEnd(string text) => $"LEFT({text}, {TextLength(text)} - {First($"REVERSE({text})")} + 1)";

        // DATEADD takes an int, so a span goes in days, seconds of a day and what is left of one.
        string Later(long ticks)
        {
            var date = call[0];
            foreach (var (unit, amount) in new[]
                     {
                         ("day", ticks / TimeSpan.TicksPerDay), ("second", ticks % TimeSpan.TicksPerDay / TimeSpan.TicksPerSecond),
                         ("nanosecond", ticks % TimeSpan.TicksPerSecond * 100),
                     })
            {
                date = amount == 0 ? date : $"DATEADD({unit}, {amount.ToString(CultureInfo.InvariantCulture)}, {date})";
            }

            return date;
        }

        // It drops the fraction of what it adds too: a whole number goes as it is, and any other in whole days, then in
        // whole seconds, then in what is left of one.
        string Computed(string unit, int seconds)
        {
            if (call.Argument(1) is WidenedValue { Operand: var whole } && ValueInterpreter.Integral(whole.Type))
            {
                return $"DATEADD({unit}, {call.Render(whole)}, {call[0]})";
            }

            var total = $"({call[1]} * {seconds})";
            var days = $"FLOOR({total} / 86400)";
            var rest = $"({total} - {days} * 86400)";
            return $"DATEADD(nanosecond, CAST(ROUND(({rest} - FLOOR({rest})) * 10000000, 0) * 100 AS int), DATEADD(second, CAST(FLOOR({rest}) AS int), DATEADD(day, CAST({days} AS int), {call[0]})))";
        }
    }

    private const string ByCharacter = "Latin1_General_100_BIN2";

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
