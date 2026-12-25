using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>Renders a value the store computes per row (<c>price * quantity</c>), or refuses what it would not compute as C# does.</summary>
/// <param name="dialect">The dialect.</param>
/// <param name="configuration">The mapping of the row.</param>
/// <param name="parameters">The statement's bound values, appended to.</param>
/// <param name="qualifier">What the statement calls the row, or null to leave its columns unqualified.</param>
/// <param name="relations">The model's relations, for a test inside a value that crosses one.</param>
/// <param name="context">What a value that reads an enclosing row needs of the query around it.</param>
internal sealed class SqlValueRenderer(SqlDialect dialect, RelationalEntityConfiguration configuration, List<object?> parameters,
    string? qualifier = null, RelationalRelations? relations = null, SqlRenderContext? context = null)
{
    /// <summary>Renders a value.</summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the row.</param>
    /// <param name="value">The value.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <param name="qualifier">What the statement calls the row, or null to leave its columns unqualified.</param>
    public static string Render(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryValue value,
        List<object?> parameters, string? qualifier = null) => new SqlValueRenderer(dialect, configuration, parameters, qualifier).Render(value);

    /// <summary>Renders a value.</summary>
    public string Render(QueryValue value)
    {
        switch (value)
        {
            case ColumnValue or EnclosingValue:
                return Read(value);
            case ConstantValue constant:
                return constant.Value is null ? "NULL" : Bind(dialect.Computed(constant.Value));
            case NegatedValue negated:
                return $"(-{Render(negated.Operand)})";
            case WidenedValue widened:
                return dialect.Widened(Render(widened.Operand), widened.Operand.Type, widened.Type);
            case TruncatedValue truncated:
                return dialect.Whole(dialect.Truncated(Render(truncated.Operand)), Unwrapped(truncated.Type));
            case DefaultedValue defaulted:
                return $"COALESCE({Render(defaulted.Value)}, {Render(defaulted.Other)})";
            case ConditionalValue conditional:
                var test = SqlFilterRenderer.Render(dialect, configuration, conditional.Test, parameters, relations, qualifier, context);
                return $"CASE WHEN {test} THEN {Render(conditional.WhenTrue)} ELSE {Render(conditional.Otherwise)} END";
            case ArithmeticValue arithmetic:
                return Computed(arithmetic);
            case FunctionValue function:
                return Computed(function);
            default:
                throw new NotSupportedException($"Cannot render the value '{value.GetType().Name}' to SQL");
        }
    }

    /// <summary>
    ///     A value beside another it is compared with, in the type the store has it in: the store widens the narrower side by
    ///     itself, and a column left as it is keeps its index.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="other">What it is compared with.</param>
    public string Beside(QueryValue value, QueryValue other) => Render(Native(value, other));

    /// <summary>The value under a widening the store makes by itself beside the other one.</summary>
    public static QueryValue Native(QueryValue value, QueryValue other) => value is WidenedValue widened && other is not WidenedValue ? widened.Operand : value;

    /// <summary>The column a value is read from as it is, and how the statement names it; <c>null</c> for one the store computes.</summary>
    public (RelationalColumn Column, string Sql)? Column(QueryValue value) => value switch
    {
        ColumnValue read => configuration.ColumnFor(read.Path) is { } column
            ? (column, (qualifier is null ? string.Empty : qualifier + ".") + dialect.Quote(column.Name))
            : throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{read.Path}'"),
        EnclosingValue outer when context is not null => (context.EnclosingColumn(outer.Member), context.Enclosing(outer.Member)),
        EnclosingValue outer => throw new NotSupportedException($"'{outer.Member.Path}' is of a row this statement does not name."),
        _ => null,
    };

    /// <summary>Whether a value may be null: a column that may, or what is computed from one.</summary>
    public bool CanBeNull(QueryValue value) => value switch
    {
        ConstantValue constant => constant.Value is null,
        ColumnValue or EnclosingValue => SqlNulls.CanBeNull(Column(value)!.Value.Column),
        NegatedValue negated => CanBeNull(negated.Operand),
        WidenedValue widened => CanBeNull(widened.Operand),
        TruncatedValue truncated => CanBeNull(truncated.Operand),
        ArithmeticValue arithmetic => CanBeNull(arithmetic.Left) || CanBeNull(arithmetic.Right),
        DefaultedValue defaulted => CanBeNull(defaulted.Value) && CanBeNull(defaulted.Other),
        ConditionalValue conditional => CanBeNull(conditional.WhenTrue) || CanBeNull(conditional.Otherwise),
        FunctionValue { Function: ValueFunction.Concat } => false,
        FunctionValue { Function: ValueFunction.Named or ValueFunction.Sqrt or ValueFunction.Power } => true,
        FunctionValue { Method: { } method } when dialect.Functions.IsMapped(method) => true,
        FunctionValue function => function.Arguments.Any(CanBeNull),
        _ => true,
    };

    /// <summary>Whether a translation the application mapped computes a value, or what it is computed from.</summary>
    public bool UsesMapping(QueryValue value) => value is FunctionValue function
        && ((function.Method is { } method && function.Constants is not null && dialect.Functions.IsMapped(method)) || UsesMapping(function.Arguments[0]));

    /// <summary>What a column holds, as the value it reads as.</summary>
    private string Read(QueryValue value)
    {
        var (column, sql) = Column(value)!.Value;
        if (column.DateStorage is not null || (column.Converter is null && IsDate(column.Property.PropertyType)))
        {
            return dialect.ComputedDate(sql, column);
        }

        // What the column holds is not the member's value: a converter's scalar, an enum's label, a list's JSON.
        if (column.Converter is not null || column.IsJsonList || dialect.NativeEnumOf(column.StoredType) is not null)
        {
            throw new NotSupportedException($"'{column.Property.Name}' is not stored as the value it reads as");
        }

        return sql;
    }

    private string Computed(ArithmeticValue arithmetic)
    {
        switch (arithmetic.Operator)
        {
            case ArithmeticOperator.Divide:
                // The dividend has the quotient's type before it is divided, so the divisor needs a cast only beside one
                // the store may still hold as something narrower: a constant, or what was computed from one.
                var whole = arithmetic.Left is WidenedValue narrow ? narrow.Operand : arithmetic.Left;
                var dividend = dialect.Dividend(Render(whole), whole.Type, arithmetic.Type);
                var divisor = arithmetic.Left is ColumnValue ? Stored(arithmetic.Right) : Render(arithmetic.Right);
                return $"({dividend} / {divisor})";
            case ArithmeticOperator.DivideWhole:
                return dialect.DividedWhole(Render(arithmetic.Left), Render(arithmetic.Right));
            case ArithmeticOperator.Remainder:
                return dialect.Remainder(Render(arithmetic.Left), Render(arithmetic.Right), SqlFunction.IsFloating(arithmetic.Type));
        }

        var sign = arithmetic.Operator switch
        {
            ArithmeticOperator.Add => "+",
            ArithmeticOperator.Subtract => "-",
            _ => "*",
        };

        // Beside a value that already has the wider type the store widens the other by itself; two that both have
        // to be widened it would compute with as they are.
        return arithmetic is { Left: WidenedValue, Right: WidenedValue }
            ? $"({Render(arithmetic.Left)} {sign} {Render(arithmetic.Right)})"
            : $"({Stored(arithmetic.Left)} {sign} {Stored(arithmetic.Right)})";
    }

    private string Computed(FunctionValue function)
    {
        if (function is { Method: { } method, Constants: { } constants }
            && (function.Function == ValueFunction.Named || dialect.Functions.IsMapped(method)))
        {
            return dialect.Functions.TryRender(method, Render(function.Arguments[0]), constants.Select(constant => Bind(dialect.BindValue(constant))).ToList(), out var fragment)
                ? fragment
                : throw new NotSupportedException(
                    $"No SQL translation is registered for '{method}'; map one with Functions.Map(\"{method}\", ...) or run it client-side.");
        }

        if (function.Function == ValueFunction.Concat)
        {
            return dialect.Concatenated(function.Arguments.Select(Part).ToList());
        }

        return dialect.Compute(new SqlFunction(function, Render, value => Bind(dialect.BindValue(value)), CollationOf(function)));
    }

    /// <summary>A part of a text another is added to: C# adds nothing for a null.</summary>
    private string Part(QueryValue part)
    {
        var text = part.Type == typeof(string) || part is ConstantValue ? Render(part) : dialect.WholeText(Render(part));
        return CanBeNull(part) ? $"COALESCE({text}, '')" : text;
    }

    /// <summary>The collation declared for the first column a text is computed from.</summary>
    private string? CollationOf(QueryValue value) => value switch
    {
        ColumnValue or EnclosingValue => Column(value) is { } read ? dialect.CollationOf(read.Column) : null,
        FunctionValue function => CollationOf(function.Arguments[0]),
        DefaultedValue defaulted => CollationOf(defaulted.Value),
        ConditionalValue conditional => CollationOf(conditional.WhenTrue),
        _ => null,
    };

    // The value in the type the store has it in.
    private string Stored(QueryValue operand) => Render(operand is WidenedValue widened ? widened.Operand : operand);

    private string Bind(object? value)
    {
        parameters.Add(value);
        return "@p" + (parameters.Count - 1);
    }

    internal static bool IsDate(Type type) => Unwrapped(type) is var date && (date == typeof(DateTime) || date == typeof(DateTimeOffset));

    private static Type Unwrapped(Type type) => Nullable.GetUnderlyingType(type) ?? type;
}
