using System.Linq.Expressions;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>Renders what an order sorts by: a column, a referenced row's member, or a value the database computes per row.</summary>
internal static class SqlSortKey
{
    /// <summary>Renders the key of an order, or answers <c>null</c> for one that reads nothing of the row: SQL Server takes no constant there.</summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the rows ordered.</param>
    /// <param name="selector">The key.</param>
    /// <param name="relations">The model's relations.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <exception cref="NotSupportedException">The database does not compute the key as C# does.</exception>
    public static string? Render(SqlDialect dialect, RelationalEntityConfiguration configuration, LambdaExpression selector,
        RelationalRelations relations, List<object?> parameters) =>
        SortKey.Read(selector, relations.Values) is { } value ? Render(dialect, configuration, value, relations, parameters) : null;

    /// <summary>Renders a value an order sorts by.</summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the rows ordered.</param>
    /// <param name="value">The value (<see cref="SortKey" />).</param>
    /// <param name="relations">The model's relations.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <param name="qualifier">What the statement calls the rows, or null to leave their columns unqualified.</param>
    /// <param name="context">What a value that reads an enclosing row needs of the query around it.</param>
    public static string Render(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryValue value, RelationalRelations relations,
        List<object?> parameters, string? qualifier = null, SqlRenderContext? context = null)
    {
        switch (value)
        {
            case ColumnValue member:
                var column = Column(configuration, member);
                return dialect.SortKey(column, (qualifier is null ? string.Empty : qualifier + ".") + dialect.Quote(column.Name));
            case RelatedValue related:
                return relations.Value(dialect, configuration, related.Member, parameters, dialect.SortKey, qualifier);
            default:
                return new SqlValueRenderer(dialect, configuration, parameters, qualifier, relations, context).Ordered(value);
        }
    }

    /// <summary>
    ///     The column a member is ordered by. The whole path is resolved: its last segment alone may name a column of the entity
    ///     that the order never meant.
    /// </summary>
    public static RelationalColumn Column(RelationalEntityConfiguration configuration, ColumnValue member) =>
        configuration.ColumnFor(member.Path)
        ?? throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{member.Path}' to order by.");

    /// <summary>Whether the database computes a value for each row, which no index of a member serves.</summary>
    public static bool IsComputed(QueryValue value) => value is not (ColumnValue or RelatedValue);
}
