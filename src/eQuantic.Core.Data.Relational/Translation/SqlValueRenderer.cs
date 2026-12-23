using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>Renders a value the store computes per row (<c>price * quantity</c>), or refuses what it would not compute as C# does.</summary>
internal static class SqlValueRenderer
{
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the row.</param>
    /// <param name="value">The value.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <param name="qualifier">What the statement calls the row, or null to leave its columns unqualified.</param>
    public static string Render(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryValue value,
        List<object?> parameters, string? qualifier = null)
    {
        return Visit(value);

        string Visit(QueryValue node)
        {
            switch (node)
            {
                case ColumnValue read:
                    var column = configuration.ColumnFor(read.Path)
                                 ?? throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{read.Path}'");

                    // What the column holds is not the member's value: a converter's scalar, an enum's label, a list's JSON.
                    if (column.Converter is not null || column.IsJsonList || dialect.NativeEnumOf(column.StoredType) is not null)
                    {
                        throw new NotSupportedException($"'{read.Path}' is not stored as the value it reads as");
                    }

                    return (qualifier is null ? string.Empty : qualifier + ".") + dialect.Quote(column.Name);
                case ConstantValue constant:
                    parameters.Add(dialect.BindValue(constant.Value));
                    return "@p" + (parameters.Count - 1);
                case NegatedValue negated:
                    return $"(-{Visit(negated.Operand)})";
                case ArithmeticValue arithmetic:
                    var sign = arithmetic.Operator switch
                    {
                        ArithmeticOperator.Add => "+",
                        ArithmeticOperator.Subtract => "-",
                        ArithmeticOperator.Multiply => "*",
                        _ => "/",
                    };
                    return $"({Visit(arithmetic.Left)} {sign} {Visit(arithmetic.Right)})";
                default:
                    throw new NotSupportedException($"Cannot render the value '{node.GetType().Name}' to SQL");
            }
        }
    }
}
