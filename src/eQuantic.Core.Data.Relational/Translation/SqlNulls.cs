using System.Collections.Concurrent;
using System.Reflection;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>C#'s null semantics for a comparison between two operands that are both computed by the store.</summary>
internal static class SqlNulls
{
    private static readonly ConcurrentDictionary<PropertyInfo, bool> Nullability = new();

    /// <summary>
    ///     A comparison that also holds when a side that can be null is: the negation of an ordered one, which C# answers
    ///     false to for a null.
    /// </summary>
    public static string OrNull(string comparison, params (string Sql, bool Nullable)[] sides)
    {
        var nulls = sides.Where(side => side.Nullable).Select(side => $"{side.Sql} IS NULL").ToList();
        return nulls.Count == 0 ? comparison : $"({comparison} OR {string.Join(" OR ", nulls)})";
    }

    /// <summary>The enum a column holds the labels of, or <c>null</c>.</summary>
    public static Type? Labels(SqlDialect dialect, RelationalColumn column) =>
        column.Converter is null && dialect.NativeEnumOf(column.StoredType) is { } native ? native.EnumType : null;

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
    ///     Whether a column can hold null: a nullable value type, or a reference type its declaration does not
    ///     promise is non-null. A comparison between two columns needs the null-safe form only then — the plain
    ///     form is the one an index serves.
    /// </summary>
    public static bool CanBeNull(RelationalColumn column) =>
        Nullability.GetOrAdd(column.Property, static property =>
        {
            var type = property.PropertyType;
            if (type.IsValueType)
            {
                return Nullable.GetUnderlyingType(type) is not null;
            }

            return new NullabilityInfoContext().Create(property).ReadState != NullabilityState.NotNull;
        });
}
