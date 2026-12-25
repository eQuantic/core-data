using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational.Translation;

namespace eQuantic.Core.Data.Relational;

/// <summary>
///     What a predicate needs from the query it sits in when it reaches beyond its own row: the qualified column of
///     an enclosing row (the correlation inside a subquery), and the subqueries for a set the predicate tests.
/// </summary>
internal sealed class SqlRenderContext
{
    /// <summary>Renders a member of an enclosing row, qualified by that row's level.</summary>
    public required Func<ParameterMember, string> Enclosing { get; init; }

    /// <summary>The column a member of an enclosing row is stored in.</summary>
    public required Func<ParameterMember, RelationalColumn> EnclosingColumn { get; init; }

    /// <summary>Renders a predicate over a set of the read's own recording.</summary>
    public required Func<SetFilter, string> Set { get; init; }

    /// <summary>Renders a scalar of such a set compared to a value, and whether a null on either side meets it.</summary>
    public required Func<SetComparisonFilter, bool, string> SetComparison { get; init; }
}

/// <summary>
///     Renders the dialect-agnostic <see cref="QueryFilter" /> model into a parameterized SQL predicate. SQL is a
///     complete target for the model — <c>AND</c>/<c>OR</c>/<c>NOT</c>, <c>&lt;&gt;</c> and <c>NULL</c> are native —
///     so, unlike CQL, almost every filter pushes down whole. C# semantics are preserved where SQL's three-valued
///     logic would diverge: <c>== null</c> renders <c>IS NULL</c>, and an <c>IN</c> whose values include
///     <c>null</c> renders <c>(col IN (…) OR col IS NULL)</c> — exactly what <c>list.Contains(x.Col)</c> means.
/// </summary>
internal static class SqlFilterRenderer
{
    /// <summary>Renders the filter, appending bound values to <paramref name="parameters" />.</summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the entity the filter reads.</param>
    /// <param name="filter">The filter.</param>
    /// <param name="parameters">The statement's bound values, appended to.</param>
    /// <param name="relations">
    ///     The model's relations, when the filter may cross one (a <see cref="RelationPredicates.RelatedRowExists" />
    ///     marker); without them such a filter is refused.
    /// </param>
    /// <param name="qualifier">
    ///     The table reference the filter's columns are qualified with — a subquery's alias — or <c>null</c> to leave them
    ///     unqualified (the statement's own table, which a correlation then names by its table name).
    /// </param>
    /// <param name="context">What a predicate that reaches an enclosing row, or a set of the read, needs of the query around it.</param>
    public static string Render(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter,
        List<object?> parameters, RelationalRelations? relations = null, string? qualifier = null,
        SqlRenderContext? context = null)
    {
        return Visit(filter);

        string Visit(QueryFilter node) => node switch
        {
            LogicalFilter { Operator: LogicalOperator.And } and =>
                "(" + string.Join(" AND ", and.Operands.Select(Visit)) + ")",
            LogicalFilter { Operator: LogicalOperator.Or } or =>
                "(" + string.Join(" OR ", or.Operands.Select(Visit)) + ")",
            LogicalFilter { Operator: LogicalOperator.Not, Operands: [var operand] } =>
                "NOT (" + Visit(operand) + ")",
            ConstantFilter known => known.Value ? "1 = 1" : "1 = 0",
            ComparisonFilter comparison => Comparison(comparison, orNull: false),
            NegatedOrderFilter { Reversed: ComparisonFilter reversed } => Comparison(reversed, orNull: true),
            NegatedOrderFilter { Reversed: SetComparisonFilter reversed } => Within().SetComparison(reversed, true),
            NegatedOrderFilter { Reversed: FunctionFilter reversed } => Function(reversed, orNull: true),
            StringFilter text => Like(text),
            TextFilter text => Text(text),
            FunctionFilter { Function: RelationPredicates.RelatedRowExistsFunction, Arguments: [RelationPredicate relation] } exists =>
                Exists(exists.Member, relation),
            FunctionFilter function => Function(function, orNull: false),
            InFilter inFilter => In(inFilter),
            CollectionFilter collection => Membership(collection),
            TupleComparisonFilter tuple => dialect.TupleComparison(
                tuple.Members.Select(Column).ToList(), tuple.Operator, tuple.Values.Select(Bind).ToList()),
            SetFilter set => Within().Set(set),
            SetComparisonFilter setComparison => Within().SetComparison(setComparison, false),
            _ => throw new NotSupportedException($"Cannot render the filter '{node.GetType().Name}' to SQL."),
        };

        // A predicate that reaches beyond its row only renders inside a query that can say where that row is.
        SqlRenderContext Within() =>
            context ?? throw new NotSupportedException("A predicate over the queried set renders only inside a translated read.");

        string Comparison(ComparisonFilter comparison, bool orNull)
        {
            if (comparison.Value is ParameterMember enclosing)
            {
                // A correlation: both sides are columns, so C#'s null semantics need the null-safe forms whenever
                // both can be null — and only then, since the plain form is the one an index serves.
                var correlated = Within();
                var own = ColumnOf(comparison.Member);
                var other = correlated.EnclosingColumn(enclosing);
                SqlNulls.RequireComparable(dialect, own, comparison.Operator, other);
                var (left, leftNullable) = (Column(comparison.Member), SqlNulls.CanBeNull(own));
                var (right, rightNullable) = (correlated.Enclosing(enclosing), SqlNulls.CanBeNull(other));
                var compared = SqlNulls.Compare(left, leftNullable, comparison.Operator, right, rightNullable);
                return orNull ? SqlNulls.OrNull(compared, (left, leftNullable), (right, rightNullable)) : compared;
            }

            var column = Column(comparison.Member);
            if (comparison.Value is null)
            {
                return comparison.Operator switch
                {
                    ComparisonOperator.Equal => $"{column} IS NULL",
                    ComparisonOperator.NotEqual => $"{column} IS NOT NULL",
                    _ => throw new NotSupportedException(
                        $"An ordered comparison of '{comparison.Member}' to NULL has no defined result."),
                };
            }

            // An enum stored as its labels orders by its members' values, as C# does: the comparison is membership in the
            // labels whose member satisfies it, never the labels' text (or PostgreSQL's declaration order).
            if (EnumOrder.IsOrdered(comparison.Operator) && LabelEnum(comparison.Member) is { } labelEnum)
            {
                return In(new InFilter(comparison.Member, EnumOrder.Satisfying(labelEnum, comparison.Operator, comparison.Value)));
            }

            // C# != matches NULL rows too; SQL <> filters them out — keep the C# semantics explicit.
            return comparison.Operator == ComparisonOperator.NotEqual
                ? $"({column} <> {Bind(Stored(comparison.Member, comparison.Value))} OR {column} IS NULL)"
                : $"{column} {Operator(comparison.Operator)} {Bind(Stored(comparison.Member, comparison.Value))}";
        }

        string Like(StringFilter text)
        {
            var pattern = text.Operator switch
            {
                StringOperator.StartsWith => Escaped(text.Value) + "%",
                StringOperator.EndsWith => "%" + Escaped(text.Value),
                _ => "%" + Escaped(text.Value) + "%",
            };
            return $"{Column(text.Member)} LIKE {Bind(pattern)} ESCAPE '!'";
        }

        // Wildcards in the tested value are literals to C#; escape them. '!' parses identically in every dialect
        // (backslash would need per-dialect literal rules), and each dialect names its own wildcards.
        string Escaped(string value)
        {
            var escaped = value.Replace("!", "!!");
            foreach (var wildcard in dialect.LikeWildcards)
            {
                escaped = escaped.Replace(wildcard.ToString(), "!" + wildcard);
            }

            return escaped;
        }

        // Without regard to case: equality with both sides lower-cased by the store (one folding for both), a part of
        // the text through the dialect's case-insensitive LIKE (PostgreSQL's ILIKE). Against the member's lower- or
        // upper-cased text: the value as it is, as C# compares it.
        string Text(TextFilter text)
        {
            if (!text.CanMatch)
            {
                // A lower-cased text holds no upper-case letter: C# finds nothing, whatever the collation would say.
                return dialect.FalseLiteral;
            }

            var fold = text.Case == TextCase.Upper ? "UPPER" : "LOWER";
            var value = text.Match switch
            {
                TextMatch.Equals => text.Value,
                TextMatch.StartsWith => Escaped(text.Value) + "%",
                TextMatch.EndsWith => "%" + Escaped(text.Value),
                _ => "%" + Escaped(text.Value) + "%",
            };

            if (text.Case == TextCase.Ignore)
            {
                return text.Match == TextMatch.Equals
                    ? $"LOWER({Column(text.Member)}) = LOWER({Bind(value)})"
                    : dialect.LikeIgnoringCase(Column(text.Member), Bind(value));
            }

            var folded = $"{fold}({Column(text.Member)})";
            return text.Match == TextMatch.Equals ? $"{folded} = {Bind(value)}" : $"{folded} LIKE {Bind(value)} ESCAPE '!'";
        }

        // A filter across a relation: a correlated EXISTS over the related table, its rows matched to this one by the
        // navigation's keys, and holding the relation's condition and the related entity's global filter.
        string Exists(string ownerKey, RelationPredicate relation)
        {
            if (relations is null)
            {
                throw new NotSupportedException($"'{relation.Text}' crosses a relation, which this statement cannot express.");
            }

            var navigation = relation.Navigation;
            var target = relations.Model.For(navigation.Target);
            var alias = dialect.Quote(relations.NextAlias());
            var targetKey = target.ColumnFor(navigation.TargetKey.Name)
                            ?? throw new NotSupportedException($"'{navigation.Target.Name}' has no mapped member '{navigation.TargetKey.Name}'.");
            var owner = qualifier ?? dialect.Quote(configuration.TableName);
            var where = $"{alias}.{dialect.Quote(targetKey.Name)} = {owner}.{dialect.Quote(ColumnOf(ownerKey).Name)}";

            var condition = RelationalRelations.And(relation.Condition, relations.Scope(navigation.Target));
            if (condition is not null)
            {
                var marked = RelationPredicates.Mark(PredicateNormalizer.Normalize(condition), relations.Navigation);
                where += " AND " + Render(dialect, target, FilterInterpreter.Interpret(marked), parameters, relations, alias);
            }

            return $"EXISTS (SELECT 1 FROM {dialect.Quote(target.TableName)} {alias} WHERE {where})";
        }

        // Whether the member's list holds a value, or its map a key. A converter's column holds what the converter wrote,
        // never either. A text or a byte array is a sequence to C#, and one value to the store. A map or a list of objects
        // is a document, whose items no engine compares with a value.
        string Membership(CollectionFilter test)
        {
            var column = ColumnOf(test.Member);
            if (column.Converter is not null || (!test.Key && ScalarLists.ElementOf(column.Property.PropertyType) is null))
            {
                throw new NotSupportedException(
                    $"'{configuration.EntityType.Name}.{test.Member}' is not stored as a {(test.Key ? "map" : "list")}, so the store cannot look inside it.");
            }

            var value = column.IsJsonList && test.Value is { } item
                ? dialect.ListItem(ScalarLists.Item(item, ScalarLists.ElementOf(column.Property.PropertyType)!, dialect))
                : test.Value;
            return dialect.CollectionContains(Column(test.Member), Bind(value), test.Key);
        }

        string Function(FunctionFilter function, bool orNull)
        {
            var column = Column(function.Member);
            var markers = function.Arguments.Select(Bind).ToList();
            if (!dialect.Functions.TryRender(function.Function, column, markers, out var fragment))
            {
                throw new NotSupportedException(
                    $"No SQL translation is registered for '{function.Function}'; map one with Functions.Map(\"{function.Function}\", ...) or run it client-side.");
            }

            if (function.Operator is not { } op)
            {
                return fragment;
            }

            return function.Value switch
            {
                null => throw new NotSupportedException($"A comparison of '{function.Function}({function.Member})' to NULL has no defined result."),
                ParameterMember enclosing => AgainstRow(fragment, op, enclosing, orNull),
                _ => $"{fragment} {Operator(op)} {Bind(function.Value)}",
            };
        }

        // What a function answers, compared with a member of an enclosing row.
        string AgainstRow(string fragment, ComparisonOperator op, ParameterMember enclosing, bool orNull)
        {
            var correlated = Within();
            var column = correlated.EnclosingColumn(enclosing);
            SqlNulls.RequireComparable(dialect, null, op, column);
            var right = correlated.Enclosing(enclosing);
            var compared = $"{fragment} {Operator(op)} {right}";
            return orNull ? SqlNulls.OrNull(compared, (fragment, true), (right, SqlNulls.CanBeNull(column))) : compared;
        }

        string In(InFilter inFilter)
        {
            var values = inFilter.Values.Where(value => value is not null).ToList();
            var hasNull = inFilter.Values.Count != values.Count;
            var column = Column(inFilter.Member);

            if (values.Count == 0)
            {
                return hasNull ? $"{column} IS NULL" : dialect.FalseLiteral;
            }

            var list = $"{column} IN ({string.Join(", ", values.Select(value => Bind(Stored(inFilter.Member, value))))})";
            return hasNull ? $"({list} OR {column} IS NULL)" : list;
        }

        string Column(string member) =>
            (qualifier is null ? string.Empty : qualifier + ".") + dialect.Quote(ColumnOf(member).Name);

        RelationalColumn ColumnOf(string member) =>
            configuration.ColumnFor(member)
            ?? throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{member}'.");

        // The enum a member is stored as the labels of, or null.
        Type? LabelEnum(string member) =>
            configuration.ColumnFor(member) is { } column ? SqlNulls.Labels(dialect, column) : null;

        object? Stored(string member, object? value) =>
            configuration.ColumnFor(member) is { } column ? SqlFilterRenderer.Stored(dialect, configuration, column, value) : value;

        string Bind(object? value)
        {
            // A reference to another row, or to a set, is never a value: binding one would send the marker itself.
            if (value is ParameterMember or RowMember or SetScalar)
            {
                throw new NotSupportedException("Only a constant can be bound here; a reference to another row cannot.");
            }

            parameters.Add(dialect.BindValue(value));
            return "@p" + (parameters.Count - 1);
        }
    }

    /// <summary>A value in the form a column stores it: a converted member's never reaches the driver in the domain's type.</summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping the column belongs to.</param>
    /// <param name="column">The column the value is compared with.</param>
    /// <param name="value">The value.</param>
    internal static object? Stored(SqlDialect dialect, RelationalEntityConfiguration configuration, RelationalColumn column, object? value)
    {
        if (column.IsJsonList)
        {
            throw new NotSupportedException(
                $"'{configuration.EntityType.Name}.{column.Property.Name}' is stored as a JSON array, which the store does not compare as " +
                "a whole; test its elements with Contains(...), or the member with null.");
        }

        if (column.Converter is not null)
        {
            return column.Store(value);
        }

        // C# compiles a comparison with an enum member into one of numbers ((int)x.State == 1), so the value
        // arrives as the number. A native enum column compares only with its own type: the value goes back
        // to being the enum, which the driver sends as its label.
        var type = Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType;
        return value is not null and not Enum && type.IsEnum && dialect.NativeEnums.Any(native => native.EnumType == type)
            ? Enum.ToObject(type, value)
            : value;
    }

    /// <summary>
    ///     Renders the filter with its values written in as the dialect's literals (<see cref="SqlDialect.Literal" />), for a
    ///     statement that has to carry the predicate itself: a filtered index's DDL, which takes no parameters, and an
    ///     upsert's conflict filter, which names that index's predicate.
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the entity the filter reads.</param>
    /// <param name="filter">The filter.</param>
    public static string RenderInlined(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter)
    {
        var values = new List<object?>();
        var fragment = Render(dialect, configuration, filter, values);

        // One pass over the markers: a literal whose text holds a marker is never read as one.
        return System.Text.RegularExpressions.Regex.Replace(fragment, @"@p(\d+)\b", marker =>
            dialect.Literal(values[int.Parse(marker.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]));
    }

    /// <summary>Attempts to render, reporting failure instead of throwing — the engine turns refusals into residual work.</summary>
    public static bool TryRender(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter,
        List<object?> parameters, out string sql, RelationalRelations? relations = null)
    {
        var checkpoint = parameters.Count;
        try
        {
            sql = Render(dialect, configuration, filter, parameters, relations);
            return true;
        }
        catch (NotSupportedException)
        {
            parameters.RemoveRange(checkpoint, parameters.Count - checkpoint);
            sql = string.Empty;
            return false;
        }
    }

    private static string Operator(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.NotEqual => "<>",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        _ => throw new NotSupportedException($"The operator '{op}' is not expressible in SQL."),
    };
}
