using System.Linq.Expressions;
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

    /// <summary>Renders a scalar of such a set compared to a value, with what a null on either side answers.</summary>
    public required Func<SetComparisonFilter, NullAnswer, string> SetComparison { get; init; }

    /// <summary>
    ///     The rows around a related one, the nearest first, as the parameters after the first of a relation's condition name
    ///     them (<see cref="RelationPredicate.Condition" />): how the statement calls each, and its mapping.
    /// </summary>
    public IReadOnlyList<(string Reference, RelationalEntityConfiguration Configuration)> Rows { get; init; } = [];
}

/// <summary>
///     Renders the dialect-agnostic <see cref="QueryFilter" /> model into a parameterized SQL predicate. SQL is a
///     complete target for the model — <c>AND</c>/<c>OR</c>/<c>NOT</c>, <c>&lt;&gt;</c> and <c>NULL</c> are native —
///     so, unlike CQL, almost every filter pushes down whole. C# semantics are preserved where SQL's three-valued
///     logic would diverge: <c>== null</c> renders <c>IS NULL</c>, and an <c>IN</c> whose values include
///     <c>null</c> renders <c>(col IN (…) OR col IS NULL)</c> — exactly what <c>list.Contains(x.Col)</c> means.
///     Under a <c>NOT</c>, a test over a column that can be null says it is false there
///     (<c>NOT (col IN (…) AND col IS NOT NULL)</c>): SQL calls it unknown, and so its negation, where C# answers false and
///     keeps the row the negation is true for. A column that cannot be null keeps the plain form.
/// </summary>
internal static class SqlFilterRenderer
{
    /// <summary>Each float of a list is two bounds, and an engine takes only so many parameters: a longer one is cast for each row.</summary>
    private const int LongestOfRanges = 64;

    /// <summary>
    ///     A condition of a related row beside those it is related from: the row its subquery is inside of, then the ones around
    ///     that one.
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="condition">The condition, over the related row and then each of <paramref name="rows" />.</param>
    /// <param name="target">The related entity.</param>
    /// <param name="alias">The name the statement gives the related row.</param>
    /// <param name="rows">The rows around it, the nearest first, by the name the statement gives each.</param>
    /// <param name="parameters">The statement's parameters.</param>
    /// <param name="relations">The relations the condition may cross.</param>
    public static string Beside(SqlDialect dialect, LambdaExpression condition, RelationalEntityConfiguration target, string alias,
        IReadOnlyList<(string Reference, RelationalEntityConfiguration Configuration)> rows, List<object?> parameters, RelationalRelations relations)
    {
        var lambda = FilterInterpreter.ToNode(RelationPredicates.Mark(PredicateNormalizer.Normalize(condition), relations.Navigation));
        var around = new SqlRenderContext
        {
            Enclosing = member => $"{Row(member).Reference}.{dialect.Quote(EnclosingColumn(member).Name)}",
            EnclosingColumn = EnclosingColumn,
            Set = _ => throw new NotSupportedException("A condition of a related row does not reach the queried set."),
            SetComparison = (_, _) => throw new NotSupportedException("A condition of a related row does not reach the queried set."),
            Rows = rows,
        };
        return Render(dialect, target, FilterInterpreter.Interpret(lambda), parameters, relations, alias, around);

        (string Reference, RelationalEntityConfiguration Configuration) Row(ParameterMember member) =>
            rows[lambda.Parameters.FindIndex(parameter => parameter.Id == member.Parameter) - 1];

        RelationalColumn EnclosingColumn(ParameterMember member) =>
            Row(member).Configuration.ColumnFor(member.Path)
            ?? throw new NotSupportedException($"'{Row(member).Configuration.EntityType.Name}' has no mapped member '{member.Path}'.");
    }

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
    /// <param name="answersNulls">
    ///     Whether a negated test, and a function compared with <c>!=</c>, says what it answers for a null. <c>false</c>
    ///     renders the form these had before they did, which the predicate of an index created then is written in.
    /// </param>
    /// <param name="alone">Whether the statement takes no subquery in a value the filter computes (<see cref="SqlDialect.InItsDigits" />).</param>
    public static string Render(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter,
        List<object?> parameters, RelationalRelations? relations = null, string? qualifier = null,
        SqlRenderContext? context = null, bool answersNulls = true, bool alone = false)
    {
        var computed = new SqlValueRenderer(dialect, configuration, parameters, qualifier, relations, context, alone);
        return Visit(filter, NullAnswer.Unknown);

        // What a null answers matters under a NOT alone, however deep: anywhere else unknown reads as false already.
        string Visit(QueryFilter node, NullAnswer nulls) => node switch
        {
            LogicalFilter { Operator: LogicalOperator.And } and =>
                "(" + string.Join(" AND ", and.Operands.Select(operand => Visit(operand, nulls))) + ")",
            // The negation of a text equality comes with its member's null test, which answers for the null.
            LogicalFilter
            {
                Operator: LogicalOperator.Or,
                Operands: [LogicalFilter { Operator: LogicalOperator.Not, Operands: [TextFilter text] },
                    ComparisonFilter { Operator: ComparisonOperator.Equal, Value: null } isNull],
            } when text.Member == isNull.Member => $"(NOT ({Text(text, NullAnswer.Unknown)}) OR {Comparison(isNull, nulls)})",
            LogicalFilter { Operator: LogicalOperator.Or } or =>
                "(" + string.Join(" OR ", or.Operands.Select(operand => Visit(operand, nulls))) + ")",
            LogicalFilter { Operator: LogicalOperator.Not, Operands: [var operand] } =>
                "NOT (" + Visit(operand, answersNulls ? NullAnswer.Fails : NullAnswer.Unknown) + ")",
            ConstantFilter known => known.Value ? "1 = 1" : "1 = 0",
            ComparisonFilter comparison => Comparison(comparison, nulls),
            NegatedOrderFilter negated => Visit(negated.Reversed, NullAnswer.Holds),
            StringFilter text => Like(text, nulls),
            TextFilter text => Text(text, nulls),
            FunctionFilter { Function: RelationPredicates.RelatedRowExistsFunction, Arguments: [RelationPredicate relation] } exists =>
                Exists(exists.Member, relation),
            FunctionFilter function => Function(function, nulls),
            InFilter inFilter => In(inFilter, nulls),
            CollectionFilter collection => Membership(collection),
            TupleComparisonFilter tuple => dialect.TupleComparison(
                tuple.Members.Select(Column).ToList(), tuple.Operator, tuple.Values.Select(Bind).ToList()),
            ValueFilter values => Values(values, nulls),
            ValueInFilter among => Among(among, nulls),
            ValueTextFilter text => TextOf(text, nulls),
            EmptyTextFilter text => Empty(text),
            SetFilter set => Within().Set(set),
            SetComparisonFilter setComparison => Within().SetComparison(setComparison, nulls),
            _ => throw new NotSupportedException($"Cannot render the filter '{node.GetType().Name}' to SQL."),
        };

        // A predicate that reaches beyond its row only renders inside a query that can say where that row is.
        SqlRenderContext Within() =>
            context ?? throw new NotSupportedException("A predicate over the queried set renders only inside a translated read.");

        // A test of one column, with what it answers where the column is null.
        string Answered(string test, string member, NullAnswer nulls) =>
            nulls == NullAnswer.Unknown ? test : SqlNulls.Answered(test, nulls, (Column(member), SqlNulls.CanBeNull(ColumnOf(member))));

        // A comparison of two sides the store reads, with what it answers where one of them is null.
        static string Between((string Sql, bool Nullable) left, ComparisonOperator op, (string Sql, bool Nullable) right, NullAnswer nulls) =>
            nulls == NullAnswer.Fails
                ? SqlNulls.CompareDecided(left.Sql, left.Nullable, op, right.Sql, right.Nullable)
                : SqlNulls.Answered(SqlNulls.Compare(left.Sql, left.Nullable, op, right.Sql, right.Nullable), nulls, left, right);

        string Comparison(ComparisonFilter comparison, NullAnswer nulls)
        {
            if (comparison.Value is ParameterMember enclosing)
            {
                // A correlation: both sides are columns, so C#'s null semantics need the null-safe forms whenever
                // both can be null — and only then, since the plain form is the one an index serves.
                var correlated = Within();
                var own = ColumnOf(comparison.Member);
                var other = correlated.EnclosingColumn(enclosing);
                SqlNulls.RequireComparable(dialect, own, comparison.Operator, other);
                var (inner, outer) = computed.Alike(Column(comparison.Member), Collation(own), correlated.Enclosing(enclosing), Collation(other));
                return Between((inner, SqlNulls.CanBeNull(own)), comparison.Operator, (outer, SqlNulls.CanBeNull(other)), nulls);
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

            // An enum stored as a text orders by its members' values, as C# does: the comparison is membership in the texts
            // whose member satisfies it, never the texts' own order (or the one PostgreSQL declares its labels in).
            if (EnumOrder.IsOrdered(comparison.Operator) && LabelEnum(comparison.Member) is { } labelEnum)
            {
                return In(new InFilter(comparison.Member, EnumOrder.Satisfying(labelEnum, comparison.Operator, comparison.Value)), nulls);
            }

            var (asked, value) = dialect.Reached(comparison.Operator, Stored(comparison.Member, comparison.Value));

            // C# != matches NULL rows too; SQL <> filters them out — keep the C# semantics explicit.
            return asked == ComparisonOperator.NotEqual
                ? value is double.PositiveInfinity or double.NegativeInfinity && !dialect.MayHold(value) ? "1 = 1" : $"({column} <> {Bind(value)} OR {column} IS NULL)"
                : Answered($"{column} {Operator(asked)} {Bind(value)}", comparison.Member, nulls);
        }

        string Like(StringFilter text, NullAnswer nulls)
        {
            var pattern = text.Operator switch
            {
                StringOperator.StartsWith => Escaped(text.Value) + "%",
                StringOperator.EndsWith => "%" + Escaped(text.Value),
                _ => "%" + Escaped(text.Value) + "%",
            };
            return Answered($"{Column(text.Member)} LIKE {Bind(pattern)} ESCAPE '!'", text.Member, nulls);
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
        string Text(TextFilter text, NullAnswer nulls)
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
                return Answered(text.Match == TextMatch.Equals
                    ? $"LOWER({Column(text.Member)}) = LOWER({Bind(value)})"
                    : dialect.LikeIgnoringCase(Column(text.Member), Bind(value)), text.Member, nulls);
            }

            var folded = $"{fold}({Column(text.Member)})";
            return Answered(text.Match == TextMatch.Equals ? $"{folded} = {Bind(value)}" : $"{folded} LIKE {Bind(value)} ESCAPE '!'",
                text.Member, nulls);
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

            if (relation.ReadsOwner)
            {
                where += " AND " + Beside(dialect, relation.Condition!, target, alias,
                    [(qualifier ?? dialect.Quote(configuration.TableName), configuration), .. context?.Rows ?? []], parameters, relations);
                if (relations.Scope(navigation.Target) is { } hidden)
                {
                    where += " AND " + Related(hidden, target, alias);
                }
            }
            else if (RelationalRelations.And(relation.Condition, relations.Scope(navigation.Target)) is { } condition)
            {
                where += " AND " + Related(condition, target, alias);
            }

            return $"EXISTS (SELECT 1 FROM {dialect.Quote(target.TableName)} {alias} WHERE {where})";
        }

        string Related(LambdaExpression condition, RelationalEntityConfiguration target, string alias) =>
            Render(dialect, target, FilterInterpreter.Interpret(RelationPredicates.Mark(PredicateNormalizer.Normalize(condition), relations.Navigation)),
                parameters, relations, alias);

        // ------------------------------------------------------------ what the store computes

        // Two values, each a column or computed from some.
        string Values(ValueFilter values, NullAnswer nulls)
        {
            var (left, op, right) = (values.Left, values.Operator, values.Right);
            if (!answersNulls && Former(left, op, right) is { } former)
            {
                return former;
            }

            if (OverColumn(values) is { } range)
            {
                return Visit(range, nulls);
            }

            var read = OwnDates.Read(values, Against, Alone(left, right), computed.IsHeldOtherwise, nulls == NullAnswer.Holds);
            if (read is ValueFilter whole)
            {
                (values, left, right, read) = (whole, whole.Left, whole.Right, null);
            }

            if ((read ?? ValueChoices.Apart(values, computed.IsHeldOtherwise, nulls == NullAnswer.Holds)) is { } apart)
            {
                // Each side says what it answers for its own null.
                return Visit(apart, nulls == NullAnswer.Unknown ? NullAnswer.Unknown : NullAnswer.Fails);
            }

            if (left is ConstantValue)
            {
                (left, op, right) = (right, Flipped(op), left);
            }

            if (right is ConstantValue { Value: null })
            {
                // Whether a date is one is all that is asked: what kind it is of says nothing.
                var present = computed.Column(left)?.Sql ?? computed.Render(OwnDates.Read(left, computed.Clock));
                return op switch
                {
                    ComparisonOperator.Equal => $"{present} IS NULL",
                    ComparisonOperator.NotEqual => $"{present} IS NOT NULL",
                    // C# answers false to any order with a null.
                    _ => nulls == NullAnswer.Holds ? "1 = 1" : "1 = 0",
                };
            }

            // Two columns compare as they are stored, when that is one form.
            var (first, second) = (SqlValueRenderer.Native(left, right), SqlValueRenderer.Native(right, left));
            if (computed.Column(first) is { } own && computed.Column(second) is { } other && !Dates(own.Column, other.Column))
            {
                SqlNulls.RequireComparable(dialect, own.Column, op, other.Column);
                var (mine, its) = computed.Alike(own.Sql, Collation(own.Column), other.Sql, Collation(other.Column));
                return Between((mine, SqlNulls.CanBeNull(own.Column)), op, (its, SqlNulls.CanBeNull(other.Column)), nulls);
            }

            var (one, another) = computed.Alike(computed.Render(first), computed.Collations(first), computed.Render(second), computed.Collations(second));
            return Between((one, computed.CanBeNull(left)), op, (another, computed.CanBeNull(right)), nulls);
        }

        string?[] Collation(RelationalColumn column) => column.Property.PropertyType == typeof(string) ? [dialect.CollationOf(column)] : [];

        // Whether two columns hold dates in two forms (with the zone and without it), which compare by what they read as.
        bool Dates(RelationalColumn left, RelationalColumn right) =>
            left.StoredType is var one && right.StoredType is var two && SqlValueRenderer.IsDate(one) && SqlValueRenderer.IsDate(two)
            && left.DateStorage?.WithoutZone != right.DateStorage?.WithoutZone;

        // The form a function compared with a value had before the engine computed what it means: an index created then is
        // still written in it.
        string? Former(QueryValue left, ComparisonOperator op, QueryValue right) =>
            left is FunctionValue { Method: { } method, Arguments: [ColumnValue column, ..], Constants: { } constants } && right is ConstantValue { Value: { } value }
            && dialect.Functions.TryRender(method, Column(column.Path), constants.Select(Bind).ToList(), out var fragment)
                ? $"{fragment} {Operator(op)} {Bind(value)}"
                : null;

        // A date computed from a column, as a range of the column itself. A column rounded to fewer digits than the range's
        // end has would be compared with another moment, and one the application computes its own way means something else.
        QueryFilter? OverColumn(ValueFilter values) =>
            SingleRange.Over(values, computed.IsHeldOtherwise, dialect.MayHold(double.PositiveInfinity)) is { } reads ? reads
            : !computed.UsesMapping(values.Left) && !computed.UsesMapping(values.Right)
            && DateRanges.Over(values, dialect.KeepsOffsets, (member, date) => Taken(ColumnOf(member), date),
                dialect.ComparesMoments ? DateTimeKind.Utc : DateTimeKind.Unspecified) is { } range && Bounds(range).All(Fits) ? range : null;

        // A date of the application's as the column itself is compared with it.
        DateTime Taken(RelationalColumn column, DateTime date) => dialect.ComparesMoments || column.DateStorage is not null ? Moment(date) : date;

        // One of no kind is in UTC already, as the columns are.
        static DateTime Moment(DateTime date) => date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : date;

        // And as what is computed from it is compared with it. A converter is handed the application's own date.
        Func<DateTime, DateTime>? Against(QueryValue source) => source is ConstantValue ? null
            : OwnDates.IsDay(source) ? computed.Clock
            : computed.IsDeclared(source) || (dialect.ComparesMoments && !(source is ColumnValue column && computed.IsHeldOtherwise(column))) ? computed.Moment
            : OwnDates.AsGiven;

        // Two of them beside a day are two clocks.
        Func<DateTime, DateTime> Alone(params QueryValue[] values)
        {
            var sources = values.SelectMany(OwnDates.Sources).ToList();
            return dialect.ComparesMoments || sources.Exists(computed.IsDeclared) ? computed.Moment
                : sources.TrueForAll(source => source is ConstantValue || OwnDates.IsDay(source)) ? computed.Clock
                : OwnDates.AsGiven;
        }

        static IEnumerable<ComparisonFilter> Bounds(QueryFilter range) => range switch
        {
            ComparisonFilter bound => [bound],
            NegatedOrderFilter negated => Bounds(negated.Reversed),
            LogicalFilter logical => logical.Operands.SelectMany(Bounds),
            _ => [],
        };

        bool Fits(ComparisonFilter bound)
        {
            var column = ColumnOf(bound.Member);
            var ticks = bound.Value is DateTimeOffset moment ? moment.Ticks : ((DateTime)bound.Value!).Ticks;
            var digits = column.DateStorage is { Precision: >= 0 and var precision } ? precision : 6;
            return (column.Converter is null || column.DateStorage is not null) && ticks % (long)Math.Pow(10, 7 - digits) == 0;
        }

        string Among(ValueInFilter among, NullAnswer nulls)
        {
            switch (OwnDates.Read(among, Against, Alone(among.Value), computed.IsHeldOtherwise))
            {
                case ValueInFilter read:
                    among = read;
                    break;
                case { } tests:
                    return Visit(tests, nulls);
            }

            if (ValueChoices.Apart(among, computed.IsHeldOtherwise) is { } apart)
            {
                return Visit(apart, nulls);
            }

            var values = among.Values.Where(value => value is not null && dialect.MayHold(value)).ToList();
            var hasNull = among.Values.Any(value => value is null);
            if (values.Count == 0)
            {
                return hasNull ? Values(new ValueFilter(among.Value, ComparisonOperator.Equal, new ConstantValue(null, typeof(object))), nulls) : dialect.FalseLiteral;
            }

            // Each year of a list is a range of its own, which an index serves, and so is each float of a short one.
            var ranges = values.Take(among.Value is WidenedValue && values.Count > LongestOfRanges ? 0 : values.Count).Select(value => OverColumn(new ValueFilter(among.Value, ComparisonOperator.Equal, new ConstantValue(value, value!.GetType())))).ToList();
            if (ranges.Count > 0 && ranges.TrueForAll(range => range is not null))
            {
                var any = "(" + string.Join(" OR ", ranges.Select(range => Visit(range!, nulls))) + ")";
                return hasNull ? $"({any} OR {computed.Render(among.Value is WidenedValue cast ? cast.Operand : among.Value)} IS NULL)" : any;
            }

            var sql = computed.Render(among.Value);
            var list = $"{sql} IN ({string.Join(", ", values.Select(value => computed.Render(new ConstantValue(value, value!.GetType()))))})";
            return hasNull ? $"({list} OR {sql} IS NULL)" : SqlNulls.Answered(list, nulls, (sql, computed.CanBeNull(among.Value)));
        }

        string TextOf(ValueTextFilter test, NullAnswer nulls)
        {
            var text = computed.Render(test.Text);
            if (test.Part is ConstantValue { Value: string known })
            {
                var pattern = Bind(test.Match switch
                {
                    TextMatch.StartsWith => Escaped(known) + "%",
                    TextMatch.EndsWith => "%" + Escaped(known),
                    _ => "%" + Escaped(known) + "%",
                });
                return SqlNulls.Answered(test.IgnoresCase ? dialect.LikeIgnoringCase(text, pattern) : $"{text} LIKE {pattern} ESCAPE '!'",
                    nulls, (text, computed.CanBeNull(test.Text)));
            }

            var part = computed.Render(test.Part);
            var (held, its) = (computed.Collations(test.Text), computed.Collations(test.Part));
            if (held.Count == 0 && its is [{ } ofPart])
            {
                // MariaDB looks for the part as the text compares, and a constant compares as the connection does.
                text = dialect.Collated(text, ofPart);
            }
            else
            {
                (text, part) = computed.Alike(text, held, part, its);
            }

            return SqlNulls.Answered(test.IgnoresCase ? dialect.HasPart($"LOWER({text})", test.Match, $"LOWER({part})") : dialect.HasPart(text, test.Match, part),
                nulls, (text, computed.CanBeNull(test.Text)), (part, computed.CanBeNull(test.Part)));
        }

        string Empty(EmptyTextFilter test)
        {
            if (test.Text is ColumnValue column && (dialect.Functions.IsMapped(test.Method) || (!answersNulls && !test.OrWhiteSpace))
                && dialect.Functions.TryRender(test.Method, Column(column.Path), [], out var fragment))
            {
                return fragment;
            }

            var text = computed.Render(test.Text);
            var empty = test.OrWhiteSpace ? dialect.IsBlank(text, Bind) : dialect.IsEmpty(text);
            return computed.CanBeNull(test.Text) ? $"({text} IS NULL OR {empty})" : empty;
        }

        static ComparisonOperator Flipped(ComparisonOperator op) => op switch
        {
            ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
            ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
            ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
            ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
            _ => op,
        };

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

        string Function(FunctionFilter function, NullAnswer nulls)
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
                return nulls == NullAnswer.Fails && CanAnswerNull(function) ? SqlNulls.Decided(fragment) : fragment;
            }

            return function.Value switch
            {
                null => throw new NotSupportedException($"A comparison of '{function.Function}({function.Member})' to NULL has no defined result."),
                ParameterMember enclosing => AgainstRow(fragment, CanAnswerNull(function), op, enclosing, nulls),
                // Not equal holds for a null, as it does for a member.
                _ => SqlNulls.Answered($"{fragment} {Operator(op)} {Bind(function.Value)}",
                    !answersNulls ? NullAnswer.Unknown : op == ComparisonOperator.NotEqual ? NullAnswer.Holds : nulls,
                    (fragment, CanAnswerNull(function))),
            };
        }

        // Whether a function may answer null: the ones the engine ships answer it for a null alone, and any other may for
        // anything (a map's value for a key it does not hold, a translation the application registered).
        bool CanAnswerNull(FunctionFilter function) => function.Function switch
        {
            nameof(string.IsNullOrEmpty) => false,
            nameof(Db.Like) or nameof(string.Trim) or nameof(string.ToLower) or nameof(string.ToUpper)
                or nameof(Db.Year) or nameof(Db.Month) or nameof(Db.Day) =>
                function.Arguments.Contains(null) || SqlNulls.CanBeNull(ColumnOf(function.Member)),
            _ => true,
        };

        // What a function answers, compared with a member of an enclosing row.
        string AgainstRow(string fragment, bool nullable, ComparisonOperator op, ParameterMember enclosing, NullAnswer nulls)
        {
            var correlated = Within();
            var column = correlated.EnclosingColumn(enclosing);
            SqlNulls.RequireComparable(dialect, null, op, column);
            var right = correlated.Enclosing(enclosing);
            return Between((fragment, nullable), op, (right, SqlNulls.CanBeNull(column)), nulls);
        }

        string In(InFilter inFilter, NullAnswer nulls)
        {
            // No row holds what its server has not, so nothing equals it.
            var values = inFilter.Values.Where(value => value is not null).Select(value => Stored(inFilter.Member, value)).Where(dialect.MayHold).ToList();
            var hasNull = inFilter.Values.Any(value => value is null);
            var column = Column(inFilter.Member);

            if (values.Count == 0)
            {
                return hasNull ? $"{column} IS NULL" : dialect.FalseLiteral;
            }

            var list = $"{column} IN ({string.Join(", ", values.Select(Bind))})";
            return hasNull ? $"({list} OR {column} IS NULL)" : Answered(list, inFilter.Member, nulls);
        }

        string Column(string member) =>
            (qualifier is null ? string.Empty : qualifier + ".") + dialect.Quote(ColumnOf(member).Name);

        RelationalColumn ColumnOf(string member) =>
            configuration.ColumnFor(member)
            ?? throw new NotSupportedException($"'{configuration.EntityType.Name}' has no mapped member '{member}'.");

        // The enum a member is stored as the labels of, or as the text a converter makes of it; or null.
        Type? LabelEnum(string member) =>
            configuration.ColumnFor(member) is { } column ? SqlNulls.EnumAsText(dialect, column) : null;

        object? Stored(string member, object? value) =>
            configuration.ColumnFor(member) is { } column ? SqlFilterRenderer.Stored(dialect, configuration, column, value) : value;

        string Bind(object? value)
        {
            // A reference to another row, or to a set, is never a value: binding one would send the marker itself.
            if (value is ParameterMember or RowMember or SetScalar)
            {
                throw new NotSupportedException("Only a constant can be bound here; a reference to another row cannot.");
            }

            parameters.Add(dialect.Compared(value));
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

        // C# compiles a comparison with an enum member into one of numbers ((int)x.State == 1), and one with a short or a char
        // into one of ints, so the value arrives as the number. A converter takes the member's own type.
        if (column.Converter is not null)
        {
            return column.Store(AsMember(value, Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType));
        }

        // A native enum column compares only with its own type: the value goes back to being the enum, which the driver
        // sends as its label.
        var type = Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType;
        return value is not null and not Enum && type.IsEnum && dialect.NativeEnums.Any(native => native.EnumType == type)
            ? Enum.ToObject(type, value)
            : value;
    }

    private static object? AsMember(object? value, Type member) => value switch
    {
        null or Enum => value,
        _ when member.IsEnum => Enum.ToObject(member, value),
        int number when member == typeof(short) || member == typeof(ushort) || member == typeof(byte) || member == typeof(sbyte) || member == typeof(char) =>
            Convert.ChangeType(number, member, System.Globalization.CultureInfo.InvariantCulture),
        _ => value,
    };

    /// <summary>
    ///     Renders the filter with its values written in as the dialect's literals (<see cref="SqlDialect.Literal" />), for a
    ///     statement that has to carry the predicate itself: a filtered index's DDL, which takes no parameters, and an
    ///     upsert's conflict filter, which names that index's predicate.
    /// </summary>
    /// <param name="dialect">The dialect.</param>
    /// <param name="configuration">The mapping of the entity the filter reads.</param>
    /// <param name="filter">The filter.</param>
    /// <param name="answersNulls">Whether a negated test says what it answers for a null (see <see cref="Render" />).</param>
    public static string RenderInlined(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter,
        bool answersNulls = true) => RenderInlined(dialect, configuration, filter, answersNulls, dialect.Literal);

    internal static string RenderInlined(SqlDialect dialect, RelationalEntityConfiguration configuration, QueryFilter filter,
        bool answersNulls, Func<object?, string> literal)
    {
        var values = new List<object?>();
        var fragment = Render(dialect, configuration, filter, values, answersNulls: answersNulls, alone: true);

        // One pass over the markers: a literal whose text holds a marker is never read as one.
        return System.Text.RegularExpressions.Regex.Replace(fragment, @"@p(\d+)\b", marker =>
            literal(values[int.Parse(marker.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]));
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
