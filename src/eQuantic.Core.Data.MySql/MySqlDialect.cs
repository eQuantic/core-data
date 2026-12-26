using System.Data.Common;
using System.Globalization;
using MySqlConnector;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Translation;

namespace eQuantic.Core.Data.MySql;

/// <summary>
///     MySQL's SQL flavour: snake_case naming, <c>`backtick`</c> identifiers, <c>LIMIT/OFFSET</c>, row-wise tuple
///     comparisons, and <c>AUTO_INCREMENT</c> keys — which MySQL cannot read back from an insert (no
///     <c>RETURNING</c>), so generated-key backfill is rejected with guidance: declare a client-generated key.
///     Array columns do not exist: a list of scalars is stored as a <c>JSON</c> array, and a test of what it holds is
///     <c>JSON_CONTAINS</c>.
/// </summary>
public class MySqlDialect : SqlDialect
{
    /// <inheritdoc />
    /// <remarks>
    ///     MySQL refuses an <c>UPDATE</c>/<c>DELETE</c> whose subquery reads the written table (error 1093), and the
    ///     MariaDB dialect keeps the same mechanism: the matching keys are read first, locked, and written by.
    /// </remarks>
    public override bool WritesReadTheirOwnTable => false;

    /// <inheritdoc />
    public override int MaxIdentifierLength => 64;

    /// <inheritdoc />
    public override string System => "mysql";

    /// <inheritdoc />
    public override SqlNamedLocks NamedLocks => MySqlNamedLocks.Instance;

    /// <inheritdoc />
    public override string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    /// <inheritdoc />
    public override string GeneratedKeyDdl => "AUTO_INCREMENT";

    /// <inheritdoc />
    /// <remarks>
    ///     <c>column_type</c> rather than <c>data_type</c>: it carries the display width and the fractional-second
    ///     precision that this dialect writes into its DDL — <c>tinyint(1)</c>, <c>datetime(6)</c> — which
    ///     <c>data_type</c> drops, and dropping them would make every boolean and every timestamp read as drift.
    /// </remarks>
    public override string? IntrospectColumnsSql =>
        """
        SELECT table_name, column_name, column_type, is_nullable = 'YES', collation_name
        FROM information_schema.columns
        WHERE table_schema = database()
        """;

    /// <inheritdoc />
    /// <remarks>
    ///     <c>varchar(n)</c> counts characters of up to four bytes within the 65,535 a row holds, so 16,383 at most; the
    ///     lengths declared across a row share that room.
    /// </remarks>
    protected override string SizedTextType(int length) => length > 16383 ? "longtext" : $"varchar({length})";

    /// <inheritdoc />
    protected override string SizedBinaryType(int length) => length > 65532 ? "longblob" : $"varbinary({length})";

    /// <inheritdoc />
    /// <remarks>
    ///     MySQL and MariaDB keep <c>NUMERIC</c>, <c>DEC</c> and <c>FIXED</c> as <c>DECIMAL</c>: a sized decimal this
    ///     dialect declares as <c>numeric(18, 2)</c> reads back from the catalogue as <c>decimal(18,2)</c>, the same type.
    /// </remarks>
    protected override string Synonym(string baseType) => baseType switch
    {
        "numeric" or "dec" or "fixed" => "decimal",
        _ => baseType,
    };

    /// <inheritdoc />
    /// <remarks>
    ///     MySQL and MariaDB take an offset only after a limit, and document the largest unsigned value as the limit that
    ///     means "every row after it".
    /// </remarks>
    public override string OffsetClause(string offsetParameter) => $"LIMIT 18446744073709551615 OFFSET {offsetParameter}";

    /// <inheritdoc />
    public override string TupleComparison(IReadOnlyList<string> columns, ComparisonOperator op, IReadOnlyList<string> parameters) =>
        $"({string.Join(", ", columns)}) {op switch
        {
            ComparisonOperator.Equal => "=",
            ComparisonOperator.NotEqual => "<>",
            ComparisonOperator.GreaterThan => ">",
            ComparisonOperator.GreaterThanOrEqual => ">=",
            ComparisonOperator.LessThan => "<",
            ComparisonOperator.LessThanOrEqual => "<=",
            _ => throw new NotSupportedException($"The operator '{op}' is not expressible."),
        }} ({string.Join(", ", parameters)})";

    /// <inheritdoc />
    public override string AlterColumnType(string quotedTable, string quotedColumn, string sqlType) =>
        $"ALTER TABLE {quotedTable} MODIFY {quotedColumn} {sqlType}";

    /// <inheritdoc />
    public override string AlterColumnType(string quotedTable, string quotedColumn, string sqlType, bool required) =>
        AlterColumnType(quotedTable, quotedColumn, sqlType) + (required ? " NOT NULL" : " NULL");

    /// <inheritdoc />
    /// <remarks>Collations of MySQL 8.0.17 or later, which count trailing spaces.</remarks>
    public override string? Collation(eQuantic.Core.Data.Modeling.TextComparison comparison) => comparison switch
    {
        eQuantic.Core.Data.Modeling.TextComparison.CaseSensitive => "utf8mb4_0900_as_cs",
        eQuantic.Core.Data.Modeling.TextComparison.Ordinal => "utf8mb4_0900_bin",
        _ => null,
    };

    /// <inheritdoc />
    internal override string Collated(string text, string collation) => $"CONVERT({text} USING utf8mb4) COLLATE {collation}";

    /// <inheritdoc />
    /// <remarks>With its character set: a collation of <c>utf8mb4</c> is refused on a column a database keeps in another.</remarks>
    protected override string CollateSql(string collation) => $"CHARACTER SET utf8mb4 COLLATE {collation}";

    /// <inheritdoc />
    /// <remarks>
    ///     The engine has no filtered index, and holds what one means. One that is not unique only saves room by leaving rows
    ///     out, so it covers them all. A unique one compares the rows its filter takes, and no index of these engines
    ///     compares a row with a null in one of its members, so <see cref="CreateFilteredUniqueIndexSql" /> gives it one
    ///     more, null for the rows the filter leaves out.
    /// </remarks>
    public override string CreateIndexSql(string quotedName, string quotedTable, string columns, bool unique,
        eQuantic.Core.Data.Migration.IndexMethod method, string? filter)
    {
        if (method != eQuantic.Core.Data.Migration.IndexMethod.Default)
        {
            throw new NotSupportedException(
                $"MySQL has no '{method}' index structure; use a default index, or the store's native tooling via Run(...).");
        }

        // A row whose key is null is out of the index's comparison as it is: a filter that says no more adds nothing.
        if (unique && filter is not null && filter != $"{columns} IS NOT NULL")
        {
            return CreateFilteredUniqueIndexSql(quotedName, quotedTable, columns, filter);
        }

        // MySQL has no CREATE INDEX IF NOT EXISTS; the migration history guards re-runs.
        return $"CREATE {(unique ? "UNIQUE " : string.Empty)}INDEX {quotedName} ON {quotedTable} ({columns})";
    }

    /// <summary>
    ///     The DDL of a unique index over the rows a filter takes: the key's own columns first, so a lookup by them uses it,
    ///     then <see cref="TakenBy" /> as an expression (MySQL 8.0.13 or later).
    /// </summary>
    /// <param name="quotedName">The quoted index name.</param>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The rendered key column list.</param>
    /// <param name="filter">The rendered predicate.</param>
    protected virtual string CreateFilteredUniqueIndexSql(string quotedName, string quotedTable, string columns, string filter) =>
        $"CREATE UNIQUE INDEX {quotedName} ON {quotedTable} ({columns}, ({TakenBy(filter)}))";

    /// <summary>1 for a row the filter takes, and null for every other one.</summary>
    /// <param name="filter">The rendered predicate.</param>
    protected static string TakenBy(string filter) => $"CASE WHEN {filter} THEN 1 END";

    /// <inheritdoc />
    /// <remarks>
    ///     <c>datetime(p)</c> holds a wall time with no zone either way, so a date declared with its zone is the same
    ///     column, holding UTC. No precision is the six digits every other date gets; none at all is <c>datetime</c>,
    ///     which is how the catalogue spells <c>datetime(0)</c>.
    /// </remarks>
    public override string DateSqlType(bool withoutZone, int precision) => precision switch
    {
        < 0 => "datetime(6)",
        0 => "datetime",
        _ => $"datetime({precision})",
    };

    /// <inheritdoc />
    /// <remarks>A cast has a name of its own for a whole number (<c>signed</c>).</remarks>
    internal override string Widened(string value, Type from, Type to) => to == typeof(float) && !ValueInterpreter.Integral(from) ? InItsDigits(value, to, casts: true, alone: false)
        : $"CAST({value} AS {(to == typeof(decimal) ? "decimal(40,20)" : to == typeof(float) ? "float" : to == typeof(double) ? "double" : "signed")})";

    /// <inheritdoc />
    /// <remarks>
    ///     The server sends a <c>FLOAT</c> as a text of six digits, and a <c>DOUBLE</c> with all it has. By one it is a double on
    ///     every version, where a cast to one is not taken before MySQL 8.0.17.
    /// </remarks>
    internal override string Selected(string sql, Type type) => IsSingle(type) ? $"({sql} * 1E0)" : sql;

    /// <inheritdoc />
    /// <remarks>
    ///     Two floats are computed as doubles, whose digits a float has not. From halfway past the largest float C# has infinity,
    ///     which the server has not: <see cref="Infinite" /> stands for it. That writes the number three times, so one computed of
    ///     many is rounded by its half instead, which leaves any that is past the largest float past it still.
    /// </remarks>
    internal override string InItsDigits(string value, Type type, bool casts, bool alone)
    {
        if (!IsSingle(type))
        {
            return value;
        }

        // A cast past the largest float fails the statement.
        return value.Length > LongestWrittenHere
            ? $"({Held($"{value} * 5E-1")} * 2E0)"
            : $"IF(ABS({value}) >= 3.4028235677973366E38, SIGN({value}) * 1E150, {Held(value)})";

        static string Held(string number) => $"CAST(LEAST(GREATEST({number}, -3.4028234663852886E38), 3.4028234663852886E38) AS float)";
    }

    private const int LongestWrittenHere = 500;

    /// <summary>What stands for a float's infinity: past any float, multiplied by one or divided by one, and still a double when squared.</summary>
    private const double Infinite = 1E150;

    /// <inheritdoc />
    /// <remarks>The server takes no infinity: beside a double the largest one stands for it.</remarks>
    internal override object? Compared(object? value) => value switch
    {
        float number when float.IsInfinity(number) => Math.CopySign(Infinite, number),
        double number when double.IsInfinity(number) => Math.CopySign(double.MaxValue, number),
        _ => base.Compared(value),
    };

    /// <inheritdoc />
    internal override object? Computed(object value) => Compared(value);

    /// <inheritdoc />
    internal override bool MayHold(object? value) => value switch
    {
        double number => double.IsFinite(number),
        float number => !float.IsNaN(number),
        _ => true,
    };

    private static bool IsSingle(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(float);

    /// <inheritdoc />
    /// <remarks>
    ///     A quotient keeps four digits more than its dividend has after the point, and a bound value has as many as are
    ///     written in it: <c>1 / 100000</c> would be zero. The dividend is given room for every digit a C# decimal can have.
    /// </remarks>
    internal override string Dividend(string value, Type from, Type to) =>
        $"CAST({value} AS {(IsFloating(to) ? "double" : "decimal(65,30)")})";

    private static bool IsFloating(Type type) => type == typeof(double) || type == typeof(float);

    /// <inheritdoc />
    public override string SqlType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying.IsEnum)
        {
            return NativeEnumOf(underlying) is { } native ? EnumSqlType(native) : "int";
        }

        if (IsDocumentColumn(underlying))
        {
            return "json";
        }

        return underlying switch
        {
            // varchar keeps strings indexable (MySQL cannot index TEXT without a key length).
            _ when underlying == typeof(string) => "varchar(255)",
            _ when underlying == typeof(Guid) => "char(36)",
            _ when underlying == typeof(bool) => "tinyint(1)",
            _ when underlying == typeof(byte) || underlying == typeof(short) => "smallint",
            _ when underlying == typeof(int) => "int",
            _ when underlying == typeof(long) => "bigint",
            _ when underlying == typeof(float) => "float",
            _ when underlying == typeof(double) => "double",
            _ when underlying == typeof(decimal) => "decimal(18,6)",
            _ when underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) => "datetime(6)",
            _ when underlying == typeof(TimeSpan) => "time(6)",
            _ when underlying == typeof(byte[]) => "longblob",
            _ => throw new NotSupportedException($"No MySQL type mapping for '{underlying.Name}'."),
        };
    }

    /// <inheritdoc />
    internal override string Truncated(string value) => $"TRUNCATE({value}, 0)";

    /// <inheritdoc />
    internal override string Whole(string value, Type type) => $"CAST({value} AS signed)";

    /// <inheritdoc />
    /// <remarks><c>/</c> keeps the fraction, whatever it divides.</remarks>
    internal override string DividedWhole(string dividend, string divisor) => $"({dividend} DIV {divisor})";

    /// <inheritdoc />
    internal override string Remainder(string dividend, string divisor, bool floating) => $"({dividend} % {divisor})";

    /// <inheritdoc />
    /// <remarks>A collation that pads (<c>utf8mb4_general_ci</c>) finds a text of spaces equal to an empty one.</remarks>
    internal override string IsEmpty(string text) => $"({text} = '' AND CHAR_LENGTH({text}) = 0)";

    /// <inheritdoc />
    internal override string IsBlank(string text, Func<object?, string> bind) =>
        $"CONVERT({text} USING utf8mb4) NOT REGEXP {bind($"[^{WhiteSpace.All}]")}";

    /// <summary>
    ///     Letters as a class of a regular expression, each for itself. The expression tells upper case from lower case, which
    ///     the collation it is run in would not.
    /// </summary>
    private static string Class(string letters) =>
        $"[{string.Concat(letters.Select(letter => letter < 128 && !char.IsLetterOrDigit(letter) && !char.IsWhiteSpace(letter) ? $"\\{letter}" : letter.ToString()))}]";

    private static string Leading(string letters) => $"(?-i)^{Class(letters)}+";

    private static string Trailing(string letters) => $"(?-i){Class(letters)}+$";

    /// <inheritdoc />
    /// <remarks>Left to <c>CONCAT</c> to write: a cast would give it the connection's collation, to be at odds with the column's.</remarks>
    internal override string WholeText(string value) => value;

    /// <inheritdoc />
    internal override string Concatenated(IReadOnlyList<string> parts) => $"CONCAT({string.Join(", ", parts)})";

    /// <inheritdoc />
    /// <remarks>
    ///     <c>TRIM</c> takes off spaces alone, so the rest of what is white space to C# goes by a regular expression. A double
    ///     is rounded to the even neighbour by the server itself; a decimal, away from zero.
    /// </remarks>
    internal override string Compute(SqlFunction call)
    {
        switch (call.Function)
        {
            case ValueFunction.Trim:
                return $"SUBSTRING({call[0]}, {FirstKept()}, {Left($"{Leading(call.Letters)}|{Trailing(call.Letters)}")})";
            case ValueFunction.TrimStart:
                return $"SUBSTRING({call[0]}, {FirstKept()})";
            case ValueFunction.TrimEnd:
                return $"LEFT({call[0]}, {Left(Trailing(call.Letters))})";
            case ValueFunction.Year:
                return $"YEAR({call[0]})";
            case ValueFunction.Month:
                return $"MONTH({call[0]})";
            case ValueFunction.Day:
                return $"DAYOFMONTH({call[0]})";
            case ValueFunction.Hour:
                return $"HOUR({call[0]})";
            case ValueFunction.Minute:
                return $"MINUTE({call[0]})";
            case ValueFunction.Second:
                return $"SECOND({call[0]})";
            case ValueFunction.DayOfYear:
                return $"DAYOFYEAR({call[0]})";
            case ValueFunction.DayOfWeek:
                return $"(DAYOFWEEK({call[0]}) - 1)";
            case ValueFunction.Date:
                return $"CAST(DATE({call[0]}) AS datetime(6))";
            case ValueFunction.AddMonths:
                return $"DATE_ADD({call[0]}, INTERVAL {call.Known(1)?.ToString(CultureInfo.InvariantCulture) ?? call[1]} MONTH)";
            case ValueFunction.AddTicks:
                return $"DATE_ADD({call[0]}, INTERVAL {(call.Known(1)!.Value / 10).ToString(CultureInfo.InvariantCulture)} MICROSECOND)";
            case ValueFunction.AddDays:
                return Later(86_400_000_000);
            case ValueFunction.AddHours:
                return Later(3_600_000_000);
            case ValueFunction.AddMinutes:
                return Later(60_000_000);
            case ValueFunction.AddSeconds:
                return Later(1_000_000);
            default:
                return base.Compute(call);
        }

        // The expression only counts, in a character set that has every white space; what is kept is cut from the text itself,
        // which goes on comparing by its own collation.
        string Left(string pattern) => $"CHAR_LENGTH(REGEXP_REPLACE(CONVERT({call[0]} USING utf8mb4), {call.Bind(pattern)}, ''))";

        string FirstKept() => $"CHAR_LENGTH({call[0]}) - {Left(Leading(call.Letters))} + 1";

        string Later(long microseconds) => $"DATE_ADD({call[0]}, INTERVAL CAST(ROUND({call[1]} * {microseconds}) AS signed) MICROSECOND)";
    }

    /// <inheritdoc />
    internal override string RoundedToEven(string number, bool floating) => floating ? Rounded(number) : base.RoundedToEven(number, floating);

    /// <inheritdoc />
    public override object? BindValue(object? value) => value switch
    {
        Enum enumValue when NativeEnumOf(enumValue.GetType()) is null => Convert.ToInt32(enumValue),
        // datetime holds no zone: a DateTimeOffset is stored as its instant in UTC, whatever offset it was written
        // with, and reads back as that instant (RelationalMaterializer).
        DateTimeOffset moment => moment.UtcDateTime,
        // The driver writes a number into the statement as a text. A float's own is short of what a FLOAT column holds
        // (0.1 for 0.100000001490116), and would equal nothing.
        float number => (double)number,
        _ => base.BindValue(value),
    };

    /// <inheritdoc />
    /// <remarks>An <c>ENUM(...)</c> column: the store itself holds it to the labels.</remarks>
    public override string EnumSqlType(RelationalNativeEnum declaration) =>
        "ENUM(" + string.Join(", ", declaration.Labels.Values.Select(TextLiteral)) + ")";

    /// <inheritdoc />
    public override bool EnumTypeRestrictsLabels => true;

    /// <inheritdoc />
    public override bool StoresListsAsJson => true;

    /// <inheritdoc />
    /// <remarks>
    ///     <c>JSON_CONTAINS</c> compares JSON with JSON: text byte by byte, whatever the collation, and numbers exactly. It
    ///     answers NULL for a null list.
    /// </remarks>
    public override string CollectionContains(string column, string parameter, bool key) =>
        key ? base.CollectionContains(column, parameter, key) : $"JSON_CONTAINS({column}, {parameter})";

    /// <inheritdoc />
    /// <remarks>
    ///     MySQL gives a <c>JSON</c> or <c>BLOB</c> column a default only as an expression, even when it is a literal: in
    ///     parentheses (MySQL 8.0.13 and later, and every MariaDB in support).
    /// </remarks>
    public override string DefaultSql(RelationalColumn column, string literal) =>
        SqlType(column) is "json" or "longblob" ? $"({literal})" : literal;

    /// <inheritdoc />
    /// <remarks>A backslash escapes in a MySQL text literal, so text is written through <see cref="TextLiteral" />.</remarks>
    public override string Literal(object? value) => value is string text ? TextLiteral(text) : base.Literal(value);

    /// <inheritdoc />
    public override string TextLiteral(string text) => "'" + text.Replace("\\", "\\\\").Replace("'", "''") + "'";

    /// <inheritdoc />
    public override string ClockSql(Type type) => "(UTC_TIMESTAMP(6))";

    /// <inheritdoc />
    /// <remarks>
    ///     MySQL numbers a column with <c>AUTO_INCREMENT</c>, which it allows on one indexed column per table: beside a key
    ///     MySQL generates the model is refused (<see cref="NumbersOneColumnPerTable" />), so this column can always be that one.
    /// </remarks>
    public override string SequenceDdl(string table, RelationalColumn column) => "AUTO_INCREMENT UNIQUE";

    /// <inheritdoc />
    /// <remarks>MySQL has no <c>RETURNING</c>: the row is read back by its key, in the same batch.</remarks>
    public override bool ReadsBackInsertedValues => true;

    /// <inheritdoc />
    public override bool ReadsBackByKey => true;

    /// <inheritdoc />
    /// <remarks>The connection's own: another connection's insert does not change it, nor does one a trigger runs.</remarks>
    public override string? LastGeneratedKeySql => "LAST_INSERT_ID()";

    /// <inheritdoc />
    public override bool NumbersOneColumnPerTable => true;

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, string? returningKey) =>
        returningKey is null
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : $"INSERT INTO {quotedTable} ({columns}) VALUES ({values}); SELECT LAST_INSERT_ID() AS {returningKey}";

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, IReadOnlyList<string> returning,
        string? keyPredicate = null) =>
        returning.Count == 0
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : keyPredicate is null
                ? base.InsertSql(quotedTable, columns, values, returning, keyPredicate)
                : $"INSERT INTO {quotedTable} ({columns}) VALUES ({values}); " +
                  $"SELECT {string.Join(", ", returning)} FROM {quotedTable} WHERE {keyPredicate}";

    /// <inheritdoc />
    public override bool SupportsBulkInsert => true;

    /// <inheritdoc />
    /// <remarks>
    ///     MySqlConnector's <c>MySqlBulkCopy</c> — the client-side bulk loader, which streams rows without a
    ///     statement per row. Column mappings are explicit (ordinal to name), so the engine's row order is
    ///     authoritative regardless of the table's physical column order. A load is whole or not at all: in a
    ///     transaction of its own, or behind a savepoint inside the caller's.
    /// </remarks>
    public override async Task<long> BulkInsertAsync(DbConnection connection, DbTransaction? transaction,
        string quotedTable, IReadOnlyList<RelationalColumn> columns, IReadOnlyList<object?[]> rows,
        CancellationToken cancellationToken)
    {
        // LOAD DATA LOCAL turns a duplicate key into a warning and skips the row (the server cannot stop a file it is
        // being sent), so the load runs where it can be undone, and a duplicate-key warning undoes it and fails it, as a
        // taken key fails every other write: in a transaction of its own, rolled back; or, inside the caller's, after a
        // savepoint it is rolled back to — the caller's transaction is left as it was before the load, whole.
        var local = transaction is null ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;
        var scope = transaction ?? local!;
        if (local is null)
        {
            await scope.SaveAsync(BulkSavepoint, cancellationToken).ConfigureAwait(false);
        }

        var undone = false;
        async Task UndoAsync()
        {
            if (undone)
            {
                return;
            }

            undone = true;
            if (local is not null)
            {
                await local.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await scope.RollbackAsync(BulkSavepoint, CancellationToken.None).ConfigureAwait(false);
                await scope.ReleaseAsync(BulkSavepoint, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var bulk = new MySqlBulkCopy((MySqlConnection)connection, (MySqlTransaction)scope)
        {
            DestinationTableName = quotedTable,
        };
        for (var index = 0; index < columns.Count; index++)
        {
            bulk.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(index, columns[index].Name));
        }

        var table = new System.Data.DataTable();
        foreach (var column in columns)
        {
            table.Columns.Add(column.Name, BoundType(column));
        }

        foreach (var row in rows)
        {
            table.Rows.Add(row.Select(value => value ?? DBNull.Value).ToArray());
        }

        try
        {
            MySqlBulkCopyResult result;
            try
            {
                result = await bulk.WriteToServerAsync(table, cancellationToken).ConfigureAwait(false);
            }
            catch (MySqlException exception)
            {
                // The loader counted fewer rows inserted than it sent: the server says why (its warnings belong to the
                // last statement, so they are read before the undo runs), and a taken key is the reason every other
                // write reports as a DuplicateKeyException.
                var warning = await DuplicateWarningAsync(connection, scope, cancellationToken).ConfigureAwait(false);
                await UndoAsync().ConfigureAwait(false);
                if (warning is not null)
                {
                    throw new eQuantic.Core.Data.Repository.DuplicateKeyException(KeyName(warning), exception);
                }

                throw;
            }
            catch (NotSupportedException exception)
            {
                await UndoAsync().ConfigureAwait(false);

                // MySQL's bulk loader rides LOAD DATA LOCAL INFILE, which both sides must opt into — the client
                // in its connection string and the server in its configuration. That is a deployment decision with
                // security weight (the server can ask the client for local files), so the engine surfaces it
                // instead of turning it on behind your back.
                throw new NotSupportedException(
                    "MySQL's bulk load needs LOAD DATA LOCAL INFILE enabled on both sides: add " +
                    "'AllowLoadLocalInfile=true' to the connection string and set 'local_infile=1' on the server. " +
                    "Without it, stage the entities and Commit() — the flush already batches them.", exception);
            }

            if (result.Warnings.FirstOrDefault(warning => warning.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) is { } duplicate)
            {
                await UndoAsync().ConfigureAwait(false);

                // A warning, not an exception: the server's own words are the message.
                throw new eQuantic.Core.Data.Repository.DuplicateKeyException(
                    $"The store refused the bulk load: {duplicate.Message}.", KeyName(duplicate.Message), null);
            }

            if (local is not null)
            {
                await local.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await scope.ReleaseAsync(BulkSavepoint, cancellationToken).ConfigureAwait(false);
            }

            undone = true;
            return result.RowsInserted;
        }
        catch when (!undone)
        {
            await UndoAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (local is not null)
            {
                await local.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The savepoint a bulk load inside the caller's transaction is rolled back to when it fails.</summary>
    private const string BulkSavepoint = "eq_bulk_load";

    /// <summary>The message of the duplicate-key warning the last statement left, or <c>null</c>.</summary>
    private static async Task<string?> DuplicateWarningAsync(DbConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SHOW WARNINGS";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Convert.ToInt32(reader.GetValue(1)) == (int)MySqlErrorCode.DuplicateKeyEntry)
                {
                    return reader.GetString(2);
                }
            }
        }
        catch (MySqlException)
        {
            // The connection cannot say: the original failure stands.
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>Error 1062 (<c>ER_DUP_ENTRY</c>); the key's name is read from the message.</remarks>
    public override eQuantic.Core.Data.Repository.DuplicateKeyException? DuplicateKey(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry } duplicate)
            {
                return new eQuantic.Core.Data.Repository.DuplicateKeyException(KeyName(duplicate.Message), exception);
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Error 1146 (<c>ER_NO_SUCH_TABLE</c>). An account with no right on a table gets 1142 whether it exists or not.
    /// </remarks>
    public override bool IsMissingTable(Exception exception) =>
        exception is MySqlException { ErrorCode: MySqlErrorCode.NoSuchTable };

    /// <summary>
    ///     The key in <c>Duplicate entry '…' for key 'name'</c>: MySQL 8 prefixes it with the table
    ///     (<c>users.ix_users_email</c>), MariaDB does not; the name is the index's own either way.
    /// </summary>
    private static string? KeyName(string message)
    {
        const string marker = "for key '";
        var start = message.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = message.LastIndexOf('\'');
        if (end <= start)
        {
            return null;
        }

        var name = message[start..end];
        var dot = name.IndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    /// <inheritdoc />
    /// <remarks>Errors 1213 (a deadlock: InnoDB rolled the transaction back) and 1205 (a lock wait that timed out).</remarks>
    public override bool IsDeadlock(Exception exception) =>
        exception is MySqlException { ErrorCode: MySqlErrorCode.LockDeadlock or MySqlErrorCode.LockWaitTimeout };

    /// <inheritdoc />
    /// <remarks><c>GET_LOCK</c>, through <see cref="MySqlNamedLocks" />, released by the engine when the transaction ends.</remarks>
    public override bool LocksUpsertTargets => true;

    /// <inheritdoc />
    /// <remarks>
    ///     The wait is the session's <c>innodb_lock_wait_timeout</c>, the wait for the row lock the named lock stands in
    ///     for. A text value's key is <c>SHA2(WEIGHT_STRING(…), 256)</c> of the value in its column's collation (the type
    ///     of <c>IF(FALSE, column, value)</c> takes the column's, which outranks a bound value's), without its trailing
    ///     spaces: a PAD SPACE collation ignores them, while <c>WEIGHT_STRING</c> keeps them, and under a NO PAD one two
    ///     values that differ only in them merely share a lock. The table is joined on <c>FALSE</c>: none of its rows is
    ///     read.
    /// </remarks>
    public override string UpsertTargetKeysSql(string quotedTable, IReadOnlyList<string> quotedColumns, IReadOnlyList<string> parameters)
    {
        if (quotedColumns.Count == 0)
        {
            return "SELECT @@innodb_lock_wait_timeout";
        }

        var keys = quotedColumns.Select((column, index) =>
            $"SHA2(WEIGHT_STRING(TRIM(TRAILING ' ' FROM IF(FALSE, {quotedTable}.{column}, {parameters[index]}))), 256)");
        return $"SELECT @@innodb_lock_wait_timeout, {string.Join(", ", keys)} " +
               $"FROM (SELECT 1 AS {Quote("eqcd_key")}) AS {Quote("eqcd_key")} LEFT JOIN {quotedTable} ON FALSE";
    }
}
