using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>Renders a value the store computes per row (<c>price * quantity</c>), or refuses what it would not compute as C# does.</summary>
/// <param name="dialect">The dialect.</param>
/// <param name="configuration">The mapping of the row.</param>
/// <param name="parameters">The statement's bound values, appended to.</param>
/// <param name="qualifier">What the statement calls the row, or null to leave its columns unqualified.</param>
/// <param name="relations">The model's relations, for a test inside a value that crosses one.</param>
/// <param name="context">What a value that reads an enclosing row needs of the query around it.</param>
/// <param name="alone">Whether the statement takes no subquery in the value (<see cref="SqlDialect.InItsDigits" />).</param>
internal sealed class SqlValueRenderer(SqlDialect dialect, RelationalEntityConfiguration configuration, List<object?> parameters,
    string? qualifier = null, RelationalRelations? relations = null, SqlRenderContext? context = null, bool alone = false)
{
    /// <summary>Renders a value to be aggregated.</summary>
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
            case RelatedValue related:
                return relations!.Value(dialect, configuration, related.Member, parameters, Read, qualifier);
            case ConstantValue constant:
                return constant.Value is null ? "NULL" : Bind(dialect.Computed(constant.Value));
            case NegatedValue negated:
                return $"(-{Render(negated.Operand)})";
            case WidenedValue widened:
                return dialect.Widened(Render(widened.Operand), widened.Operand.Type, widened.Type);
            case TruncatedValue truncated:
                return dialect.Whole(dialect.Truncated(Render(truncated.Operand)), Unwrapped(truncated.Type));
            case DefaultedValue defaulted:
                return $"COALESCE({string.Join(", ", InOneCollation([defaulted.Value, defaulted.Other], Render))})";
            case ConditionalValue conditional:
                var test = SqlFilterRenderer.Render(dialect, configuration, conditional.Test, parameters, relations, qualifier, context, alone: alone);
                var sides = InOneCollation([conditional.WhenTrue, conditional.Otherwise], Render);
                return $"CASE WHEN {test} THEN {sides[0]} ELSE {sides[1]} END";
            case ArithmeticValue arithmetic:
                return dialect.InItsDigits(Computed(arithmetic), arithmetic.Type, Casts(arithmetic), alone);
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
    public static QueryValue Native(QueryValue value, QueryValue other) =>
        value is WidenedValue widened && other is not WidenedValue && !widened.Rounds ? widened.Operand : value;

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

    /// <summary>A clock as the store takes it: one that compares moments takes the clock in UTC, and any other a clock of no zone.</summary>
    public Func<DateTime, DateTime> Clock => dialect.ComparesMoments ? OwnDates.Clock : OwnDates.BareClock;

    /// <summary>A moment as the store takes it.</summary>
    public Func<DateTime, DateTime> Moment => dialect.ComparesMoments ? OwnDates.Moment : OwnDates.BareMoment;

    /// <summary>What a date of the application's is beside a source of another; a converter is handed the application's own date.</summary>
    public Func<DateTime, DateTime>? Against(QueryValue source) => source is ConstantValue ? null
        : OwnDates.IsDay(source) ? Clock
        : IsDeclared(source) || (dialect.ComparesMoments && !(ColumnOf(source) is { DateStorage: null } column && IsHeldOtherwise(column))) ? Moment
        : OwnDates.AsGiven;

    /// <summary>What a date of the application's is beside another: two of them beside a day are two clocks.</summary>
    public Func<DateTime, DateTime> Alone(params QueryValue[] values)
    {
        var sources = values.SelectMany(OwnDates.Sources).ToList();
        return dialect.ComparesMoments || sources.Exists(IsDeclared) ? Moment
            : sources.TrueForAll(source => source is ConstantValue || OwnDates.IsDay(source)) ? Clock
            : OwnDates.AsGiven;
    }

    /// <summary>Renders a value the rows are ordered by.</summary>
    public string Ordered(QueryValue value) => Render(OwnDates.Ordered(value, Against, Alone(value)));

    /// <summary>
    ///     Whether a value is a column declared with a date storage, which a date of the machine's own zone is compared with as the
    ///     moment it is, on an engine that compares any other column by the clock too.
    /// </summary>
    public bool IsDeclared(QueryValue value) => ColumnOf(value)?.DateStorage is not null;

    /// <summary>The column a value is read from, a referenced row's included, or <c>null</c> when it is computed.</summary>
    private RelationalColumn? ColumnOf(QueryValue value) => value switch
    {
        ColumnValue or EnclosingValue => Column(value)!.Value.Column,
        RelatedValue related => relations!.Column(related.Member),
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
        return Read(column, sql);
    }

    private string Read(RelationalColumn column, string sql)
    {
        if (column.DateStorage is not null || (column.Converter is null && IsDate(column.Property.PropertyType)))
        {
            return dialect.ComputedDate(sql, column);
        }

        return IsHeldOtherwise(column) ? throw new NotSupportedException($"'{column.Property.Name}' is not stored as the value it reads as") : sql;
    }

    /// <summary>Whether what the column of a member holds is not the member's value: a converter's scalar, an enum's label, a list's JSON.</summary>
    public bool IsHeldOtherwise(ColumnValue value) => Column(value)!.Value.Column is { DateStorage: null } column && IsHeldOtherwise(column);

    private bool IsHeldOtherwise(RelationalColumn column) =>
        column.Converter is not null || column.IsJsonList || dialect.NativeEnumOf(column.StoredType) is not null;

    private static bool Casts(QueryValue value) => value switch
    {
        WidenedValue widened => (widened.Rounds && Unwrapped(widened.Operand.Type) == typeof(double)) || Casts(widened.Operand),
        ArithmeticValue arithmetic => Casts(arithmetic.Left) || Casts(arithmetic.Right),
        NegatedValue negated => Casts(negated.Operand),
        DefaultedValue defaulted => Casts(defaulted.Value) || Casts(defaulted.Other),
        ConditionalValue conditional => Casts(conditional.WhenTrue) || Casts(conditional.Otherwise),
        FunctionValue function => function.Arguments.Any(Casts),
        _ => false,
    };

    private string Computed(ArithmeticValue arithmetic)
    {
        // A whole number beside a float is one of a float's digits in C#. A store may widen the two to a double.
        var single = arithmetic.Type == typeof(float);
        switch (arithmetic.Operator)
        {
            case ArithmeticOperator.Divide when single:
                return $"({Render(arithmetic.Left)} / {Render(arithmetic.Right)})";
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
        return single || arithmetic is { Left: WidenedValue, Right: WidenedValue }
            ? $"({Render(arithmetic.Left)} {sign} {Render(arithmetic.Right)})"
            : $"({Stored(arithmetic.Left)} {sign} {Stored(arithmetic.Right)})";
    }

    private string Computed(FunctionValue function)
    {
        // The year of a date, and its day, are read off its own clock.
        function = OwnDates.OnItsClock(function, Clock);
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
            return dialect.Concatenated(InOneCollation(function.Arguments, Part));
        }

        return dialect.Compute(new SqlFunction(function, Render, value => Bind(dialect.BindValue(value)), Collations(function).FirstOrDefault()));
    }

    /// <summary>A part of a text another is added to: C# adds nothing for a null.</summary>
    private string Part(QueryValue part)
    {
        var text = part.Type == typeof(string) || part is ConstantValue ? Render(part) : dialect.WholeText(Render(part));
        return CanBeNull(part) ? $"COALESCE({text}, '')" : text;
    }

    // ---------------------------------------------------------------- collations

    /// <summary>
    ///     Two texts to compare. Columns declared to compare in different ways (<see cref="Modeling.FacetAttribute.Comparison" />)
    ///     have no comparison of their own, so the strictest is taken, which is C#'s when one of them is ordinal: the other side
    ///     is given it, and the column that has it keeps its index.
    /// </summary>
    /// <param name="left">The left side, rendered.</param>
    /// <param name="leftHas">The collations of the columns it reads (<see cref="Collations" />).</param>
    /// <param name="right">The right side, rendered.</param>
    /// <param name="rightHas">The collations of the columns it reads.</param>
    public (string Left, string Right) Alike(string left, IReadOnlyList<string?> leftHas, string right, IReadOnlyList<string?> rightHas)
    {
        if (Strictest([.. leftHas, .. rightHas]) is not { } collation)
        {
            return (left, right);
        }

        return leftHas is [var only] && only == collation
            ? (left, dialect.Collated(right, collation))
            : (dialect.Collated(left, collation), right);
    }

    /// <summary>The collations the text of a value may have, <c>null</c> standing for the database's; none for a constant and for what is no text.</summary>
    public IReadOnlyList<string?> Collations(QueryValue value)
    {
        switch (value)
        {
            case ColumnValue or EnclosingValue when Unwrapped(value.Type) == typeof(string):
                return [dialect.CollationOf(Column(value)!.Value.Column)];
            case RelatedValue related when Unwrapped(value.Type) == typeof(string):
                return [dialect.CollationOf(relations!.Column(related.Member))];
            case DefaultedValue defaulted:
                return Resolved(defaulted.Value, defaulted.Other);
            case ConditionalValue conditional:
                return Resolved(conditional.WhenTrue, conditional.Otherwise);
            case FunctionValue { Function: ValueFunction.Concat } concat:
                return Resolved([.. concat.Arguments]);
            case FunctionValue function when function.Type == typeof(string) || function.Function == ValueFunction.Named:
                return Collations(function.Arguments[0]);
            default:
                return [];
        }

        IReadOnlyList<string?> Resolved(params QueryValue[] parts)
        {
            var all = parts.SelectMany(Collations).Distinct().ToList();
            return Strictest(all) is { } collation ? [collation] : all;
        }
    }

    /// <summary>
    ///     The parts a text is put together from or chosen among, in one collation when theirs differ. Each part is given it, since
    ///     SQL Server refuses to put together two that differ, whatever the whole is given.
    /// </summary>
    private List<string> InOneCollation(IReadOnlyList<QueryValue> parts, Func<QueryValue, string> render)
    {
        var collation = Strictest([.. parts.SelectMany(Collations)]);
        return parts.Select(part => collation is not null && Collations(part) is { Count: > 0 } has && (part is not ColumnValue || has[0] != collation)
            ? dialect.Collated(part is ColumnValue ? render(part) : $"({render(part)})", collation)
            : render(part)).ToList();
    }

    /// <summary>The strictest of collations that differ, or <c>null</c> when they do not.</summary>
    private string? Strictest(IReadOnlyCollection<string?> collations)
    {
        if (collations.Distinct().Count() < 2)
        {
            return null;
        }

        var ordinal = dialect.Collation(Modeling.TextComparison.Ordinal);
        return collations.Contains(ordinal) ? ordinal : collations.First(collation => collation is not null);
    }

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
