using System.Globalization;
using System.Linq.Expressions;
using eQuantic.Core.Data.Query;
using eQuantic.Linq.Expressions.Nodes;

namespace eQuantic.Core.Data.Relational.Translation;

/// <summary>
///     Renders translated levels into SQL. Every table and every derived table a level reads has an alias of its own, and
///     a column is qualified by the one it belongs to: the level's, or, for a reference to an enclosing row, that of the
///     level the lambda parameter it is read through ranges over.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
internal sealed class SqlLevelRenderer<TEntity>
    where TEntity : class
{
    private readonly RelationalTranslator<TEntity> _translator;
    private readonly SqlDialect _dialect;
    private readonly RelationalEntityConfiguration _configuration;
    private readonly List<object?> _parameters;
    private readonly bool _trial;
    private readonly Dictionary<int, string> _rows = new();
    private readonly Dictionary<int, int> _rowDepths = new();
    private readonly SqlRenderContext _context;
    private string _current = string.Empty;
    private int _aliases;
    private int _synthetic;
    private int _derived;

    /// <summary>Creates a renderer binding values into <paramref name="parameters" />.</summary>
    /// <param name="translator">The translator, for the sets a predicate tests.</param>
    /// <param name="parameters">The bound values, in <c>@p0…</c> order; shared with whatever else the statement binds.</param>
    /// <param name="trial">Whether this only checks that a condition renders — references to rows outside it are then allowed.</param>
    public SqlLevelRenderer(RelationalTranslator<TEntity> translator, List<object?> parameters, bool trial = false)
    {
        _translator = translator;
        _dialect = translator.Dialect;
        _configuration = translator.Configuration;
        _parameters = parameters;
        _trial = trial;
        _context = new SqlRenderContext
        {
            Enclosing = Enclosing,
            EnclosingColumn = member => ColumnOf(member.Path),
            Set = Set,
            SetComparison = SetComparison,
        };
    }

    /// <summary>The bound values.</summary>
    public List<object?> Parameters => _parameters;

    // ---------------------------------------------------------------- statements

    /// <summary>
    ///     The read as a derived table's statement, every column of the entity: what the engine reads from instead of the
    ///     table. It carries an <c>ORDER BY</c> only where it pages; the order its rows leave in is <see cref="OrderTerms" />,
    ///     which the statement around it renders.
    /// </summary>
    public string Rows(SqlLevel level) => Derived(() => Statement(level, AllColumns()));

    /// <summary>The level's ordering, for a statement that calls its rows <paramref name="reference" />; empty without one.</summary>
    /// <param name="level">The level.</param>
    /// <param name="reference">What the statement calls the level's rows.</param>
    /// <param name="tieBroken">Whether to order the rows that tie too, by their key: steps in memory go by their position.</param>
    public string OrderTerms(SqlLevel level, string reference, bool tieBroken) =>
        string.Join(", ", (tieBroken ? _translator.TieBroken(level.Orderings) : level.Orderings)
            .Select(ordering => Term(ordering, reference, qualified: false)));

    /// <summary>Renders a predicate over the level being read — the test <c>AllAsync</c> negates, for one.</summary>
    public string Predicate(QueryFilter filter, int? row, string qualifier)
    {
        var enclosing = _current;
        _current = qualifier;
        try
        {
            return WithRow(row, qualifier, () =>
                SqlFilterRenderer.Render(_dialect, _configuration, filter, _parameters, _translator.Relations, qualifier, _context));
        }
        finally
        {
            _current = enclosing;
        }
    }

    /// <summary>Checks that a condition renders, throwing <see cref="NotSupportedException" /> when it does not.</summary>
    public void Check(SqlCondition condition) => Condition(condition, Quote("__eq_check"));

    /// <summary>Checks that an ordering renders, throwing <see cref="NotSupportedException" /> when it does not.</summary>
    public void Check(SqlOrdering ordering) => Term(ordering, Quote("__eq_check"));

    // ---------------------------------------------------------------- levels

    private string Statement(SqlLevel level, IReadOnlyList<string> select, bool ordered = true)
    {
        var (from, qualifier) = From(level);
        var columns = select.ToList();
        if (level.Window is { } window)
        {
            columns.Add($"{Window(window, qualifier)} AS {Quote(window.Column)}");
        }

        var sql = $"SELECT {string.Join(", ", columns)} FROM {from}";
        var where = Where(level, qualifier);
        if (level.Limit == 0)
        {
            // Nothing is taken: SQL Server refuses FETCH NEXT 0, and every engine agrees on a condition no row meets.
            return sql + " WHERE 1 = 0";
        }

        if (where.Length > 0)
        {
            sql += $" WHERE {where}";
        }

        if (ordered && level.Pages)
        {
            sql += OrderBy(level, qualifier);
        }

        if (level.Pages)
        {
            sql += " " + Paging(level);
        }

        return sql;
    }

    private string Aggregate(SqlLevel level, string aggregate) =>
        level.Pages || level.Window is not null
            ? $"SELECT {aggregate} FROM ({Derived(() => Statement(level, AllColumns()))}) AS {Alias()}"
            : Statement(level, [aggregate], ordered: false);

    private (string From, string Qualifier) From(SqlLevel level)
    {
        if (level.IsTable)
        {
            var alias = Alias();
            return ($"{Quote(_configuration.TableName)} AS {alias}", alias);
        }

        if (level.Inner is { } inner)
        {
            var alias = Alias();
            return ($"({Derived(() => Statement(inner, AllColumns()))}) AS {alias}", alias);
        }

        var union = Alias();
        return ($"({Derived(() => Branch(level.Left!) + " UNION ALL " + Branch(level.Right!))}) AS {union}", union);
    }

    /// <summary>A branch of a <c>UNION ALL</c>: a branch that pages needs its <c>ORDER BY</c>, which a branch cannot carry bare.</summary>
    private string Branch(SqlLevel level)
    {
        var columns = AllColumns();
        return level.Pages
            ? $"SELECT {string.Join(", ", columns)} FROM ({Derived(() => Statement(level, columns))}) AS {Alias()}"
            : Statement(level, columns);
    }

    private string Where(SqlLevel level, string qualifier) =>
        string.Join(" AND ", level.Conditions.Select(condition => Condition(condition, qualifier)));

    /// <summary>
    ///     The order a page is cut in: the level's own, then the key. The rows a limit keeps decide what the levels above see,
    ///     so they must be the same on every run, the ones that tie included.
    /// </summary>
    private string OrderBy(SqlLevel level, string qualifier) =>
        " ORDER BY " + string.Join(", ", _translator.TieBroken(level.Orderings).Select(ordering => Term(ordering, qualifier)));

    /// <summary>One term of an ordering: a column, a referenced row's member or a computed value, with its nulls placed.</summary>
    private string Term(SqlOrdering ordering, string qualifier, bool qualified = true)
    {
        if (ordering.Value is { } value)
        {
            return _dialect.OrderTerm(SqlSortKey.Render(_dialect, _configuration, value, _translator.Relations, _parameters, qualifier, _context),
                ordering.Descending, ordering.Nulls);
        }

        var column = ColumnOf(ordering.Member);
        return _dialect.OrderTerm(_dialect.SortKey(column, qualified ? $"{qualifier}.{Quote(column.Name)}" : Quote(column.Name)), ordering.Descending, ordering.Nulls);
    }

    private string Paging(SqlLevel level)
    {
        if (level.Limit is not { } limit)
        {
            return _dialect.OffsetClause(Bind(Narrow(level.Offset)));
        }

        var kept = Bind(Narrow(limit));
        return _dialect.LimitClause(kept, level.Offset > 0 ? Bind(Narrow(level.Offset)) : null);
    }

    private string Window(SqlWindow window, string qualifier)
    {
        var order = string.Join(", ", window.Order.Select(ordering => Term(ordering, qualifier)));

        if (window.Kind == SqlWindowKind.RunningFailures)
        {
            var test = Predicate(window.Test!, window.Row, qualifier);
            return $"SUM(CASE WHEN {test} THEN 0 ELSE 1 END) OVER (ORDER BY {order} ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW)";
        }

        var partition = window.Partition.Count > 0
            ? "PARTITION BY " + string.Join(", ", window.Partition.Select(member => Quote(ColumnOf(member).Name))) + " "
            : string.Empty;
        return $"ROW_NUMBER() OVER ({partition}ORDER BY {order})";
    }

    private string Condition(SqlCondition condition, string qualifier) => condition switch
    {
        SqlPredicate predicate => Predicate(predicate.Filter, predicate.Row, qualifier),
        SqlNotTrue notTrue => $"CASE WHEN {Predicate(notTrue.Filter, notTrue.Row, qualifier)} THEN 1 ELSE 0 END = 0",
        SqlHelperTest helper =>
            $"{Quote(helper.Column)} {helper.Operator} {helper.Value.ToString(CultureInfo.InvariantCulture)}",
        SqlKeyIn keyIn => KeyIn(keyIn, qualifier),
        _ => throw new NotSupportedException($"Cannot render the condition '{condition.GetType().Name}' to SQL."),
    };

    private string KeyIn(SqlKeyIn keyIn, string qualifier)
    {
        string Exists(IReadOnlyList<string> columns, Func<string, string> match)
        {
            var inner = Derived(() => Statement(keyIn.Other, columns));
            var alias = Alias();
            return $"{(keyIn.Negated ? "NOT " : string.Empty)}EXISTS (SELECT 1 FROM ({inner}) AS {alias} WHERE {match(alias)})";
        }

        if (keyIn.Member is { } member)
        {
            var (own, other) = (ColumnOf(member), ColumnOf(keyIn.Other.Projection!));
            SqlNulls.RequireComparable(_dialect, other, ComparisonOperator.Equal, own);
            return Exists([Quote(other.Name)], alias => SqlNulls.Compare($"{alias}.{Quote(other.Name)}", SqlNulls.CanBeNull(other),
                ComparisonOperator.Equal, $"{qualifier}.{Quote(own.Name)}", SqlNulls.CanBeNull(own)));
        }

        var keys = _configuration.Keys.Select(key => Quote(key.Name)).ToList();
        return Exists(keys, alias => string.Join(" AND ", keys.Select(key => $"{alias}.{key} = {qualifier}.{key}")));
    }

    // ---------------------------------------------------------------- sets a predicate tests

    private string Set(SetFilter filter)
    {
        var set = _translator.Translate(filter.Set);
        switch (filter.Test)
        {
            case SetTest.Any:
                var any = filter.Predicate is { } predicate ? Filtered(set, predicate, negated: false) : set;
                return $"EXISTS ({Statement(any, ["1"])})";
            case SetTest.All:
                var failing = Filtered(set, filter.Predicate!, negated: true);
                return $"NOT EXISTS ({Statement(failing, ["1"])})";
            default:
                var member = set.Projection
                             ?? throw new NotSupportedException(
                                 "Contains over the queried set needs the set projected to one member: set.Select(x => x.Member).Contains(value).");
                var target = set.Open();
                target.Conditions.Add(new SqlPredicate(new ComparisonFilter(member, ComparisonOperator.Equal, Outward(filter.Value)), null));
                return $"EXISTS ({Statement(target, ["1"])})";
        }
    }

    private string SetComparison(SetComparisonFilter filter, NullAnswer nulls)
    {
        var (left, leftNullable, column) = Scalar(filter.Scalar);
        string right;
        var rightNullable = false;
        RelationalColumn? compared = null;
        var asked = filter.Operator;
        switch (filter.Value)
        {
            case SetScalar scalar:
                (right, rightNullable, compared) = Scalar(scalar);
                SqlNulls.RequireComparable(_dialect, column, filter.Operator, compared);
                break;
            case RowMember or ParameterMember:
                compared = ColumnOf(filter.Value is RowMember own ? own.Path : ((ParameterMember)filter.Value).Path);
                SqlNulls.RequireComparable(_dialect, column, filter.Operator, compared);
                right = filter.Value is ParameterMember enclosing ? Enclosing(enclosing) : $"{_current}.{Quote(compared.Name)}";
                rightNullable = SqlNulls.CanBeNull(compared);
                break;
            case null:
                return filter.Operator switch
                {
                    ComparisonOperator.Equal => $"{left} IS NULL",
                    ComparisonOperator.NotEqual => $"{left} IS NOT NULL",
                    _ => throw new NotSupportedException("An ordered comparison to null has no defined result."),
                };
            case var value when EnumOrder.IsOrdered(filter.Operator) && column is not null && SqlNulls.EnumAsText(_dialect, column) is { } labels:
                // The labels whose member satisfies the comparison: their text does not order as the members do.
                var satisfying = EnumOrder.Satisfying(labels, filter.Operator, value)
                    .Select(label => Bind(SqlFilterRenderer.Stored(_dialect, _configuration, column, label))).ToList();
                var among = satisfying.Count > 0 ? $"{left} IN ({string.Join(", ", satisfying)})" : _dialect.FalseLiteral;
                return Answered(among, (left, leftNullable));
            default:
                (asked, var beside) = _dialect.Reached(asked, column is null ? filter.Value : SqlFilterRenderer.Stored(_dialect, _configuration, column, filter.Value));
                right = Added(_dialect.Compared(beside));
                break;
        }

        var comparison = SqlNulls.Compare(left, leftNullable, asked, right, rightNullable);
        return Answered(comparison, (left, leftNullable), (right, rightNullable));

        // A side is a subquery: where a null makes the test false, one CASE says so without running it again.
        string Answered(string test, params (string Sql, bool Nullable)[] sides) =>
            nulls != NullAnswer.Fails ? SqlNulls.Answered(test, nulls, sides)
            : sides.Any(side => side.Nullable) ? SqlNulls.Decided(test)
            : test;
    }

    /// <summary>A scalar of a set as a subquery, whether it can be null, and the column whose value it is, when it is one's.</summary>
    private (string Sql, bool Nullable, RelationalColumn? Column) Scalar(SetScalar scalar)
    {
        var set = _translator.Translate(scalar.Set);
        switch (scalar.Kind)
        {
            case SetScalarKind.Count or SetScalarKind.LongCount:
                var counted = scalar.Argument is { } predicate ? Filtered(set, predicate, negated: false) : set;
                return ($"({Aggregate(counted, "COUNT(*)")})", false, null);

            case SetScalarKind.First or SetScalarKind.Last:
                RequireRows(set, scalar.Kind.ToString());
                var source = scalar.Argument is { } narrowing ? Filtered(set, narrowing, negated: false) : set;
                var picked = source.Open();
                if (scalar.Kind == SetScalarKind.Last)
                {
                    picked.Orderings = _translator.TieBroken(picked.Orderings).Select(ordering => ordering.Inverted()).ToList();
                }

                picked.Limit = 1;
                var column = ColumnOf(scalar.Member!);
                return ($"({Statement(picked, [Quote(column.Name)])})", true, column);

            default:
                QueryValue computed;
                Type type;
                if (scalar.Argument is { } selector)
                {
                    RequireRows(set, scalar.Kind.ToString());
                    var lambda = Lambda(selector);
                    computed = ValueInterpreter.Interpret(lambda);
                    type = lambda.ReturnType;
                }
                else
                {
                    var projected = set.Projection
                                    ?? throw new NotSupportedException(
                                        $"{scalar.Kind} over the queried set needs a selector, or the set projected to one member.");
                    type = ColumnOf(projected).Property.PropertyType;
                    computed = new ColumnValue(projected, type);
                }

                // The latest and the earliest of a date column are values of the column, compared as one: a date is computed
                // with in another form (the wall time in UTC), and its declared storage orders as the dates do.
                var dated = scalar.Kind is SetScalarKind.Max or SetScalarKind.Min && computed is ColumnValue read
                                                                                  && _configuration.ColumnFor(read.Path) is { } date
                                                                                  && (date.DateStorage is not null || (date.Converter is null && SqlValueRenderer.IsDate(date.Property.PropertyType)))
                    ? date
                    : null;
                var value = dated is not null ? Quote(dated.Name) : SqlValueRenderer.Render(_dialect, _configuration, computed, _parameters);

                var aggregate = _dialect.Aggregates(value)
                    ? Aggregate(set, Of(value))
                    : $"SELECT {Of("v.n")} FROM ({Derived(() => Aggregate(set, $"{value} AS n"))}) AS v";
                return ($"({aggregate})", scalar.Kind != SetScalarKind.Sum, dated);

                string Of(string number) => scalar.Kind switch
                {
                    SetScalarKind.Max => $"MAX({number})",
                    SetScalarKind.Min => $"MIN({number})",
                    // C#'s Sum of no rows is zero, nullable or not; SQL's is NULL.
                    SetScalarKind.Sum => $"COALESCE({_dialect.Sum(number, type)}, 0)",
                    _ => Integral(type)
                        ? $"AVG(CAST({number} AS {_dialect.SqlType(typeof(double))}))"
                        : $"AVG({number})",
                };
        }
    }

    /// <summary>Refuses to read a member off a set whose rows stand for one member's values.</summary>
    private static void RequireRows(SqlLevel set, string operation)
    {
        if (set.Projection is { } member)
        {
            throw new NotSupportedException($"{operation} reads a value's own member off a set projected to '{member}'.");
        }
    }

    /// <summary>A set narrowed by a predicate interpreted in its own scope — its references to enclosing rows kept.</summary>
    private static SqlLevel Filtered(SqlLevel set, LambdaNode predicate, bool negated)
    {
        RequireRows(set, "A predicate");
        var filter = FilterInterpreter.Interpret(predicate);
        var row = predicate.Parameters is [var parameter, ..] ? parameter.Id : (int?)null;
        var target = set.Open();
        target.Conditions.Add(negated ? new SqlNotTrue(filter, row) : new SqlPredicate(filter, row));
        return target;
    }

    /// <summary>
    ///     A value read from outside a subquery, made reachable from inside it: a member of the row being tested
    ///     becomes a reference through a parameter bound to that row's qualifier.
    /// </summary>
    private object? Outward(object? value)
    {
        if (value is not RowMember member)
        {
            return value;
        }

        var parameter = --_synthetic;
        _rows[parameter] = _current;
        _rowDepths[parameter] = _derived;
        return new ParameterMember(parameter, member.Path);
    }

    private string Enclosing(ParameterMember member)
    {
        // A row registered outside the derived table being rendered is out of reach on a dialect that cannot
        // correlate inside one; refusing here sends the shape through the gate instead of to a server that rejects it.
        if (!_dialect.CorrelatesInsideDerivedTables && _derived > (_rowDepths.TryGetValue(member.Parameter, out var depth) ? depth : 0))
        {
            throw new NotSupportedException(
                $"{_dialect.System} cannot read an enclosing row inside a derived table — a set narrowed to the row, then paged, then tested.");
        }

        if (!_rows.TryGetValue(member.Parameter, out var qualifier))
        {
            qualifier = _trial
                ? Quote("__eq_outer")
                : throw new InvalidOperationException($"No row in scope for the parameter read in '{member.Path}'.");
        }

        return $"{qualifier}.{Quote(ColumnOf(member.Path).Name)}";
    }

    private string WithRow(int? row, string qualifier, Func<string> render)
    {
        if (row is not { } parameter)
        {
            return render();
        }

        var had = _rows.TryGetValue(parameter, out var previous);
        var hadDepth = _rowDepths.TryGetValue(parameter, out var previousDepth);
        _rows[parameter] = qualifier;
        _rowDepths[parameter] = _derived;
        try
        {
            return render();
        }
        finally
        {
            if (had)
            {
                _rows[parameter] = previous!;
            }
            else
            {
                _rows.Remove(parameter);
            }

            if (hadDepth)
            {
                _rowDepths[parameter] = previousDepth;
            }
            else
            {
                _rowDepths.Remove(parameter);
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Renders a statement that sits in a <c>FROM</c> — a derived table, a union, a branch.</summary>
    private string Derived(Func<string> render)
    {
        _derived++;
        try
        {
            return render();
        }
        finally
        {
            _derived--;
        }
    }

    private RelationalColumn ColumnOf(string member) =>
        _configuration.ColumnFor(member)
        ?? throw new NotSupportedException($"'{_configuration.EntityType.Name}' has no mapped member '{member}'.");

    private IReadOnlyList<string> AllColumns() => _configuration.Columns.Select(column => Quote(column.Name)).ToList();

    private string Alias() => Quote($"q{++_aliases}");

    private string Quote(string identifier) => _dialect.Quote(identifier);

    private string Bind(object? value) => Added(_dialect.BindValue(value));

    private string Added(object? bound)
    {
        _parameters.Add(bound);
        return "@p" + (_parameters.Count - 1);
    }

    private static object Narrow(long value) => value <= int.MaxValue ? (int)value : value;

    private static bool Integral(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
               || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);
    }

    private static LambdaExpression Lambda(LambdaNode selector)
    {
        try
        {
            return (LambdaExpression)NodeEvaluation.ToExpression(selector);
        }
        catch (Exception failure) when (failure is not NotSupportedException)
        {
            throw new NotSupportedException("A selector over the queried set must read only the set's own row.", failure);
        }
    }
}
