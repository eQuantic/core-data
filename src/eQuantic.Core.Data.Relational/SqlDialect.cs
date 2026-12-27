using System.Data.Common;
using System.Text;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational.Translation;

namespace eQuantic.Core.Data.Relational;

/// <summary>
///     A database's SQL flavour: identifier quoting, naming conventions, paging syntax, type names for DDL, and
///     the rendering of the constructs that differ between engines (collection membership, tuple comparisons,
///     generated-key retrieval). The shared relational engine renders everything else; a provider package is this
///     class plus a driver.
/// </summary>
public abstract class SqlDialect
{
    /// <summary>Initializes the dialect with the standard function translations.</summary>
    protected SqlDialect() =>
        Functions
            .Ship("ToLower", (column, _) => $"LOWER({column})")
            .Ship("ToUpper", (column, _) => $"UPPER({column})")
            .Ship("Trim", (column, _) => $"TRIM({column})")
            .Ship("Like", (column, arguments) => $"{column} LIKE {arguments[0]}", arguments: 1)
            .Ship("IsNullOrEmpty", (column, _) => $"({column} IS NULL OR {column} = '')")
            .Ship("Year", (column, _) => $"EXTRACT(YEAR FROM {column})")
            .Ship("Month", (column, _) => $"EXTRACT(MONTH FROM {column})")
            .Ship("Day", (column, _) => $"EXTRACT(DAY FROM {column})");

    /// <summary>The OpenTelemetry <c>db.system</c> value (e.g. <c>postgresql</c>, <c>mysql</c>, <c>mssql</c>).</summary>
    public abstract string System { get; }

    /// <summary>The function translations this dialect knows — extend it with <see cref="SqlFunctionRegistry.Map" />.</summary>
    public SqlFunctionRegistry Functions { get; } = new();

    /// <summary>Quotes an identifier (table or column name).</summary>
    public abstract string Quote(string identifier);

    /// <summary>Applies the naming convention to a member name to produce its column name (snake_case by default).</summary>
    public virtual string ColumnName(string memberName) => SnakeCase(memberName);

    /// <summary>Applies the naming convention to an entity name to produce its table name (snake_case by default).</summary>
    public virtual string TableName(string entityName) => SnakeCase(entityName);

    /// <summary>The SQL fragment limiting a query to the bound row count after the bound offset (appended after ORDER BY).</summary>
    public virtual string LimitClause(string limitParameter, string? offsetParameter) =>
        offsetParameter is null ? $"LIMIT {limitParameter}" : $"LIMIT {limitParameter} OFFSET {offsetParameter}";

    /// <summary>
    ///     The SQL fragment skipping the bound offset with no limit (appended after ORDER BY): <c>OFFSET n</c> by default.
    ///     A read that skips without taking returns every row after the offset, so a dialect without a bare offset writes
    ///     the largest limit it has (MySQL).
    /// </summary>
    /// <param name="offsetParameter">The bound offset's marker.</param>
    public virtual string OffsetClause(string offsetParameter) => $"OFFSET {offsetParameter}";

    /// <summary>
    ///     Whether a limited or offset query must carry an ORDER BY (SQL Server's <c>OFFSET/FETCH</c>); the key is used when
    ///     unsorted.
    /// </summary>
    public virtual bool RequiresOrderByForLimit => false;

    /// <summary>
    ///     One <c>ORDER BY</c> term. With a placement of nulls, the base dialect orders on whether the column is null
    ///     first (<c>CASE WHEN col IS NULL THEN 0 ELSE 1 END, col ASC</c>), which every engine understands; a dialect
    ///     with its own syntax (<c>NULLS FIRST</c>) overrides it.
    /// </summary>
    /// <param name="column">The quoted column (or a qualified one).</param>
    /// <param name="descending">Whether the sort is descending.</param>
    /// <param name="nulls">Where the rows whose column is null go.</param>
    public virtual string OrderTerm(string column, bool descending, eQuantic.Core.Data.Repository.Options.NullsOrder nulls)
    {
        var term = $"{column} {(descending ? "DESC" : "ASC")}";
        return nulls == eQuantic.Core.Data.Repository.Options.NullsOrder.Default
            ? term
            : $"CASE WHEN {column} IS NULL THEN {(nulls == eQuantic.Core.Data.Repository.Options.NullsOrder.First ? 0 : 1)} " +
              $"ELSE {(nulls == eQuantic.Core.Data.Repository.Options.NullsOrder.First ? 1 : 0)} END, {term}";
    }

    /// <summary>
    ///     What an <c>ORDER BY</c> sorts a column by: the column itself, or, for an enum stored as its labels, the value of
    ///     the member each label stands for (<c>CASE col WHEN 'low' THEN 1 WHEN 'medium' THEN 2 … END</c>), as C# orders the
    ///     enum. The labels' text (MySQL, SQL Server) or the order PostgreSQL declared its enum type in would not; a null
    ///     column stays null, so a placement of nulls applies as it does to the column.
    /// </summary>
    /// <param name="column">The column sorted by.</param>
    /// <param name="quotedColumn">The column as the statement names it (quoted, qualified when it must be).</param>
    public string SortKey(RelationalColumn column, string quotedColumn)
    {
        if (column.Converter is not null || NativeEnumOf(column.StoredType) is not { } native)
        {
            return quotedColumn;
        }

        var ranks = EnumOrder.Ranks(native.EnumType).Select(rank =>
            $"WHEN {TextLiteral(rank.Key)} THEN {rank.Value.ToString(global::System.Globalization.CultureInfo.InvariantCulture)}");
        return $"CASE {quotedColumn} {string.Join(" ", ranks)} END";
    }

    /// <summary>The literal for an always-false predicate (an empty <c>IN</c>); some dialects have no <c>FALSE</c>.</summary>
    public virtual string FalseLiteral => "FALSE";

    /// <summary>
    ///     The characters <c>LIKE</c> reads as wildcards in this dialect (<c>%</c> and <c>_</c>, and <c>[</c> on SQL
    ///     Server): a value matched literally has each of them escaped.
    /// </summary>
    public virtual string LikeWildcards => "%_";

    /// <summary>
    ///     Whether an <c>UPDATE</c>/<c>DELETE</c> may read its own table in a subquery. Where it may not (MySQL and
    ///     MariaDB: error 1093), a set-based write whose filter crosses a relation back to the written table reads the
    ///     matching keys first, locked (<c>FOR UPDATE</c>), and writes by them.
    /// </summary>
    public virtual bool WritesReadTheirOwnTable => true;

    /// <summary>
    ///     A <c>LIKE</c> that ignores case, of an escaped pattern (escape character <c>!</c>): both sides lower-cased by
    ///     default; PostgreSQL's <c>ILIKE</c>, which its trigram search index serves.
    /// </summary>
    /// <param name="column">The (qualified, quoted) column.</param>
    /// <param name="pattern">The bound pattern's placeholder.</param>
    public virtual string LikeIgnoringCase(string column, string pattern) => $"LOWER({column}) LIKE LOWER({pattern}) ESCAPE '!'";

    /// <summary>
    ///     Whether a derived table inside a subquery may read the subquery's enclosing row — the shape of a set that is
    ///     narrowed to the row, paged, then tested. MariaDB refuses it; the translator then routes the shape through
    ///     the client-evaluation gate instead of sending a statement the server rejects.
    /// </summary>
    internal virtual bool CorrelatesInsideDerivedTables => true;

    /// <summary>
    ///     Whether an <c>ORDER BY</c> puts null after every value when it ascends (PostgreSQL), and not before (the others). A
    ///     descending one inverts it.
    /// </summary>
    internal virtual bool SortsNullsLast => false;

    /// <summary>A number in a wider type, for the store to compute with it as C# does.</summary>
    /// <param name="value">The rendered number.</param>
    /// <param name="from">The type it has.</param>
    /// <param name="to">The wider type.</param>
    internal virtual string Widened(string value, Type from, Type to) => $"CAST({value} AS {SqlType(to)})";

    /// <summary>What a statement selects to read a number whole: a server may send one as a text of fewer digits than it has.</summary>
    /// <param name="sql">The rendered number, or any other value.</param>
    /// <param name="type">The type it has.</param>
    internal virtual string Selected(string sql, Type type) => sql;

    /// <summary>A column as a statement selects it to read it; it has no name of its own there, so a row is read by position.</summary>
    /// <param name="column">The column.</param>
    internal string Selected(RelationalColumn column) => Selected(Quote(column.Name), column.StoredType);

    /// <summary>The columns of a row as a statement selects them to read them.</summary>
    /// <param name="columns">The columns, in the order they are read.</param>
    internal string Selected(IEnumerable<RelationalColumn> columns) => string.Join(", ", columns.Select(Selected));

    /// <summary>
    ///     Whether the server has a value, in a column or computed. One without <c>NaN</c> or infinity refuses it as a parameter, and
    ///     nothing there equals it.
    /// </summary>
    /// <param name="value">A value in the form a column stores.</param>
    internal virtual bool MayHold(object? value) => true;

    /// <summary>
    ///     A comparison with an infinity the store has not, as one with the largest double: every number is up to that one, and none is
    ///     past it. Unequal to an infinity is every row, which no comparison says of a null: it stays as it is.
    /// </summary>
    /// <param name="comparison">The comparison.</param>
    /// <param name="value">A value in the form a column stores.</param>
    internal (ComparisonOperator Comparison, object? Value) Reached(ComparisonOperator comparison, object? value)
    {
        if (value is not double number || !double.IsInfinity(number) || comparison == ComparisonOperator.NotEqual || MayHold(value))
        {
            return (comparison, value);
        }

        var past = double.IsPositiveInfinity(number) ? ComparisonOperator.GreaterThan : ComparisonOperator.LessThan;
        return (comparison switch
        {
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual => past == ComparisonOperator.GreaterThan ? ComparisonOperator.LessThanOrEqual : past,
            ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual => past == ComparisonOperator.LessThan ? ComparisonOperator.GreaterThanOrEqual : past,
            _ => past,
        }, Math.CopySign(double.MaxValue, number));
    }

    /// <summary>What two numbers make, in the digits C# keeps of it: an engine may compute two floats as doubles.</summary>
    /// <param name="value">The rendered number.</param>
    /// <param name="type">The type C# gives it.</param>
    /// <param name="casts">Whether a double cast to a float is computed with.</param>
    /// <param name="alone">Whether the statement takes no subquery there: in an index's predicate or a check.</param>
    internal virtual string InItsDigits(string value, Type type, bool casts, bool alone) => value;

    /// <summary>Whether an aggregate takes a subquery in what it is of.</summary>
    internal virtual bool AggregatesSubqueries => true;

    /// <summary>Whether an aggregate takes <paramref name="value" /> as it is written, or has to read it from a subquery that computes it.</summary>
    internal bool Aggregates(string value) => AggregatesSubqueries || !value.Contains("(SELECT ", StringComparison.Ordinal);

    /// <summary>
    ///     How long a number is written again where a statement needs it more than once. A longer one, computed of many, is computed
    ///     in a subquery of its own, or each step of it would multiply the statement.
    /// </summary>
    internal const int LongestWrittenAgain = 1000;

    /// <summary>A sum as C# makes it: floats are added as doubles, which keeps the digits of a small one beside a large one.</summary>
    /// <param name="value">The rendered number.</param>
    /// <param name="type">The type it has.</param>
    internal string Sum(string value, Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(float)
        ? Widened($"SUM({Widened(value, typeof(float), typeof(double))})", typeof(double), typeof(float))
        : $"SUM({value})";

    /// <summary>What a division computed in a type divides: the number in that type.</summary>
    /// <param name="value">The rendered number.</param>
    /// <param name="from">The type it has.</param>
    /// <param name="to">The type the quotient is computed in.</param>
    internal virtual string Dividend(string value, Type from, Type to) => from == to ? value : Widened(value, from, to);

    // ---------------------------------------------------------------- what a filter computes

    /// <summary>
    ///     Whether a <see cref="DateTimeOffset" /> column keeps the offset it was written with (SQL Server's
    ///     <c>datetimeoffset</c>), so its year and day are those of that offset, and not of UTC.
    /// </summary>
    internal virtual bool KeepsOffsets => false;

    /// <summary>
    ///     Whether a <see cref="DateTime" /> of the machine's own zone is compared with a column as the moment it is (PostgreSQL's
    ///     <c>timestamptz</c>), and not by its clock. A column declared with a date storage compares moments on every engine.
    /// </summary>
    internal virtual bool ComparesMoments => false;

    /// <summary>A date column as what a value is computed from: the UTC wall time, whatever the session's time zone.</summary>
    /// <param name="sql">The column, as the statement names it.</param>
    /// <param name="column">The column.</param>
    internal virtual string ComputedDate(string sql, RelationalColumn column) => sql;

    /// <summary>A value a column is compared with, as the driver takes it: one no column holds may still be greater than all it does.</summary>
    /// <param name="value">The value, in the form the column stores.</param>
    internal virtual object? Compared(object? value) => BindValue(value);

    /// <summary>A constant as what a value is computed from, and compared with one, in the form <see cref="ComputedDate" /> gives a date.</summary>
    /// <param name="value">The constant.</param>
    internal virtual object? Computed(object value) => BindValue(value);

    /// <summary>A number without its fraction, never rounded.</summary>
    /// <param name="value">The rendered number.</param>
    internal virtual string Truncated(string value) => $"TRUNC({value})";

    /// <summary>A number that has no fraction, in a whole type.</summary>
    /// <param name="value">The rendered number.</param>
    /// <param name="type">The whole type.</param>
    internal virtual string Whole(string value, Type type) =>
        $"CAST({value} AS {SqlType(type == typeof(long) || type == typeof(ulong) || type == typeof(uint) ? typeof(long) : typeof(int))})";

    /// <summary>A quotient of whole numbers, its fraction dropped.</summary>
    /// <param name="dividend">The rendered dividend.</param>
    /// <param name="divisor">The rendered divisor.</param>
    internal virtual string DividedWhole(string dividend, string divisor) => $"({dividend} / {divisor})";

    /// <summary>What a division leaves, with the dividend's sign.</summary>
    /// <param name="dividend">The rendered dividend.</param>
    /// <param name="divisor">The rendered divisor.</param>
    /// <param name="floating">Whether they are of a floating type, for which the standard engines have no such operator.</param>
    internal virtual string Remainder(string dividend, string divisor, bool floating) => floating
        ? throw new NotSupportedException($"{System} has no remainder of floating numbers; make them decimals, or run it client-side.")
        : $"({dividend} % {divisor})";

    /// <summary>How many characters a text has, trailing white space counted.</summary>
    /// <param name="text">The rendered text.</param>
    internal virtual string TextLength(string text) => $"CHAR_LENGTH({text})";

    /// <summary>Whether a text is empty, which one of spaces alone is not. An index of the column still finds it.</summary>
    /// <param name="text">The rendered text.</param>
    internal virtual string IsEmpty(string text) => $"{text} = ''";

    /// <summary>Whether a text is empty or of white space alone, as <c>string.IsNullOrWhiteSpace</c> asks of one that is not null.</summary>
    /// <param name="text">The rendered text.</param>
    /// <param name="bind">Binds a value of the dialect's own.</param>
    internal virtual string IsBlank(string text, Func<object?, string> bind) =>
        throw new NotSupportedException($"{System} does not compute 'IsNullOrWhiteSpace'; run it client-side.");

    /// <summary>A whole number as its digits, to add to a text.</summary>
    /// <param name="value">The rendered number.</param>
    internal virtual string WholeText(string value) => $"CAST({value} AS text)";

    /// <summary>Texts added to one another, none of them null.</summary>
    /// <param name="parts">The rendered texts.</param>
    internal virtual string Concatenated(IReadOnlyList<string> parts) => $"({string.Join(" || ", parts)})";

    /// <summary>
    ///     Whether a text has a part the store reads or computes too. A comparison may pad the shorter side with spaces, so the
    ///     text has to be as long as the part before one is made.
    /// </summary>
    /// <param name="text">The rendered text.</param>
    /// <param name="match">Where the part has to be.</param>
    /// <param name="part">The rendered part.</param>
    internal virtual string HasPart(string text, TextMatch match, string part) => match switch
    {
        TextMatch.StartsWith => LongEnough(text, part, $"LEFT({text}, {TextLength(part)}) = {part}"),
        TextMatch.EndsWith => LongEnough(text, part, $"RIGHT({text}, {TextLength(part)}) = {part}"),
        _ => $"POSITION({part} IN {text}) > 0",
    };

    /// <summary>A test of a text's part, where the store pads what it compares: only of a text as long as the part.</summary>
    /// <param name="text">The rendered text.</param>
    /// <param name="part">The rendered part.</param>
    /// <param name="test">The test.</param>
    internal virtual string LongEnough(string text, string part, string test) => $"({TextLength(text)} >= {TextLength(part)} AND {test})";

    /// <summary>What a function computes, as C# computes it.</summary>
    /// <param name="call">The function and its arguments.</param>
    internal virtual string Compute(SqlFunction call)
    {
        switch (call.Function)
        {
            case ValueFunction.Length:
                return TextLength(call[0]);
            case ValueFunction.Substring:
                return $"SUBSTRING({call[0]} FROM {FromOne(call)}{(call.Count > 2 ? $" FOR {call[2]}" : string.Empty)})";
            case ValueFunction.Replace:
                return $"REPLACE({call[0]}, {call[1]}, {(call.Argument(2) is ConstantValue { Value: null } ? "''" : call[2])})";
            case ValueFunction.Lower:
                return $"LOWER({call[0]})";
            case ValueFunction.Upper:
                return $"UPPER({call[0]})";
            case ValueFunction.Abs:
                return $"ABS({call[0]})";
            case ValueFunction.Sign:
                return Whole($"SIGN({call[0]})", typeof(int));
            case ValueFunction.Min:
                return $"CASE WHEN {call[0]} <= {call[1]} THEN {call[0]} WHEN {call[1]} < {call[0]} THEN {call[1]} END";
            case ValueFunction.Max:
                return $"CASE WHEN {call[0]} >= {call[1]} THEN {call[0]} WHEN {call[1]} > {call[0]} THEN {call[1]} END";
            case ValueFunction.Floor:
                return Scaled(call, number => $"FLOOR({number})");
            case ValueFunction.Ceiling:
                return Scaled(call, number => $"CEILING({number})");
            case ValueFunction.Truncate:
                return Scaled(call, Truncated);
            case ValueFunction.RoundToEven:
                return Scaled(call, number => RoundedToEven(number, call.Floating));
            case ValueFunction.RoundAwayFromZero:
                // Away from zero is what a store does with a decimal. A floating half it rounds its own way.
                return call.Floating
                    ? Scaled(call, number => $"CASE WHEN ABS({number} - {Truncated(number)}) >= 0.5 THEN {Truncated(number)} + SIGN({number}) ELSE {Truncated(number)} END")
                    : $"ROUND({call[0]}, {call.Digits})";
            case ValueFunction.Sqrt:
                // Below zero C# answers that it is not a number, which compares as a null does.
                return $"CASE WHEN {call[0]} >= 0 THEN SQRT({call[0]}) END";
            case ValueFunction.Power:
                return call.Argument(1) is ConstantValue { Value: double exponent } && exponent >= 0 && Math.Floor(exponent) == exponent
                    ? $"POWER({call[0]}, {call[1]})"
                    : $"CASE WHEN {call[0]} > 0 OR ({call[1]} = FLOOR({call[1]}) AND ({call[0]} <> 0 OR {call[1]} >= 0)) THEN POWER({call[0]}, {call[1]}) END";
            default:
                throw new NotSupportedException($"{System} does not compute '{call.Function}'; run it client-side.");
        }
    }

    /// <summary>A number rounded to a whole one, a half to its even neighbour.</summary>
    /// <param name="number">The rendered number.</param>
    /// <param name="floating">Whether it is of a floating type.</param>
    internal virtual string RoundedToEven(string number, bool floating) =>
        $"CASE WHEN ABS({number} - {Truncated(number)}) = 0.5 THEN 2 * {Rounded($"{number} * 0.5")} ELSE {Rounded(number)} END";

    /// <summary>A number rounded to a whole one, away from a half whichever way the store does.</summary>
    /// <param name="number">The rendered number.</param>
    internal virtual string Rounded(string number) => $"ROUND({number})";

    /// <summary>A text's position counted from one, where C# counts from zero.</summary>
    /// <param name="call">A substring.</param>
    internal static string FromOne(SqlFunction call) => call.Known(1) is { } start
        ? (start + 1).ToString(global::System.Globalization.CultureInfo.InvariantCulture)
        : $"{call[1]} + 1";

    /// <summary>A rounding to a number of digits, as the rounding to a whole number of the number moved by as many places.</summary>
    /// <param name="call">The rounding.</param>
    /// <param name="round">Rounds to a whole number.</param>
    internal static string Scaled(SqlFunction call, Func<string, string> round)
    {
        if (call.Digits == 0)
        {
            return round(call[0]);
        }

        var scale = "1" + new string('0', call.Digits);

        // A decimal is moved back by a product, whose digits every store keeps whole; a floating one as C# does.
        return call.Floating
            ? $"({round($"({call[0]} * {scale})")} / {scale})"
            : $"({round($"({call[0]} * {scale})")} * 0.{new string('0', call.Digits - 1)}1)";
    }

    /// <summary>The DDL type for a CLR type (used by <c>CREATE TABLE</c> migrations).</summary>
    public abstract string SqlType(Type type);

    /// <summary>
    ///     The DDL type for a column, honouring its declared facets (text length, decimal precision/scale) and its date
    ///     storage (<see cref="DateSqlType" />).
    /// </summary>
    /// <param name="column">The column.</param>
    public string SqlType(RelationalColumn column) =>
        column.DateStorage is { } dates
            ? DateSqlType(dates.WithoutZone, dates.Precision)
            : column.IsJsonText
                // The type the store gives a JSON document member: the text is held to being JSON the same way.
                ? SqlType(typeof(System.Text.Json.Nodes.JsonNode))
                : SizedSqlType(column.StoredType, column.Length, column.Precision, column.Scale);

    /// <summary>
    ///     A column's type as DDL declares it: its <see cref="SqlType(RelationalColumn)" /> and, for text the model says how
    ///     to compare, the collation that compares so.
    /// </summary>
    /// <param name="column">The column.</param>
    public string ColumnSqlType(RelationalColumn column) =>
        CollationOf(column) is { } collation ? $"{SqlType(column)} {CollateSql(collation)}" : SqlType(column);

    /// <summary>The collation the model's declaration gives a column, or <c>null</c> when the column takes the database's.</summary>
    /// <param name="column">The column.</param>
    public string? CollationOf(RelationalColumn column) =>
        column.Comparison == Modeling.TextComparison.Store ? null : Collation(column.Comparison);

    /// <summary>
    ///     The collation that compares text as declared, or <c>null</c> when the store compares it so without one
    ///     (PostgreSQL, whose collations all tell apart two texts that differ). Override it to sort by another language's
    ///     rules.
    /// </summary>
    /// <param name="comparison">How text compares; never <see cref="Modeling.TextComparison.Store" />.</param>
    public virtual string? Collation(Modeling.TextComparison comparison) => null;

    /// <summary>A text compared in a collation other than its own, beside one a column declares.</summary>
    /// <param name="text">The rendered text.</param>
    /// <param name="collation">The collation (<see cref="Collation" />).</param>
    internal virtual string Collated(string text, string collation) => $"{text} COLLATE {collation}";

    /// <summary>The clause giving a column its collation, after its type.</summary>
    /// <param name="collation">The collation.</param>
    protected virtual string CollateSql(string collation) => $"COLLATE {collation}";

    /// <summary>
    ///     The DDL type of a date column declared with <c>[DateStorage]</c>: the zone-less type when
    ///     <paramref name="withoutZone" />, the zoned one otherwise, to <paramref name="precision" /> fractional digits of
    ///     a second (<c>-1</c> for the store's own). The base keeps the dialect's plain date type; each dialect spells
    ///     its own.
    /// </summary>
    /// <param name="withoutZone">Whether the column holds the UTC wall time with no zone attached.</param>
    /// <param name="precision">The fractional digits of a second kept, or <c>-1</c>.</param>
    public virtual string DateSqlType(bool withoutZone, int precision) => SqlType(typeof(DateTime));

    /// <summary>
    ///     The DDL type for a type with facets: <c>varchar(n)</c> for sized text, <c>varbinary(n)</c> for sized bytes where
    ///     the store has it, <c>numeric(p,s)</c> for sized decimals, the plain <see cref="SqlType(Type)" /> otherwise. Dialects override the spellings.
    /// </summary>
    /// <param name="type">The stored CLR type.</param>
    /// <param name="length">The maximum length of text, in characters, or of bytes (0 = default).</param>
    /// <param name="precision">The decimal precision (0 = default).</param>
    /// <param name="scale">The decimal scale.</param>
    public virtual string SizedSqlType(Type type, int length, int precision, int scale)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string) && length > 0)
        {
            return SizedTextType(length);
        }

        if (underlying == typeof(byte[]) && length > 0)
        {
            return SizedBinaryType(length);
        }

        if (underlying == typeof(decimal) && precision > 0)
        {
            return $"numeric({precision}, {scale})";
        }

        return SqlType(type);
    }

    /// <summary>
    ///     The sized text type (<c>varchar(n)</c> by default). A dialect gives its unbounded text to a length over what it
    ///     sizes, <see cref="Modeling.FacetAttribute.Unbounded" /> included.
    /// </summary>
    /// <param name="length">The maximum length.</param>
    protected virtual string SizedTextType(int length) => $"varchar({length})";

    /// <summary>
    ///     The type of bytes sized by the model: the dialect's plain one by default, for a store that does not size them
    ///     (PostgreSQL's <c>bytea</c>).
    /// </summary>
    /// <param name="length">The maximum number of bytes.</param>
    protected virtual string SizedBinaryType(int length) => SqlType(typeof(byte[]));

    /// <summary>
    ///     Reduces a type to one spelling, so the type this dialect would emit and the one the catalogue reports
    ///     can be compared without every synonym reading as a difference.
    ///     <para>
    ///         A drift check is only worth running if a clean database is silent. Every store names some types
    ///         more than one way — <c>character varying</c> and <c>varchar</c>, <c>int</c> and <c>integer</c> —
    ///         and comparing the raw strings would report all of them, which teaches people to ignore the report.
    ///         Dialects override this with their own synonyms; the base only strips case and spacing.
    ///     </para>
    /// </summary>
    /// <param name="storedType">A type as written in DDL or reported by the catalogue.</param>
    public virtual string NormalizeStoredType(string storedType)
    {
        var text = storedType.Trim().ToLowerInvariant();
        var open = text.IndexOf('(');
        if (open < 0)
        {
            return Synonym(text);
        }

        var close = text.IndexOf(')', open);
        if (close < 0)
        {
            return Synonym(text);
        }

        // The facet travels separately so the base name can be looked up: numeric(18, 2) -> numeric(18,2).
        var facet = string.Concat(text[(open + 1)..close].Where(character => !char.IsWhiteSpace(character)));
        return $"{Synonym(text[..open].TrimEnd())}({facet}){text[(close + 1)..].Trim()}";
    }

    /// <summary>The one spelling this dialect uses for a type named without its facets.</summary>
    /// <param name="baseType">The lower-cased type name.</param>
    protected virtual string Synonym(string baseType) => baseType;

    /// <summary>
    ///     A query listing every column of the schema in use, as four values in order: the table's name, the
    ///     column's name, its type <b>spelled the way this dialect spells it in DDL</b>, and whether it accepts
    ///     null; then, on a dialect that gives a column a collation (<see cref="Collation" />), the one it has. <c>null</c> when the dialect cannot read its own catalogue, which makes drift unanswerable
    ///     rather than answered wrongly.
    ///     <para>
    ///         Each dialect writes its own, and composes the type in SQL rather than leaving it to be reassembled
    ///         from parts afterwards. Catalogues disagree about where a type's facets live — one keeps the whole
    ///         spelling in a column, another splits length from precision from fractional seconds — and the
    ///         disagreement is far better settled by the store that knows the answer.
    ///     </para>
    /// </summary>
    public virtual string? IntrospectColumnsSql => null;

    /// <summary>The DDL column suffix declaring a database-generated key (e.g. <c>GENERATED BY DEFAULT AS IDENTITY</c>).</summary>
    public abstract string GeneratedKeyDdl { get; }

    /// <summary>
    ///     Builds an INSERT, reading the generated key back when <paramref name="returningKey" /> is supplied
    ///     (<c>RETURNING</c> / <c>OUTPUT INSERTED</c>). The base dialect cannot read keys back — declare a
    ///     client-generated key, or use a dialect that can.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The quoted column list.</param>
    /// <param name="values">The bound value list.</param>
    /// <param name="returningKey">The quoted generated-key column to read back, or <c>null</c>.</param>
    public virtual string InsertSql(string quotedTable, string columns, string values, string? returningKey) =>
        returningKey is null
            ? $"INSERT INTO {quotedTable} ({columns}) VALUES ({values})"
            : throw new NotSupportedException(
                $"{GetType().Name} cannot read a generated key back from an insert; declare a client-generated key instead.");

    /// <summary>Builds an idempotent CREATE TABLE statement.</summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columnsDdl">The column declaration list.</param>
    public virtual string CreateTableSql(string quotedTable, string columnsDdl) =>
        $"CREATE TABLE IF NOT EXISTS {quotedTable} ({columnsDdl})";

    /// <summary>Builds a CREATE INDEX statement (idempotent where the dialect supports it; migration history guards re-runs otherwise).</summary>
    /// <param name="quotedName">The quoted index name.</param>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The quoted key column list (with directions).</param>
    /// <param name="unique">Whether the index enforces uniqueness.</param>
    public virtual string CreateIndexSql(string quotedName, string quotedTable, string columns, bool unique) =>
        CreateIndexSql(quotedName, quotedTable, columns, unique, eQuantic.Core.Data.Migration.IndexMethod.Default, filter: null);

    /// <summary>
    ///     The DDL creating an index with a structure and an optional filtered predicate (already rendered as a
    ///     SQL fragment with inlined literals). The base dialect builds default-structure indexes, filtered or
    ///     not; a method it has no structure for is rejected with guidance.
    /// </summary>
    /// <param name="quotedName">The quoted index name.</param>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The rendered key column list.</param>
    /// <param name="unique">Whether the index enforces uniqueness.</param>
    /// <param name="method">The index structure.</param>
    /// <param name="filter">The rendered partial-index predicate, or <c>null</c>.</param>
    public virtual string CreateIndexSql(string quotedName, string quotedTable, string columns, bool unique,
        eQuantic.Core.Data.Migration.IndexMethod method, string? filter)
    {
        if (method != eQuantic.Core.Data.Migration.IndexMethod.Default)
        {
            throw new NotSupportedException(
                $"{GetType().Name} has no '{method}' index structure; use a default index, or the store's native tooling via Run(...).");
        }

        return $"CREATE {(unique ? "UNIQUE " : string.Empty)}INDEX IF NOT EXISTS {quotedName} ON {quotedTable} ({columns})"
               + (filter is not null ? $" WHERE {filter}" : string.Empty);
    }

    /// <summary>
    ///     Whether a unique index takes two rows whose key is null for the same key (SQL Server). The others keep a null
    ///     apart from every other one, so there a unique index over a member that may be missing is created over the rows
    ///     that have it, and means on this store what it means on them.
    /// </summary>
    public virtual bool UniqueIndexesHoldOneNull => false;

    /// <summary>
    ///     The DDL materializing a model-declared search index (<c>SearchIndex(...)</c> / <c>[SearchIndex]</c>)
    ///     on a text column, in execution order — empty when the dialect has no equivalent structure. The
    ///     declaration never changes semantics (<c>LIKE</c> pushes down regardless); it only changes the plan,
    ///     which is why a dialect without the structure ignores it instead of refusing.
    /// </summary>
    /// <param name="indexName">The unquoted index name (the dialect quotes it).</param>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="quotedColumn">The quoted column.</param>
    public virtual IReadOnlyList<string> SearchIndexSql(string indexName, string quotedTable, string quotedColumn) => [];

    /// <summary>
    ///     Whether the engine has a <b>native bulk-load path</b> for this dialect (PostgreSQL <c>COPY</c>,
    ///     SQL Server <c>SqlBulkCopy</c>, MySQL's bulk loader). <c>BulkInsertAsync</c> refuses on dialects that
    ///     answer <c>false</c> rather than quietly running an ordinary batch — asking for a bulk load and
    ///     getting row-by-row inserts is exactly the kind of silent cost this engine does not ship.
    /// </summary>
    public virtual bool SupportsBulkInsert => false;

    /// <summary>
    ///     Bulk-loads rows through the store's native mechanism. Implemented by the dialects that declare
    ///     <see cref="SupportsBulkInsert" />; each row carries the column values in <paramref name="columns" />
    ///     order, already converted to their stored form by the engine.
    /// </summary>
    /// <param name="connection">The open connection (inside the caller's transaction, when there is one).</param>
    /// <param name="transaction">The ambient transaction, or <c>null</c>.</param>
    /// <param name="quotedTable">The quoted target table.</param>
    /// <param name="columns">The target columns, in the order each row's values arrive.</param>
    /// <param name="rows">The rows to load.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows loaded.</returns>
    public virtual Task<long> BulkInsertAsync(DbConnection connection, DbTransaction? transaction, string quotedTable,
        IReadOnlyList<RelationalColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} has no native bulk-load path; stage the entities and Commit() — the flush already " +
            "batches them into one round trip.");

    // -------------------------------------------------------------- write outcomes

    /// <summary>
    ///     The <see cref="Data.Repository.DuplicateKeyException" /> for a driver exception that says a key or a unique key
    ///     is taken, carrying the constraint or index the store named and the driver's exception as its inner one;
    ///     <c>null</c> for any other failure. Each dialect reads its own driver's code.
    /// </summary>
    /// <param name="exception">The driver's exception.</param>
    public virtual Data.Repository.DuplicateKeyException? DuplicateKey(Exception exception) => null;

    /// <summary>
    ///     Whether the exception says the statement names a table the database does not have, by the driver's own code. A
    ///     table the account may not read is another failure, on every engine that tells the two apart.
    /// </summary>
    /// <param name="exception">The driver's exception.</param>
    public virtual bool IsMissingTable(Exception exception) => false;

    /// <summary>
    ///     Whether the exception is a deadlock (or a lock wait the store gave up on), after which the store rolled the
    ///     transaction back and the same work can run again. The locking-read upsert retries on it.
    /// </summary>
    /// <param name="exception">The driver's exception.</param>
    public virtual bool IsDeadlock(Exception exception) => false;

    /// <summary>The most parameters one statement may bind (the engine splits batches below it).</summary>
    public virtual int MaxParameters => 30000;

    /// <summary>The most rows one <c>INSERT … VALUES</c> may carry.</summary>
    public virtual int MaxRowsPerInsert => 1000;

    /// <summary>
    ///     Whether an upsert is one statement (<see cref="UpsertSql" />): <c>INSERT … ON CONFLICT</c> on PostgreSQL,
    ///     <c>MERGE</c> on SQL Server. Without one, the engine reads the target under a lock in a transaction and
    ///     then inserts or updates it, retrying when it loses a race — what MySQL and MariaDB need, since their
    ///     <c>ON DUPLICATE KEY UPDATE</c> fires on any unique key and cannot be told which one is the target.
    /// </summary>
    public virtual bool UpsertsInOneStatement => false;

    /// <summary>
    ///     Whether an upsert's conflict filter names a partial unique index by its predicate, which the store matches with the
    ///     index's own (PostgreSQL's <c>ON CONFLICT … WHERE</c>), rather than testing the row the upsert finds. The filter
    ///     then has to imply the predicate the index was created with, in the form it was written in at the time.
    /// </summary>
    public virtual bool ConflictFilterNamesIndex => false;

    /// <summary>How the update of an upsert (<see cref="UpsertSql" />) refers to the existing row's columns.</summary>
    /// <param name="quotedTable">The quoted table.</param>
    public virtual string UpsertExistingRow(string quotedTable) => quotedTable;

    /// <summary>
    ///     The statement that inserts a row or, when a row matches it on the target columns, updates that row, and
    ///     returns the row as stored — for a dialect that <see cref="UpsertsInOneStatement" />.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="insertColumns">The quoted columns the insert writes.</param>
    /// <param name="insertValues">Their bound values' markers.</param>
    /// <param name="targetColumns">The quoted columns identifying the target row.</param>
    /// <param name="targetValues">Their bound values' markers.</param>
    /// <param name="conflictFilter">The rendered predicate restricting the target, or <c>null</c>.</param>
    /// <param name="assignments">The update's <c>column = value</c> fragments (never empty).</param>
    /// <param name="returning">The quoted columns to return.</param>
    public virtual string UpsertSql(string quotedTable, IReadOnlyList<string> insertColumns, IReadOnlyList<string> insertValues,
        IReadOnlyList<string> targetColumns, IReadOnlyList<string> targetValues, string? conflictFilter,
        IReadOnlyList<string> assignments, IReadOnlyList<string> returning) =>
        throw new NotSupportedException($"{GetType().Name} upserts with a locking read, not one statement.");

    /// <summary>
    ///     What the insert of a one-statement upsert (<see cref="UpsertSql" />) writes into a store-generated key the upsert
    ///     targets, or <c>null</c> when the statement finds the target without writing the key (SQL Server's <c>MERGE</c>
    ///     matches its source). An upsert on a generated key updates the row holding the entity's key and, when no row holds
    ///     it, inserts a row the store numbers, as an insert of a new entity does: the entity's key is never written into a
    ///     new row, where it could later collide with a number the store hands out.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="key">The generated key column.</param>
    /// <param name="value">The bound marker of the entity's key.</param>
    public virtual string? GeneratedKeyUpsertValue(string quotedTable, RelationalColumn key, string value) => null;

    /// <summary>
    ///     Whether an upsert that reads its target first (a dialect that does not <see cref="UpsertsInOneStatement" />)
    ///     takes a named lock on its target (<see cref="NamedLocks" />) before its first read, held until the end of the
    ///     transaction it runs in: upserts of one target then run one after the other, and upserts of targets whose lock
    ///     names differ never wait for each other's lock. MySQL and MariaDB need it, since three or more inserts of one
    ///     key that is not there yet can deadlock in InnoDB, which rolls back a whole transaction to break it. The lock
    ///     is named by the table and the target's values, a text value keyed as its column compares it
    ///     (<see cref="UpsertTargetKeysSql" />).
    /// </summary>
    public virtual bool LocksUpsertTargets => false;

    /// <summary>
    ///     For a dialect that <see cref="LocksUpsertTargets" />: the statement answering one row, whose first value is how
    ///     long the upsert waits for its target's lock, in seconds (NULL waits until it is cancelled), followed, for each
    ///     text value of the target, by a key that is the same for every two values the column compares equal, so that
    ///     those values take one lock however they are written (a key may also be shared by values the column tells
    ///     apart, which then merely wait for each other).
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="quotedColumns">The quoted columns of the target's text values, in order (possibly none).</param>
    /// <param name="parameters">Their bound values' markers, in the same order.</param>
    public virtual string UpsertTargetKeysSql(string quotedTable, IReadOnlyList<string> quotedColumns, IReadOnlyList<string> parameters) =>
        throw new NotSupportedException($"{GetType().Name} takes no lock on an upsert's target.");

    /// <summary>
    ///     The statement that inserts the rows and leaves out the ones whose key or unique key is taken, answering the
    ///     number inserted as a scalar; <c>null</c> when the dialect inserts row by row, discarding only duplicate-key
    ///     errors.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The quoted column list.</param>
    /// <param name="rows">Each row's bound value list.</param>
    public virtual string? InsertSkippingDuplicatesSql(string quotedTable, string columns, IReadOnlyList<string> rows) => null;

    /// <summary>
    ///     The <c>UPDATE</c> that returns the rows it wrote (<c>RETURNING</c>, <c>OUTPUT INSERTED</c>); <c>null</c>
    ///     when the dialect has none for an update, and the engine locks the matching rows, updates them and reads them
    ///     back in one transaction.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="set">The rendered <c>SET</c> list.</param>
    /// <param name="where">The rendered predicate.</param>
    /// <param name="returning">The quoted columns to return.</param>
    public virtual string? UpdateReturningSql(string quotedTable, string set, string where, IReadOnlyList<string> returning) => null;

    /// <summary>
    ///     The longest identifier the engine keeps whole (PostgreSQL truncates past 63 characters, MySQL refuses past 64).
    ///     The model refuses a constraint name longer than this when it is built.
    /// </summary>
    public virtual int MaxIdentifierLength => int.MaxValue;

    /// <summary>
    ///     Whether DDL takes part in a transaction (PostgreSQL, SQL Server): the migration runner then applies each
    ///     migration and records it in one, so a migration that fails leaves none of its steps applied. <c>false</c> where
    ///     DDL commits implicitly (MySQL, MariaDB), and each step takes effect as it runs.
    /// </summary>
    public virtual bool TransactionalDdl => false;

    /// <summary>
    ///     How a migration that failed runs again where its steps stay (MySQL, MariaDB); <c>null</c> where each step is made
    ///     as it is declared.
    /// </summary>
    internal virtual Migration.SqlRepeatableSteps? RepeatableSteps => null;

    /// <summary>
    ///     The statement that runs what a transaction left for its commit (PostgreSQL's deferred constraints), so it takes
    ///     the migration's timeout: a commit takes the connection string's. <c>null</c> where a commit has no such work.
    /// </summary>
    internal virtual string? DeferredChecksSql => null;

    /// <summary>The query a health check runs to learn whether the database answers.</summary>
    public virtual string HealthCheckSql => "SELECT 1";

    /// <summary>The clause appended to a <c>SELECT</c> that locks the rows it reads until the transaction ends.</summary>
    public virtual string ForUpdateClause => " FOR UPDATE";

    /// <summary>
    ///     What follows the table of a locking read (<c>QueryOptions.ForUpdate</c>): nothing where the lock is a clause at
    ///     the end of the statement, a table hint where it is one (SQL Server).
    /// </summary>
    /// <param name="skipLocked">Whether the read leaves out the rows another transaction holds.</param>
    public virtual string RowLockTableHint(bool skipLocked) => string.Empty;

    /// <summary>
    ///     The clause that ends a locking read (<c>QueryOptions.ForUpdate</c>), after its paging: <c>FOR UPDATE</c>, with
    ///     <c>SKIP LOCKED</c> to leave out the rows another transaction holds.
    /// </summary>
    /// <param name="skipLocked">Whether the read leaves out the rows another transaction holds.</param>
    public virtual string RowLockClause(bool skipLocked) => skipLocked ? " FOR UPDATE SKIP LOCKED" : " FOR UPDATE";

    /// <summary>
    ///     How this engine takes a named lock (<c>ILockingUnitOfWork.AcquireLockAsync</c>), or <c>null</c> when it has
    ///     no lock of its own: the unit of work then refuses, rather than imitate one with a table.
    /// </summary>
    public virtual SqlNamedLocks? NamedLocks => null;

    /// <summary>The DDL adding a column to an existing table (added nullable, matching create-table semantics).</summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="quotedColumn">The quoted column.</param>
    /// <param name="sqlType">The column's SQL type.</param>
    public virtual string AddColumnSql(string quotedTable, string quotedColumn, string sqlType) =>
        $"ALTER TABLE {quotedTable} ADD {quotedColumn} {sqlType}";

    /// <summary>The DDL dropping a column from an existing table.</summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="quotedColumn">The quoted column.</param>
    public virtual string DropColumnSql(string quotedTable, string quotedColumn) =>
        $"ALTER TABLE {quotedTable} DROP COLUMN {quotedColumn}";

    /// <summary>The DDL adding a foreign key to a table that exists, referencing another table's key.</summary>
    /// <param name="quotedTable">The quoted referencing table.</param>
    /// <param name="quotedName">The quoted constraint name.</param>
    /// <param name="quotedColumn">The quoted referencing column.</param>
    /// <param name="quotedPrincipal">The quoted referenced table.</param>
    /// <param name="quotedKey">The quoted referenced key column.</param>
    /// <param name="onDelete">What deleting a referenced row does.</param>
    public virtual string AddForeignKeySql(string quotedTable, string quotedName, string quotedColumn, string quotedPrincipal,
        string quotedKey, OnDelete onDelete) =>
        $"ALTER TABLE {quotedTable} ADD {ForeignKeySql(quotedName, quotedColumn, quotedPrincipal, quotedKey, onDelete)}";

    /// <summary>A foreign key as a constraint of its table, in the table's own statement or added to it.</summary>
    /// <param name="quotedName">The quoted constraint name.</param>
    /// <param name="quotedColumn">The quoted referencing column.</param>
    /// <param name="quotedPrincipal">The quoted referenced table.</param>
    /// <param name="quotedKey">The quoted referenced key column.</param>
    /// <param name="onDelete">What deleting a referenced row does.</param>
    internal string ForeignKeySql(string quotedName, string quotedColumn, string quotedPrincipal, string quotedKey, OnDelete onDelete) =>
        $"CONSTRAINT {quotedName} FOREIGN KEY ({quotedColumn}) " +
        $"REFERENCES {quotedPrincipal} ({quotedKey}) ON DELETE {OnDeleteSql(onDelete)}";

    /// <summary>How the dialect spells a delete rule.</summary>
    /// <param name="onDelete">The rule.</param>
    protected virtual string OnDeleteSql(OnDelete onDelete) => onDelete switch
    {
        OnDelete.Cascade => "CASCADE",
        OnDelete.SetNull => "SET NULL",
        OnDelete.Restrict => "RESTRICT",
        _ => "NO ACTION",
    };

    /// <summary>Renames a column (both names unquoted: the dialect quotes them as its statement needs).</summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="column">The current name.</param>
    /// <param name="target">The new name.</param>
    public virtual string RenameColumnSql(string quotedTable, string column, string target) =>
        $"ALTER TABLE {quotedTable} RENAME COLUMN {Quote(column)} TO {Quote(target)}";

    /// <summary>
    ///     The DDL renaming a table. The target arrives unquoted because not every dialect renames with a
    ///     statement — SQL Server calls a procedure, and its second argument is a bare name.
    /// </summary>
    /// <param name="quotedTable">The quoted table, as it is now.</param>
    /// <param name="target">The name it takes, unquoted.</param>
    public virtual string RenameTableSql(string quotedTable, string target) =>
        $"ALTER TABLE {quotedTable} RENAME TO {Quote(target)}";

    /// <summary>The DDL dropping a table, and everything that depended on it.</summary>
    /// <param name="quotedTable">The quoted table.</param>
    public virtual string DropTableSql(string quotedTable) =>
        $"DROP TABLE {quotedTable}";

    /// <summary>
    ///     Renders a value as an inline SQL literal — DDL (a filtered index's predicate) cannot carry bind
    ///     parameters, and an upsert's conflict filter names that predicate, which the store matches when it plans the
    ///     statement. Values a dialect cannot inline are rejected with guidance.
    /// </summary>
    /// <param name="value">The value (already normalized by <see cref="BindValue" />).</param>
    public virtual string Literal(object? value) => value switch
    {
        null => "NULL",
        string text => "'" + text.Replace("'", "''") + "'",
        // A JSON text column's default: its text, as a literal every JSON column takes as JSON input.
        JsonText json => TextLiteral(json.Value),
        bool flag => flag ? "TRUE" : "FALSE",
        Guid guid => $"'{guid}'",
        DateTime dateTime => $"'{dateTime:yyyy-MM-dd HH:mm:ss.fffffff}'",
        DateTimeOffset moment => $"'{moment.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", global::System.Globalization.CultureInfo.InvariantCulture)}'",
        // An enum stored as its labels compares with its label; any other enum is stored as its number.
        Enum enumValue => NativeEnumOf(enumValue.GetType()) is not null
            ? TextLiteral(Modeling.EnumLabels.Label(enumValue))
            : Convert.ToInt64(enumValue, global::System.Globalization.CultureInfo.InvariantCulture)
                .ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        global::System.IFormattable number => number.ToString(null, global::System.Globalization.CultureInfo.InvariantCulture)!,
        _ => throw new NotSupportedException(
            $"Cannot inline a '{value.GetType().Name}' literal into DDL; simplify the filtered-index predicate."),
    };

    /// <summary>A value as <see cref="Literal" /> wrote it in an earlier version, which an index created then still holds.</summary>
    /// <param name="value">The value.</param>
    internal virtual string FormerLiteral(object? value) => Literal(value);

    /// <summary>
    ///     Whether the dialect, having no array columns, stores a member that is a list of scalars
    ///     (<c>List&lt;string&gt;</c>, <c>Guid[]</c>) as a JSON array in its JSON column. A dialect that says so renders
    ///     <see cref="CollectionContains" /> over one.
    /// </summary>
    public virtual bool StoresListsAsJson => false;

    /// <summary>
    ///     The text a membership test over a JSON list binds for the element it looks for: its JSON (<c>"vip"</c> in its
    ///     quotes, <c>5</c>), exactly as the list was written with it, or whatever form of it
    ///     <see cref="CollectionContains" /> compares.
    /// </summary>
    /// <param name="json">The element's JSON.</param>
    public virtual string ListItem(string json) => json;

    /// <summary>
    ///     Renders a collection-membership test (<c>member CONTAINS value</c> / <c>CONTAINS KEY</c>) for stores
    ///     with native collection columns, or with lists stored as JSON (<see cref="StoresListsAsJson" />); the base
    ///     dialect cannot express it (the clause degrades to residual). A null list has to answer NULL, so that neither
    ///     the test nor its negation matches it.
    /// </summary>
    /// <param name="column">The quoted column.</param>
    /// <param name="parameter">The bound value's parameter marker.</param>
    /// <param name="key">Whether the test targets a map key.</param>
    public virtual string CollectionContains(string column, string parameter, bool key) =>
        throw new NotSupportedException($"{GetType().Name} has no native collection membership; the clause runs client-side.");

    /// <summary>Renders a row-wise tuple comparison; the base dialect cannot express it.</summary>
    /// <param name="columns">The quoted columns.</param>
    /// <param name="op">The comparison operator.</param>
    /// <param name="parameters">The bound values' parameter markers.</param>
    public virtual string TupleComparison(IReadOnlyList<string> columns, ComparisonOperator op, IReadOnlyList<string> parameters) =>
        throw new NotSupportedException($"{GetType().Name} has no native tuple comparison; the clause runs client-side.");

    /// <summary>
    ///     Whether a member of this CLR type maps as a <b>document column</b>. Every dialect stores a JSON member
    ///     (<c>JsonDocument</c>, <c>JsonElement</c>, <c>JsonNode</c>) in its own JSON form; a dialect may add more
    ///     (PostgreSQL: scalar-keyed dictionaries as <c>jsonb</c>).
    /// </summary>
    /// <param name="type">The member's CLR type.</param>
    public virtual bool IsDocumentColumn(Type type) => Modeling.JsonMembers.Is(type);

    private readonly Dictionary<Type, RelationalNativeEnum> _nativeEnums = [];

    /// <summary>
    ///     Declares an enum stored as its labels (<see cref="Modeling.EnumTypeAttribute" /> or
    ///     <c>Enum&lt;TEnum&gt;(...)</c>): each dialect gives it its own column (<see cref="EnumSqlType" />) and
    ///     binds its values as labels (<see cref="BindValue" />).
    /// </summary>
    /// <param name="declaration">The enum, its stored type name and labels.</param>
    public void DeclareNativeEnum(RelationalNativeEnum declaration)
    {
        if (_nativeEnums.TryGetValue(declaration.EnumType, out var declared)
            && !string.Equals(declared.StoredName, declaration.StoredName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"'{declaration.EnumType.Name}' is already declared stored as labels under \"{declared.StoredName}\", " +
                $"and cannot also be \"{declaration.StoredName}\".");
        }

        _nativeEnums[declaration.EnumType] = declaration;
    }

    /// <summary>The enums declared stored as their labels.</summary>
    public IReadOnlyCollection<RelationalNativeEnum> NativeEnums => _nativeEnums.Values;

    /// <summary>The declaration of <paramref name="type" /> (nullable unwrapped) when it is stored as its labels.</summary>
    /// <param name="type">A CLR type.</param>
    public RelationalNativeEnum? NativeEnumOf(Type type) =>
        _nativeEnums.GetValueOrDefault(Nullable.GetUnderlyingType(type) ?? type);

    /// <summary>
    ///     The column type of an enum stored as its labels. Text wide enough for its longest label by default,
    ///     restricted to the labels by <see cref="CheckConstraintSql" />; a dialect with enum types overrides it.
    /// </summary>
    /// <param name="declaration">The enum.</param>
    public virtual string EnumSqlType(RelationalNativeEnum declaration) =>
        SizedTextType(Math.Max(1, declaration.Labels.Values.Max(label => label.Length)));

    /// <summary>Whether <see cref="EnumSqlType" /> already restricts the column to the labels (an enum type does).</summary>
    public virtual bool EnumTypeRestrictsLabels => false;

    /// <summary>
    ///     The column-level <c>CHECK</c> a column carries, or <c>null</c>: by default, an enum stored as text is held
    ///     to its labels. A dialect adds its own (SQL Server: a JSON member's text must be JSON).
    /// </summary>
    /// <param name="quotedColumn">The quoted column.</param>
    /// <param name="column">The column.</param>
    public virtual string? CheckConstraintSql(string quotedColumn, RelationalColumn column) =>
        !EnumTypeRestrictsLabels && NativeEnumOf(column.StoredType) is { } native
            ? $"CHECK ({quotedColumn} IN ({string.Join(", ", native.Labels.Values.Select(TextLiteral))}))"
            : null;

    /// <summary>
    ///     The value of an added column's <c>DEFAULT</c>, from its literal: the literal itself, where the store takes one
    ///     for every type.
    /// </summary>
    /// <param name="column">The column.</param>
    /// <param name="literal">The default value as the dialect's literal (<see cref="Literal" />).</param>
    public virtual string DefaultSql(RelationalColumn column, string literal) => literal;

    /// <summary>A text literal (quotes doubled), for DDL that cannot take parameters.</summary>
    /// <param name="text">The text.</param>
    public virtual string TextLiteral(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>
    ///     The DDL creating an enum type when it does not exist yet, or <c>null</c> when the dialect has none. A
    ///     type that exists is left as it is: a migration adds nothing to it and removes nothing from it.
    /// </summary>
    /// <param name="declaration">The enum.</param>
    public virtual string? CreateEnumTypeSql(RelationalNativeEnum declaration) => null;

    /// <summary>
    ///     Makes the driver read the store's types again after a migration created some (an enum type the
    ///     data source looked for before it existed). Nothing to do by default.
    /// </summary>
    /// <param name="connection">The migration's open connection.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public virtual Task ReloadTypesAsync(System.Data.Common.DbConnection connection, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    ///     How the store fills a store-generated column, as the DDL after its type: <c>NOT NULL</c> (the store always
    ///     gives it a value) and then the declared default, the dialect's sequence, or the dialect's clock.
    /// </summary>
    /// <param name="table">The table's stored name, unquoted.</param>
    /// <param name="column">The column.</param>
    public string StoreGeneratedDdl(string table, RelationalColumn column) =>
        " NOT NULL " + (column.StoreDefaultSql is { } defaultSql
            ? "DEFAULT " + defaultSql
            : column.StoreValue == Modeling.StoreValue.Sequence
                ? SequenceDdl(table, column)
                : "DEFAULT " + ClockSql(column.StoredType));

    /// <summary>The DDL after <c>NOT NULL</c> that numbers a store-generated integral column (an identity by default).</summary>
    /// <param name="table">The table's stored name, unquoted.</param>
    /// <param name="column">The column.</param>
    public virtual string SequenceDdl(string table, RelationalColumn column) => GeneratedKeyDdl;

    /// <summary>What has to exist before a table with this store-generated column is created (a sequence object).</summary>
    /// <param name="table">The table's stored name, unquoted.</param>
    /// <param name="column">The column.</param>
    public virtual IReadOnlyList<string> StoreGeneratedPrerequisiteSql(string table, RelationalColumn column) => [];

    /// <summary>The expression for the store's clock, in UTC, as a default for a column of <paramref name="type" />.</summary>
    /// <param name="type">The column's CLR type (<c>DateTime</c> or <c>DateTimeOffset</c>).</param>
    public abstract string ClockSql(Type type);

    /// <summary>
    ///     Whether an insert can hand values the store assigned back to the caller (<c>RETURNING</c>,
    ///     <c>OUTPUT INSERTED</c>, or a read of the row by its key in the same batch): what a database-generated
    ///     key and a store-generated column need.
    /// </summary>
    public virtual bool ReadsBackInsertedValues => false;

    /// <summary>
    ///     Whether the dialect reads inserted values back by reading the row by its key after the insert (no
    ///     <c>RETURNING</c>): the insert is then handed its key predicate. Such a dialect reads back a generated key
    ///     through <see cref="LastGeneratedKeySql" />, and none without it.
    /// </summary>
    public virtual bool ReadsBackByKey => false;

    /// <summary>
    ///     The expression for the key the last insert on the connection generated (<c>LAST_INSERT_ID()</c>), for a dialect
    ///     that <see cref="ReadsBackByKey" />, or <c>null</c> where the store has none.
    /// </summary>
    public virtual string? LastGeneratedKeySql => null;

    /// <summary>
    ///     Whether the store numbers one column per table (<c>AUTO_INCREMENT</c>), so that a generated key leaves none for a
    ///     store-generated member that is numbered too.
    /// </summary>
    public virtual bool NumbersOneColumnPerTable => false;

    /// <summary>
    ///     Builds an INSERT that reads back every column in <paramref name="returning" />, in order: a generated
    ///     key first, then the store-generated columns. With none it is a plain INSERT, and with one it is
    ///     <see cref="InsertSql(string, string, string, string?)" />; a dialect that reads back several overrides it.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="columns">The quoted column list.</param>
    /// <param name="values">The bound value list.</param>
    /// <param name="returning">The quoted columns to read back.</param>
    /// <param name="keyPredicate">The row's key predicate, for a dialect that <see cref="ReadsBackByKey" />.</param>
    public virtual string InsertSql(string quotedTable, string columns, string values, IReadOnlyList<string> returning,
        string? keyPredicate = null) =>
        returning.Count switch
        {
            0 => InsertSql(quotedTable, columns, values, (string?)null),
            1 => InsertSql(quotedTable, columns, values, returning[0]),
            _ => throw new NotSupportedException(
                $"{GetType().Name} cannot read several values back from an insert; declare client-assigned values instead."),
        };

    /// <summary>
    ///     The CLR type a bulk loader declares for a column: the stored type, except where a value is bound in
    ///     another form (an enum stored as its labels, a JSON member and a list stored as JSON are bound as text).
    /// </summary>
    /// <param name="column">The column.</param>
    public virtual Type BoundType(RelationalColumn column)
    {
        var stored = Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType;
        return column.IsJsonText || NativeEnumOf(stored) is not null || Modeling.JsonMembers.Is(stored) ? typeof(string) : stored;
    }

    /// <summary>
    ///     What a null written to a column of the given stored type binds as: <c>null</c> by default. A dialect whose driver
    ///     types a bare null as text, and whose store takes no text for the column, gives the driver's own typed null.
    /// </summary>
    /// <param name="storedType">The column's stored CLR type.</param>
    public virtual object? NullValue(Type storedType) => null;

    /// <summary>A column's stored value on its way to being written: itself, or the null the column takes.</summary>
    internal object? Written(RelationalColumn column, object? stored) => stored ?? NullValue(column.StoredType);

    /// <summary>
    ///     Configures a just-created parameter for a bound value — the hook a dialect uses to type values its
    ///     driver cannot infer (e.g. a dictionary into a <c>jsonb</c> parameter). The base dialect does nothing.
    /// </summary>
    /// <param name="parameter">The parameter (its name and value are already set).</param>
    /// <param name="value">The bound value.</param>
    public virtual void ConfigureParameter(System.Data.Common.DbParameter parameter, object? value)
    {
    }

    /// <summary>Renders a collection-mutating SET fragment (<c>col = col + items</c>), for stores with collection columns.</summary>
    /// <param name="column">The quoted column.</param>
    /// <param name="parameter">The bound items' parameter marker.</param>
    /// <param name="remove">Whether the items are removed instead of added.</param>
    /// <param name="prepend">Whether added items go at the front.</param>
    public virtual string CollectionMutation(string column, string parameter, bool remove, bool prepend) =>
        throw new NotSupportedException($"{GetType().Name} has no native collection columns; load the rows and Modify them instead.");

    /// <summary>The DDL altering a column's type (a dialect may need a cast clause).</summary>
    public virtual string AlterColumnType(string quotedTable, string quotedColumn, string sqlType) =>
        $"ALTER TABLE {quotedTable} ALTER COLUMN {quotedColumn} TYPE {sqlType}";

    /// <summary>
    ///     The DDL altering a column's type and keeping whether it accepts null. The base statement leaves that alone; where
    ///     altering a column states the whole of it (SQL Server, MySQL, MariaDB), the dialect says it again, or a required
    ///     column would accept null from then on.
    /// </summary>
    /// <param name="quotedTable">The quoted table.</param>
    /// <param name="quotedColumn">The quoted column.</param>
    /// <param name="sqlType">The column's new type.</param>
    /// <param name="required">Whether the column is <c>NOT NULL</c>.</param>
    public virtual string AlterColumnType(string quotedTable, string quotedColumn, string sqlType, bool required) =>
        AlterColumnType(quotedTable, quotedColumn, sqlType);

    /// <summary>
    ///     Converts a value before binding: an enum stored as its labels binds as its label, and a JSON member as its
    ///     JSON text. A dialect adds its own coercions (or passes those through to a driver that maps them).
    /// </summary>
    public virtual object? BindValue(object? value) => value switch
    {
        // A zone-less date binds as the wall time it holds, with no kind for the driver to read a zone from.
        ZonelessDate zoneless => DateTime.SpecifyKind(zoneless.Value, DateTimeKind.Unspecified),
        // JSON text binds as the text, which a JSON column takes as it is (MySQL's JSON, SQL Server's checked text).
        JsonText json => json.Value,
        Enum enumValue when NativeEnumOf(enumValue.GetType()) is not null => Modeling.EnumLabels.Label(enumValue),
        _ when Modeling.JsonMembers.IsValue(value) => Modeling.JsonMembers.Text(value),
        _ => value,
    };

    private static string SnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (char.IsUpper(character))
            {
                if (index > 0 && (char.IsLower(name[index - 1]) || (index + 1 < name.Length && char.IsLower(name[index + 1]))))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(character));
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}
