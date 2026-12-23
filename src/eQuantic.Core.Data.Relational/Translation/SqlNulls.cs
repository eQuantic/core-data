using System.Collections.Concurrent;
using System.Reflection;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>C#'s null semantics for a comparison between two operands that are both computed by the store.</summary>
internal static class SqlNulls
{
    private static readonly ConcurrentDictionary<PropertyInfo, bool> Nullability = new();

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
