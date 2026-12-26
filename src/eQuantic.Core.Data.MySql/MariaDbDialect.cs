using eQuantic.Core.Data.Relational;

namespace eQuantic.Core.Data.MySql;

/// <summary>
///     MariaDB's flavour of the MySQL dialect: the same driver (MySqlConnector) and mostly the same syntax, plus
///     <c>INSERT … RETURNING</c> (MariaDB 10.5+), which hands back what the store assigned where MySQL reads the row
///     again.
/// </summary>
public class MariaDbDialect : MySqlDialect
{
    /// <inheritdoc />
    public override string System => "mariadb";

    /// <inheritdoc />
    /// <remarks>
    ///     Collations that count trailing spaces. The one that keeps case and accents apart is of MariaDB 10.10 or later; an
    ///     older one refuses it by name.
    /// </remarks>
    public override string? Collation(eQuantic.Core.Data.Modeling.TextComparison comparison) => comparison switch
    {
        eQuantic.Core.Data.Modeling.TextComparison.CaseSensitive => "utf8mb4_uca1400_nopad_as_cs",
        eQuantic.Core.Data.Modeling.TextComparison.Ordinal => "utf8mb4_nopad_bin",
        _ => null,
    };

    /// <inheritdoc />
    /// <remarks>What a negative decimal leaves nothing of is a zero with a sign, which MariaDB finds less than zero: a sum has none.</remarks>
    internal override string Remainder(string dividend, string divisor, bool floating) =>
        floating ? base.Remainder(dividend, divisor, floating) : $"({dividend} % {divisor} + 0)";

    /// <inheritdoc />
    /// <remarks>
    ///     MariaDB indexes no expression, so a column of its own holds it, under the index's name: virtual, so it takes no
    ///     room in the row, and invisible, so only the statement that names it sees it.
    /// </remarks>
    protected override string CreateFilteredUniqueIndexSql(string quotedName, string quotedTable, string columns, string filter) =>
        $"ALTER TABLE {quotedTable} ADD COLUMN {quotedName} tinyint(1) GENERATED ALWAYS AS ({TakenBy(filter)}) VIRTUAL INVISIBLE, " +
        $"ADD UNIQUE INDEX {quotedName} ({columns}, {quotedName})";

    /// <inheritdoc />
    /// <remarks>Without the columns <see cref="CreateFilteredUniqueIndexSql" /> gave its indexes, which no model declares.</remarks>
    public override string? IntrospectColumnsSql =>
        """
        SELECT c.table_name, c.column_name, c.column_type, c.is_nullable = 'YES', c.collation_name
        FROM information_schema.columns c
        WHERE c.table_schema = database()
          AND NOT (c.extra LIKE '%INVISIBLE%' AND c.generation_expression IS NOT NULL AND EXISTS (
            SELECT 1 FROM information_schema.statistics s
            WHERE s.table_schema = c.table_schema AND s.table_name = c.table_name AND s.index_name = c.column_name))
        """;

    /// <inheritdoc />
    /// <remarks><c>GET_LOCK</c> as on MySQL, waiting for fractions of a second.</remarks>
    public override SqlNamedLocks NamedLocks => MySqlNamedLocks.MariaDb;

    /// <inheritdoc />
    internal override bool CorrelatesInsideDerivedTables => false;

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, string? returningKey) =>
        returningKey is null
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : $"INSERT INTO {quotedTable} ({columns}) VALUES ({values}) RETURNING {returningKey}";

    /// <inheritdoc />
    public override bool ReadsBackInsertedValues => true;

    /// <inheritdoc />
    /// <remarks>MariaDB reads values back with <c>RETURNING</c>, not by the key.</remarks>
    public override bool ReadsBackByKey => false;

    /// <inheritdoc />
    public override string? LastGeneratedKeySql => null;

    /// <inheritdoc />
    /// <remarks>A numbered member has a sequence object of its own.</remarks>
    public override bool NumbersOneColumnPerTable => false;

    /// <inheritdoc />
    public override string InsertSql(string quotedTable, string columns, string values, IReadOnlyList<string> returning,
        string? keyPredicate = null) =>
        returning.Count == 0
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : $"INSERT INTO {quotedTable} ({columns}) VALUES ({values}) RETURNING {string.Join(", ", returning)}";

    /// <inheritdoc />
    /// <remarks>
    ///     A sequence object (MariaDB 10.3+) rather than <c>AUTO_INCREMENT</c>, which MariaDB allows once per table
    ///     and a generated key may already hold.
    /// </remarks>
    public override string SequenceDdl(string table, RelationalColumn column) =>
        $"DEFAULT NEXT VALUE FOR {Quote(SequenceName(table, column))}";

    /// <inheritdoc />
    public override IReadOnlyList<string> StoreGeneratedPrerequisiteSql(string table, RelationalColumn column) =>
        column.StoreDefaultSql is null && column.StoreValue == eQuantic.Core.Data.Modeling.StoreValue.Sequence
            ? [$"CREATE SEQUENCE IF NOT EXISTS {Quote(SequenceName(table, column))}"]
            : [];

    /// <inheritdoc />
    /// <remarks>MariaDB's <c>JSON</c> is <c>LONGTEXT</c> with a <c>JSON_VALID</c> check, and its catalogue says so.</remarks>
    protected override string Synonym(string baseType) => baseType == "json" ? "longtext" : base.Synonym(baseType);

    /// <inheritdoc />
    /// <remarks>
    ///     MariaDB's catalogue reports an integer column with a display width the DDL never wrote (<c>int(11)</c>,
    ///     <c>bigint(20)</c>), which changes nothing it stores, so the width is dropped. <c>tinyint(1)</c> keeps its
    ///     own: it is how this dialect writes a boolean.
    /// </remarks>
    public override string NormalizeStoredType(string storedType)
    {
        var normalized = base.NormalizeStoredType(storedType);
        var open = normalized.IndexOf('(');
        var close = open < 0 ? -1 : normalized.IndexOf(')', open);
        return close > open && normalized[..open] is "smallint" or "mediumint" or "int" or "bigint"
            ? normalized[..open] + normalized[(close + 1)..]
            : normalized;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     MariaDB compares two JSON numbers as doubles, which cannot tell two long integers apart. It keeps a JSON column's
    ///     text as it was written, so an integer of sixteen characters or more is looked for in the text as well, between the
    ///     commas of its list.
    /// </remarks>
    public override string CollectionContains(string column, string parameter, bool key) =>
        key
            ? base.CollectionContains(column, parameter, key)
            : $"({base.CollectionContains(column, parameter, key)} AND (JSON_TYPE({parameter}) <> 'INTEGER' OR CHAR_LENGTH({parameter}) < 16 " +
              $"OR LOCATE(CONCAT(',', {parameter}, ','), CONCAT(',', REPLACE(SUBSTRING({column}, 2, CHAR_LENGTH({column}) - 2), ' ', ''), ',')) > 0))";

    private static string SequenceName(string table, RelationalColumn column) => $"{table}_{column.Name}_seq";
}
