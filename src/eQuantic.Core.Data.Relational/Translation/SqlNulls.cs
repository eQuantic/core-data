using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>What a test answers for the rows where a null leaves SQL without an answer.</summary>
internal enum NullAnswer
{
    /// <summary>Unknown, as SQL leaves it: a <c>WHERE</c> reads it as false, so nothing has to be said.</summary>
    Unknown,

    /// <summary>
    ///     False, as C# answers it. A test under a <c>NOT</c> has to say so, since the negation of unknown is unknown too,
    ///     and the row C# keeps would be left out.
    /// </summary>
    Fails,

    /// <summary>True: the negation of an ordered comparison, which C# answers false to for a null.</summary>
    Holds,
}

/// <summary>C#'s null semantics for a test whose operands the store reads or computes.</summary>
internal static class SqlNulls
{
    /// <summary>
    ///     A comparison that also holds when a side that can be null is: the negation of an ordered one, which C# answers
    ///     false to for a null.
    /// </summary>
    public static string OrNull(string comparison, params (string Sql, bool Nullable)[] sides)
    {
        var nulls = sides.Where(side => side.Nullable).Select(side => $"{side.Sql} IS NULL").ToList();
        return nulls.Count == 0 ? comparison : $"({comparison} OR {string.Join(" OR ", nulls)})";
    }

    /// <summary>A test that is false, and not unknown, when a side that can be null is.</summary>
    public static string AndNotNull(string test, params (string Sql, bool Nullable)[] sides)
    {
        var nulls = sides.Where(side => side.Nullable).Select(side => $"{side.Sql} IS NOT NULL").ToList();
        return nulls.Count == 0 ? test : $"({test} AND {string.Join(" AND ", nulls)})";
    }

    /// <summary>A test with the answer a null gives it said for each side that can be null.</summary>
    public static string Answered(string test, NullAnswer nulls, params (string Sql, bool Nullable)[] sides) => nulls switch
    {
        NullAnswer.Fails => AndNotNull(test, sides),
        NullAnswer.Holds => OrNull(test, sides),
        _ => test,
    };

    /// <summary>
    ///     A test that is false where the store cannot decide it, for one whose null has no column to name: a function's own
    ///     answer, or a subquery's, which naming again would run again.
    /// </summary>
    public static string Decided(string test) => $"CASE WHEN {test} THEN 1 ELSE 0 END = 1";

    /// <summary>The enum a column holds the labels of, or <c>null</c>.</summary>
    public static Type? Labels(SqlDialect dialect, RelationalColumn column) =>
        column.Converter is null && dialect.NativeEnumOf(column.StoredType) is { } native ? native.EnumType : null;

    /// <summary>The enum a column holds as a text, its labels or what a converter writes, whose order is not its members'; or <c>null</c>.</summary>
    public static Type? EnumAsText(SqlDialect dialect, RelationalColumn column) =>
        Labels(dialect, column) ?? (column.Converter?.StoredType == typeof(string) && Underlying(column.Property.PropertyType) is { IsEnum: true } converted ? converted : null);

    /// <summary>
    ///     Refuses to compare what is not stored in one form: a converter's scalar, an enum's label, a list's JSON or a date
    ///     without its zone with anything but another of the same, and any text by its order when the member is not text: the
    ///     labels of an enum do not order as its members do, nor "9" and "10" as the numbers.
    ///     Two members of one type that convert to one type are in one form: a converter is code, which nothing compares, and
    ///     a type kept two ways in one table is what a model does not do.
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="left">The column on the left, or <c>null</c> for a value the store computes.</param>
    /// <param name="op">The comparison.</param>
    /// <param name="right">The column on the right, or <c>null</c> for a value the store computes.</param>
    public static void RequireComparable(SqlDialect dialect, RelationalColumn? left, ComparisonOperator op, RelationalColumn? right)
    {
        if (Equals(Form(dialect, left), Form(dialect, right)) && left is not { IsJsonList: true } && right is not { IsJsonList: true }
            && !(EnumOrder.IsOrdered(op) && (IsText(dialect, left) || IsText(dialect, right))))
        {
            return;
        }

        throw new NotSupportedException(
            $"{string.Join(" and ", new[] { left, right }.OfType<RelationalColumn>().Select(column => $"'{column.Property.Name}'").Distinct())} " +
            "is not stored in a form the store can compare as the member's value.");
    }

    /// <summary>Whether a column holds as text a member that is not: an enum's labels, or what a converter makes of a value.</summary>
    private static bool IsText(SqlDialect dialect, RelationalColumn? column) =>
        column is not null && (Labels(dialect, column) is not null
                               || (column.Converter is { } converter && converter.StoredType == typeof(string) && column.Property.PropertyType != typeof(string)));

    /// <summary>What a column's values are stored as, when that is not the member's value: equal for two columns whose values compare as they are.</summary>
    private static object? Form(SqlDialect dialect, RelationalColumn? column)
    {
        if (column is null)
        {
            return null;
        }

        // A declared date is one more date where the store keeps every one of them the same way.
        if (column.DateStorage is { } dates)
        {
            var stored = dialect.DateSqlType(dates.WithoutZone, -1);
            return stored == dialect.SqlType(typeof(DateTime)) ? null : stored;
        }

        return column.Converter is { } converter
            ? (Underlying(column.Property.PropertyType), Underlying(converter.StoredType))
            : Labels(dialect, column);
    }

    private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    /// <summary>Compares two operands with C#'s null semantics: <c>null == null</c> holds, <c>null != x</c> holds.</summary>
    public static string Compare(string left, bool leftNullable, ComparisonOperator op, string right, bool rightNullable) => op switch
    {
        ComparisonOperator.Equal when leftNullable && rightNullable =>
            $"({left} = {right} OR ({left} IS NULL AND {right} IS NULL))",
        ComparisonOperator.Equal => $"{left} = {right}",
        ComparisonOperator.NotEqual when leftNullable && rightNullable =>
            $"({left} <> {right} OR ({left} IS NULL AND {right} IS NOT NULL) OR ({left} IS NOT NULL AND {right} IS NULL))",
        ComparisonOperator.NotEqual when leftNullable => $"({left} <> {right} OR {left} IS NULL)",
        ComparisonOperator.NotEqual when rightNullable => $"({left} <> {right} OR {right} IS NULL)",
        ComparisonOperator.NotEqual => $"{left} <> {right}",
        ComparisonOperator.GreaterThan => $"{left} > {right}",
        ComparisonOperator.GreaterThanOrEqual => $"{left} >= {right}",
        ComparisonOperator.LessThan => $"{left} < {right}",
        _ => $"{left} <= {right}",
    };

    /// <summary>
    ///     <see cref="Compare" />, false and not unknown wherever C# answers false, for a comparison under a <c>NOT</c>: two
    ///     sides that can be null are unequal when one of them is.
    /// </summary>
    public static string CompareDecided(string left, bool leftNullable, ComparisonOperator op, string right, bool rightNullable)
    {
        var both = leftNullable && rightNullable;
        return op switch
        {
            ComparisonOperator.Equal when both =>
                $"(({left} = {right} AND {left} IS NOT NULL AND {right} IS NOT NULL) OR ({left} IS NULL AND {right} IS NULL))",
            ComparisonOperator.NotEqual when both =>
                $"(({left} <> {right} AND {left} IS NOT NULL AND {right} IS NOT NULL)" +
                $" OR ({left} IS NULL AND {right} IS NOT NULL) OR ({left} IS NOT NULL AND {right} IS NULL))",
            // Compare already answers for the one side that can be null.
            ComparisonOperator.NotEqual => Compare(left, leftNullable, op, right, rightNullable),
            _ => AndNotNull(Compare(left, leftNullable, op, right, rightNullable), (left, leftNullable), (right, rightNullable)),
        };
    }

    /// <summary>
    ///     Whether a column can hold null: a nullable value type, or a reference type its declaration does not
    ///     promise is non-null, unless the store requires a value. A test needs the null-safe form only then — the plain
    ///     form is the one an index serves.
    /// </summary>
    public static bool CanBeNull(RelationalColumn column) => !column.IsRequired && MemberNullability.CanBeNull(column.Property);
}
