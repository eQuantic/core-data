using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.CosmosDb;

/// <summary>
///     Renders a test that computes in Cosmos DB's SQL, with the answer C# gives. A date compared with a value is a range of
///     the property itself, which an index serves. A document holds dates as texts and every number as a double, so a date's
///     parts are read off its text, two dates are compared by their clocks, and what is computed from decimals is rounded to
///     the 15 digits a double keeps, where a decimal's sum is one a decimal would give.
///     <para>
///         A value is null where what it is computed from is null, or not in the document, and a comparison with it answers
///         what a lifted one does. It may answer undefined for false, which a filter reads as false, unless it is asked for
///         a definite answer: undefined is still undefined under a <c>NOT</c>.
///     </para>
/// </summary>
/// <param name="row">The parameter whose members are the document's, or the embedded one's.</param>
/// <param name="enclosing">The parameters of the documents around it, by what identifies each in the filter.</param>
/// <param name="taken">The members read of one that is taken for another type, by their paths.</param>
/// <param name="forms">What a document holds for each member.</param>
internal sealed class CosmosValueRenderer(ParameterExpression row, IReadOnlyDictionary<int, ParameterExpression> enclosing,
    IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken, CosmosStoredForms forms)
{
    // An offset is at most 14 hours, and a second is left whole on either side.
    private static readonly TimeSpan Farthest = TimeSpan.FromHours(15);

    private static readonly Regex Whole = new(@"^-?\d+(?:\.0+)?$", RegexOptions.Compiled);

    private readonly List<Expression> _members = [];
    private readonly List<(ParameterExpression Owner, string Path)> _read = [];
    private int _bound;

    // Whether the test being rendered computes with a float, and so with the number a float is and not the digits a document has.
    private bool _singles;

    /// <summary>The members the rendered tests read, in the order <see cref="CosmosMarker.Member" /> counts them.</summary>
    public IReadOnlyList<Expression> Members => _members;

    /// <summary>What a value's text answers.</summary>
    /// <param name="Sql">The text.</param>
    /// <param name="Nullable">Whether it may answer null, or undefined.</param>
    /// <param name="Simple">Whether it is short and computes nothing, and so may be written more than once.</param>
    /// <param name="Form">What it answers, as a document holds it.</param>
    /// <param name="Converter">The converter the member alone is given, where a document does not hold the value it reads as.</param>
    private readonly record struct Term(string Sql, bool Nullable = false, bool Simple = false, CosmosStoredForm Form = CosmosStoredForm.Value, string? Converter = null)
    {
        /// <summary>Whether a document holds the two alike.</summary>
        public bool IsAs(Term other) => Form == other.Form && Converter == other.Converter;

        /// <summary>Another text for a value held as this one is.</summary>
        public Term As(string sql, bool nullable, bool simple = false) => this with { Sql = sql, Nullable = nullable, Simple = simple };

        /// <summary>Whether it is a text or a number to compute with, or a date.</summary>
        public bool Computes => Form is CosmosStoredForm.Value or CosmosStoredForm.Date or CosmosStoredForm.UtcDate;
    }

    /// <summary>A member of a document, and what the document holds for it.</summary>
    /// <param name="Term">The member's value.</param>
    /// <param name="Member">The member.</param>
    /// <param name="Null">What its converter writes of a null, which the term has as one; <c>null</c> where a null is held as it is.</param>
    /// <param name="Sql">The property itself, which an index serves.</param>
    private readonly record struct Stored(Term Term, MemberInfo Member, string? Null, string Sql)
    {
        public Type Type => CosmosStoredForms.TypeOf(Member);

        /// <summary>The property itself, to compare with a value that is no null.</summary>
        public Term Property => Null is null ? Term : Term.As(Sql, nullable: true, simple: true);
    }

    // ---------------------------------------------------------------- tests

    /// <summary>A test's text.</summary>
    /// <param name="filter">The test.</param>
    /// <param name="definite">Whether it has to answer false where it would answer undefined.</param>
    /// <exception cref="NotSupportedException">It holds something Cosmos DB has no exact expression for.</exception>
    public string Test(QueryFilter filter, bool definite) => Test(filter, definite, holdsForNull: false);

    private string Test(QueryFilter filter, bool definite, bool holdsForNull)
    {
        var singles = _singles;
        _singles = filter is ValueFilter values ? ComputesSingles(values.Left) || ComputesSingles(values.Right) || (IsRead(values.Left) && IsRead(values.Right)) : filter is ValueInFilter among && ComputesSingles(among.Value);
        try
        {
            var test = Rendered(filter, definite, holdsForNull);
            return Needed(filter) is { } needed ? $"({needed} ? {test} : undefined)" : test;
        }
        finally
        {
            _singles = singles;
        }
    }

    private string Rendered(QueryFilter filter, bool definite, bool holdsForNull)
    {
        switch (filter)
        {
            case ConstantFilter known:
                return known.Value ? "true" : "false";
            case LogicalFilter { Operator: LogicalOperator.Not, Operands: [var operand] }:
                return $"(NOT {Test(operand, definite: true)})";
            case LogicalFilter { Operator: LogicalOperator.And or LogicalOperator.Or, Operands: { Count: > 0 } operands } logical:
                return $"({string.Join(logical.Operator == LogicalOperator.And ? " AND " : " OR ", operands.Select(operand => Test(operand, definite)))})";
            case NegatedOrderFilter negated:
                return Test(negated.Reversed, definite, holdsForNull: true);
            case ComparisonFilter { Value: ParameterMember outer } comparison:
                return Compare(new ValueFilter(Column(comparison.Member), comparison.Operator, new EnclosingValue(outer, Known(enclosing[outer.Parameter], outer.Path).Type)), definite, holdsForNull);
            case ComparisonFilter { Value: not SetScalar } comparison:
                return Compare(comparison, definite, holdsForNull);
            case ValueFilter own when OwnDates.Read(own, Beside, Alone(own.Left, own.Right), NotHeldOtherwise, holdsForNull) is { } read:
                return Test(read, definite, holdsForNull);
            case ValueInFilter own when OwnDates.Read(own, Beside, Alone(own.Value), NotHeldOtherwise) is { } read:
                return Test(read, definite);
            case ValueFilter chosen when ValueChoices.Apart(chosen, IsHeldOtherwise, holdsForNull) is { } apart:
                return Test(apart, definite);
            case ValueInFilter chosen when ValueChoices.Apart(chosen, IsHeldOtherwise) is { } apart:
                return Test(apart, definite);
            case ValueFilter values:
                return Ranged(values) is { } range ? Test(range, definite, holdsForNull) : Compare(values, definite, holdsForNull);
            case ValueInFilter among:
                return Among(among, definite);
            case InFilter among:
                return Among(new ValueInFilter(Column(among.Member), among.Values), definite);
            case ValueTextFilter text:
                return Matches(Computed(text.Text), text.Match, Computed(text.Part), text.IgnoresCase, definite);
            case StringFilter text:
                return Matches(Computed(Column(text.Member)), text.Operator switch
                {
                    StringOperator.StartsWith => TextMatch.StartsWith,
                    StringOperator.EndsWith => TextMatch.EndsWith,
                    _ => TextMatch.Contains,
                }, Literal(text.Value), ignoresCase: false, definite);
            case TextFilter { CanMatch: false }:
                return "false";
            case TextFilter text:
                var tested = Computed(Column(text.Member));
                return Matches(text.Case == TextCase.Ignore ? tested : new Term($"{(text.Case == TextCase.Lower ? "LOWER" : "UPPER")}({tested.Sql})", tested.Nullable),
                    text.Match, Literal(text.Value), text.Case == TextCase.Ignore, definite);
            case EmptyTextFilter { OrWhiteSpace: true } blank:
                return $"(TRIM({Written(Computed(blank.Text))}, {Json(WhiteSpace.All)}) = \"\")";
            case EmptyTextFilter empty:
                var emptied = Computed(empty.Text);
                return emptied.Nullable ? Definite($"({Present(emptied)} IN (\"\", null))", definite) : $"({emptied.Sql} = \"\")";
            default:
                throw Unsupported($"a test of the kind '{filter.GetType().Name}'");
        }
    }

    private static string Definite(string test, bool definite) => definite ? $"({test} ?? false)" : test;

    /// <summary>A date computed from a member, or a double cast to a float, and compared with a value, asked of the member itself.</summary>
    private QueryFilter? Ranged(ValueFilter values) =>
        SingleRange.Over(values, column => Of(column).Term.Form != CosmosStoredForm.Value, hasInfinities: false) is { } reads ? reads
        : (Kept(values.Left) ?? Kept(values.Right))?.Term.Form == CosmosStoredForm.UtcDate
            // A member declared with a date storage holds moments; any other is compared by the clock its text starts with.
            ? DateRanges.Over(values, keepsOffsets: false, (_, date) => OwnDates.Moment(date))
            : DateRanges.Over(values, keepsOffsets: true, (_, date) => date);

    /// <summary>
    ///     What a date of the application's is beside a member: the moment it is where the member is kept in UTC, and beside any
    ///     other, which is compared by the clock its text starts with, the clock the serializer would write of it.
    /// </summary>
    private Func<DateTime, DateTime>? Beside(QueryValue source) => source is ConstantValue ? null : Kept(source)?.Term.Form switch
    {
        CosmosStoredForm.UtcDate => OwnDates.Moment,
        CosmosStoredForm.Date => date => forms.Clock(Kept(source)!.Value.Member, date),
        _ => OwnDates.Clock,
    };

    private Func<DateTime, DateTime> Alone(params QueryValue[] values) =>
        values.SelectMany(OwnDates.Sources).Any(source => Beside(source) == OwnDates.Moment) ? OwnDates.Moment : OwnDates.Clock;

    /// <summary>A date that is not stored as one is refused.</summary>
    private static bool NotHeldOtherwise(ColumnValue column) => false;

    private const int LongestOfRanges = 256;

    private string Among(ValueInFilter among, bool definite)
    {
        // JSON has no NaN, so no document holds one as a number, and nothing equals it.
        if (Kept(among.Value) is null && among.Values.Any(each => each is float or double))
        {
            among = new ValueInFilter(among.Value, among.Values.Where(each => each is not (float.NaN or double.NaN)).Distinct().ToList());
        }
        if (among.Values.Count == 0)
        {
            return "false";
        }

        if (among.Value is ColumnValue written)
        {
            // A converter may write a null too, which is then the text it writes.
            if (Of(written).Null is not null && among.Values.Contains(null))
            {
                return Test(new LogicalFilter(LogicalOperator.Or,
                    [new ComparisonFilter(written.Path, ComparisonOperator.Equal, null), new InFilter(written.Path, among.Values.Where(each => each is not null).ToList())]), definite);
            }

        }

        if (Kept(among.Value) is { Term.Computes: false } kept)
        {
            // A number that is no value of the member's type is equal to none.
            among = new ValueInFilter(among.Value, among.Values.Where(each => !CosmosNumber.IsNaN(each) || kept.Type.IsInstanceOfType(each))
                .Select(each => each is null ? (null, 0) : Fitted(each, kept)).Where(each => each.Beside == 0).Select(each => each.Value).ToList());
            if (among.Values.Count == 0)
            {
                return "false";
            }
        }

        // Each year of a list is a range of its own, and so is each day.
        if (!(among.Value is WidenedValue && among.Values.Count > LongestOfRanges)
            && among.Values.Select(value => Ranged(new ValueFilter(among.Value, ComparisonOperator.Equal, new ConstantValue(value, value?.GetType() ?? typeof(object))))).ToList() is var ranges
            && ranges.TrueForAll(range => range is not null))
        {
            return Test(new LogicalFilter(LogicalOperator.Or, ranges!), definite);
        }

        // Two bounds each make a long list of floats a longer query than Cosmos DB takes: there each document's is rounded instead, off no index.
        _singles |= IsSingle(among.Value.Type) && among.Values.Count > LongestOfRanges;

        // So is each of a list of dates, or of a few floats, that a member of the document is, or is not, one of.
        if (among.Value is ColumnValue column
            && (Of(column).Term.Form is CosmosStoredForm.Date or CosmosStoredForm.UtcDate || (!_singles && Of(column).Term.Form == CosmosStoredForm.Value && IsSingle(column.Type))))
        {
            // JSON has no infinity either.
            var tests = among.Values.Where(each => each is not float single || float.IsFinite(single))
                .Select(each => (QueryFilter)new ComparisonFilter(column.Path, ComparisonOperator.Equal, each)).ToList();
            return tests.Count == 0 ? "false" : Test(new LogicalFilter(LogicalOperator.Or, tests), definite);
        }

        var stored = Kept(among.Value);
        if (stored is null && among.Values.Any(each => each is double.PositiveInfinity or double.NegativeInfinity || (!_singles && each is float.PositiveInfinity or float.NegativeInfinity)))
        {
            // Only a float the store computed can be past every other.
            return Among(new ValueInFilter(among.Value, among.Values.Where(each => each is not (double.PositiveInfinity or double.NegativeInfinity
                or float.PositiveInfinity or float.NegativeInfinity)).ToList()), definite);
        }

        if (among.Values.Any(each => each is not (null or decimal)))
        {
            WrittenAlike(stored);
        }

        var value = !_singles && among.Value is ColumnValue property && Of(property) is { Null: not null, Term.Form: not (CosmosStoredForm.Date or CosmosStoredForm.UtcDate) } own
            ? own.Property
            : Comparable(among.Value, stored, IsMoment(among.Value.Type));
        var values = string.Join(", ", among.Values
            .SelectMany(each => each is decimal && stored is { Term.Computes: false } several
                ? forms.Writings(several.Member, each)
                : [Constant(each, stored, IsMoment(among.Value.Type)).Sql]).Distinct());
        return value.Nullable ? Definite($"({Present(value)} IN ({values}))", definite) : $"({value.Sql} IN ({values}))";
    }

    /// <summary>A member compared with a value.</summary>
    private string Compare(ComparisonFilter comparison, bool definite, bool holdsForNull)
    {
        var stored = Of(Column(comparison.Member));
        if (comparison.Value is null && stored.Null is { } none)
        {
            return $"(({stored.Sql} ?? null) {(comparison.Operator == ComparisonOperator.Equal ? "IN" : "NOT IN")} (null, {none}))";
        }

        var (given, beside) = (comparison.Value, 0);
        if (given is not null && !stored.Term.Computes)
        {
            if (CosmosNumber.IsNaN(given))
            {
                return !EnumOrder.IsOrdered(comparison.Operator) ? comparison.Operator == ComparisonOperator.Equal ? "false" : "true"
                    : throw Unsupported($"'{stored.Member.Name}' beside NaN, which nothing is before or after");
            }

            (var fitted, beside) = Fitted(given, stored);
            if (beside != 0 && !EnumOrder.IsOrdered(comparison.Operator))
            {
                // No value of the member's type is equal to it.
                return comparison.Operator == ComparisonOperator.Equal ? "false" : "true";
            }

            comparison = new ComparisonFilter(comparison.Member, comparison.Operator, fitted);
        }

        switch (stored.Term.Form)
        {
            case CosmosStoredForm.Label when comparison.Value is not null && EnumOrder.IsOrdered(comparison.Operator):
                // An enum kept as its labels orders by its members' values: the labels whose member satisfies the comparison.
                var labels = EnumOrder.Satisfying(stored.Type, comparison.Operator, given!);
                var held = labels.Select(label => forms.Holds(stored.Member, label)).OfType<string>().ToList();
                var satisfies = held.Count == 0 ? "false" : $"({stored.Sql} IN ({string.Join(", ", held)}))";
                return !stored.Term.Nullable ? satisfies
                    : holdsForNull ? $"(IS_NULL({Present(stored.Term)}) OR {satisfies})"
                    : Definite(satisfies, definite && held.Count > 0);
            case CosmosStoredForm.Sortable when comparison.Value is not null && EnumOrder.IsOrdered(comparison.Operator):
                // Beside 12:00:00.5, which is written as a whole second, a document's 12:00:00 is before it and not equal to it.
                return Ordered(stored, (beside != 0 ? beside : forms.Kept(stored.Member, comparison.Value), comparison.Operator) switch
                {
                    (< 0, ComparisonOperator.GreaterThanOrEqual) => ComparisonOperator.GreaterThan,
                    (< 0, ComparisonOperator.LessThan) => ComparisonOperator.LessThanOrEqual,
                    (> 0, ComparisonOperator.GreaterThan) => ComparisonOperator.GreaterThanOrEqual,
                    (> 0, ComparisonOperator.LessThanOrEqual) => ComparisonOperator.LessThan,
                    (_, var op) => op,
                }, Constant(comparison.Value, stored, moments: false), definite, holdsForNull);
            case CosmosStoredForm.Value or CosmosStoredForm.Label or CosmosStoredForm.Sortable or CosmosStoredForm.Other
                when stored.Null is not null && !EnumOrder.IsOrdered(comparison.Operator) && comparison.Value is not (decimal or float):
                WrittenAlike(stored);
                return Compare(stored.Property, comparison.Operator, Constant(comparison.Value, Kept(stored), moments: false), definite, holdsForNull);
            case CosmosStoredForm.Date or CosmosStoredForm.UtcDate when comparison.Value is DateTime or DateTimeOffset
                                                                       && (stored.Term.Form == CosmosStoredForm.UtcDate || (stored.Type == typeof(DateTime) && comparison.Value is DateTime)):
                return Bounded(stored, comparison.Operator, comparison.Value, definite, holdsForNull);
            case CosmosStoredForm.Date when stored.Type == typeof(DateTimeOffset) && comparison is { Value: DateTimeOffset moment, Operator: not ComparisonOperator.NotEqual }:
                return Near(comparison, moment, stored.Term, definite, holdsForNull);
            case CosmosStoredForm.Value when IsSingle(stored.Type) && comparison.Value is float single && float.IsFinite(single):
                return Rounded(stored.Term, comparison.Operator, single, definite, holdsForNull);
            default:
                return Compare(new ValueFilter(Column(comparison.Member), comparison.Operator, new ConstantValue(comparison.Value, comparison.Value?.GetType() ?? typeof(object))),
                    definite, holdsForNull);
        }
    }

    /// <summary>A member's order beside a value, by what its converter writes of each: the text of a null is before some value or after it, and a null is neither.</summary>
    private string Ordered(Stored stored, ComparisonOperator op, Term bound, bool definite, bool holdsForNull) =>
        stored.Null is null ? Compare(stored.Term, op, bound, definite, holdsForNull)
        : holdsForNull ? $"(NOT {Ordered(stored, Reversed(op), bound, definite: true, holdsForNull: false)})"
        : Definite($"({stored.Sql} {Symbol(op)} {bound.Sql} AND {stored.Sql} != {stored.Null})", definite);

    /// <summary>
    ///     A moment of the document compared with a value. Its text starts with its own clock, which is at most 14 hours away from
    ///     UTC's: a clock farther than that from the value answers by itself, off an index, and only one near it is moved to UTC.
    /// </summary>
    private string Near(ComparisonFilter comparison, DateTimeOffset value, Term member, bool definite, bool holdsForNull)
    {
        var op = comparison.Operator;
        if (holdsForNull && member.Nullable)
        {
            return $"(NOT {Near(new ComparisonFilter(comparison.Member, Reversed(op), comparison.Value), value, member, definite: true, holdsForNull: false)})";
        }

        var exact = Compare(new ValueFilter(Column(comparison.Member), op, new ConstantValue(value, typeof(DateTimeOffset))), definite: false, holdsForNull: false);
        var second = new DateTime(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerSecond);
        if (second - DateTime.MinValue < Farthest || DateTime.MaxValue - second < Farthest)
        {
            return Definite(exact, definite && member.Nullable);
        }

        // By whole seconds, whose texts sort as they do whatever follows them.
        var (from, until) = ($"{member.Sql} >= {Json(Clock(second - Farthest))}", $"{member.Sql} < {Json(Clock(second + Farthest))}");
        return Definite(op switch
        {
            ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual => $"({member.Sql} >= {Json(Clock(second + Farthest))} OR ({from} AND {exact}))",
            ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual => $"({member.Sql} < {Json(Clock(second - Farthest))} OR ({until} AND {exact}))",
            _ => $"({from} AND {until} AND {exact})",
        }, definite && member.Nullable);
    }

    /// <summary>
    ///     A float of the document compared with a value. The document may hold it with its own digits (<c>0.1</c>, as the serializer
    ///     writes it) or with a double's (<c>0.10000000149011612</c>, as an increment leaves it): it is every number up to halfway to
    ///     the next float on either side, which an index serves.
    /// </summary>
    private static string Rounded(Term member, ComparisonOperator op, float value, bool definite, bool holdsForNull)
    {
        if (holdsForNull && member.Nullable)
        {
            return $"(NOT {Rounded(member, Reversed(op), value, definite: true, holdsForNull: false)})";
        }

        var (least, most, even) = SingleRange.Of(value);
        var (from, to) = (Number(least), Number(most));
        var (atLeast, atMost) = (even ? ">=" : ">", even ? "<=" : "<");
        var test = op switch
        {
            ComparisonOperator.Equal => Is(),
            ComparisonOperator.NotEqual => $"(NOT {Is()})",
            ComparisonOperator.GreaterThan => $"({member.Sql} {(even ? ">" : ">=")} {to})",
            ComparisonOperator.GreaterThanOrEqual => $"({member.Sql} {atLeast} {from})",
            ComparisonOperator.LessThan => $"({member.Sql} {(even ? "<" : "<=")} {from})",
            _ => $"({member.Sql} {atMost} {to})",
        };
        return !member.Nullable ? test : op == ComparisonOperator.NotEqual ? $"({test} ?? true)" : Definite(test, definite);

        string Is() => $"({member.Sql} {atLeast} {from} AND {member.Sql} {atMost} {to})";
    }

    /// <summary>Two values compared.</summary>
    private string Compare(ValueFilter values, bool definite, bool holdsForNull)
    {
        var stored = Kept(values.Left) ?? Kept(values.Right);
        var moments = IsMoment(values.Left.Type) || IsMoment(values.Right.Type);
        var (left, right) = (Comparable(values.Left, stored, moments), Comparable(values.Right, stored, moments));
        if (!left.IsAs(right) || (EnumOrder.IsOrdered(values.Operator) && left.Form is CosmosStoredForm.Label or CosmosStoredForm.Other))
        {
            throw Unsupported($"'{stored?.Member.Name}' here, which a document does not hold as the value it reads as");
        }

        var (asked, constant) = values.Right is ConstantValue known ? (values.Left, known) : (values.Right, values.Left as ConstantValue);
        if (constant is { Value: decimal } && stored is { Term.Computes: false } several && forms.WritesEqualApart(several.Member))
        {
            var among = Among(new ValueInFilter(asked, [constant.Value]), definite || values.Operator == ComparisonOperator.NotEqual);
            return values.Operator == ComparisonOperator.Equal ? among : $"(NOT {among})";
        }

        if (constant is not { Value: null or decimal })
        {
            WrittenAlike(stored);
        }

        return Compare(left, values.Operator, right, definite, holdsForNull);
    }

    /// <summary>Refuses to tell by its text whether a member is equal, where a converter writes equal values as more than one.</summary>
    private void WrittenAlike(Stored? stored)
    {
        if (stored is { Term.Computes: false } member && forms.WritesEqualApart(member.Member))
        {
            throw Unsupported($"'{member.Member.Name}' here, equal values of which a converter writes as different texts");
        }
    }

    private string Compare(Term left, ComparisonOperator op, Term right, bool definite, bool holdsForNull)
    {
        var (nullable, both) = (left.Nullable || right.Nullable, left.Nullable && right.Nullable);
        switch (op)
        {
            case ComparisonOperator.Equal:
                // Two that have no value are equal, whether each is null in the document or not in it.
                return Definite(both ? $"({Present(left)} = {Present(right)})" : $"({left.Sql} = {right.Sql})", definite && nullable);
            case ComparisonOperator.NotEqual:
                var unequal = both ? $"({Present(left)} != {Present(right)})" : $"({left.Sql} != {right.Sql})";
                return nullable ? $"({unequal} ?? true)" : unequal;
            case var _ when holdsForNull && nullable:
                return $"(NOT {Compare(left, Reversed(op), right, definite: true, holdsForNull: false)})";
            case ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThanOrEqual when both:
                // Cosmos DB finds a null no less than another.
                return Definite(Bind(left, one => Bind(right, other => $"(NOT IS_NULL({one}) AND {one} {Symbol(op)} {other})")), definite);
            default:
                return Definite($"({left.Sql} {Symbol(op)} {right.Sql})", definite && nullable);
        }
    }

    private static string Symbol(ComparisonOperator op) => op switch
    {
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "Not an order."),
    };

    private static ComparisonOperator Reversed(ComparisonOperator op) => op switch
    {
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
        _ => ComparisonOperator.GreaterThan,
    };

    private static string Matches(Term text, TextMatch match, Term part, bool ignoresCase, bool definite)
    {
        var test = match == TextMatch.Equals && !ignoresCase
            ? $"({text.Sql} = {part.Sql})"
            : $"{match switch
            {
                TextMatch.Equals => "STRINGEQUALS",
                TextMatch.StartsWith => "STARTSWITH",
                TextMatch.EndsWith => "ENDSWITH",
                _ => "CONTAINS",
            }}({text.Sql}, {part.Sql}{(ignoresCase ? ", true" : string.Empty)})";
        return Definite(test, definite && (text.Nullable || part.Nullable));
    }

    // ---------------------------------------------------------------- a date against a value

    /// <summary>
    ///     A date of the document compared with a value by the text the document holds, which an index serves. The text is a
    ///     clock, its fraction without trailing zeros, and then <c>Z</c>, an offset, or nothing. Texts sort as their clocks do,
    ///     but for one: <c>Z</c> sorts after a fraction, so <c>10:00:00Z</c> follows <c>10:00:00.5Z</c>.
    /// </summary>
    private string Bounded(Stored date, ComparisonOperator op, object value, bool definite, bool holdsForNull)
    {
        var (member, utc) = (date.Term.Sql, date.Term.Form == CosmosStoredForm.UtcDate);
        var moment = utc ? DateStorageRules.ToUtc(value, precision: -1)!.Value : forms.Clock(date.Member, (DateTime)value);
        if (holdsForNull && date.Term.Nullable)
        {
            return $"(NOT {Bounded(date, Reversed(op), value, definite: true, holdsForNull: false)})";
        }

        var test = op switch
        {
            ComparisonOperator.Equal => Is(),
            ComparisonOperator.NotEqual => $"(NOT {Is()})",
            ComparisonOperator.GreaterThanOrEqual => From(moment),
            ComparisonOperator.LessThan => Before(moment),
            // Past the last date there is none.
            ComparisonOperator.GreaterThan => moment == DateTime.MaxValue ? $"({member} > {Json(Clock(moment) + "Z")})" : From(moment.AddTicks(1)),
            _ => moment == DateTime.MaxValue ? $"({member} <= {Json(Clock(moment) + "Z")})" : Before(moment.AddTicks(1)),
        };
        return !date.Term.Nullable ? test : op == ComparisonOperator.NotEqual ? $"({test} ?? true)" : Definite(test, definite);

        string Is()
        {
            var clock = Clock(moment);
            return utc ? $"({member} = {Json(clock + "Z")})"
                // Between a plus and a full stop there is the minus alone, so these are the texts whose clock an offset follows.
                : $"({member} IN ({Json(clock + "Z")}, {Json(clock)}) OR ({member} >= {Json(clock + "+")} AND {member} < {Json(clock + ".")}))";
        }

        string From(DateTime bound) => Earlier(bound) is { Count: > 0 } earlier
            ? $"({member} >= {Json(Clock(bound))} AND {member} NOT IN ({string.Join(", ", earlier.Select(Json))}))"
            : $"({member} >= {Json(Clock(bound))})";

        string Before(DateTime bound) => Earlier(bound) is { Count: > 0 } earlier
            ? $"({member} < {Json(Clock(bound))} OR {member} IN ({string.Join(", ", earlier.Select(Json))}))"
            : $"({member} < {Json(Clock(bound))})";

        // The texts that sort after a bound and are before it: its own clock with a part of its fraction.
        static List<string> Earlier(DateTime bound)
        {
            var clock = Clock(bound);
            var point = clock.IndexOf('.');
            return point < 0 ? []
                : [.. Enumerable.Range(point, clock.Length - point).Where(length => length == point || clock[length - 1] is not ('0' or '.')).Select(length => clock[..length] + "Z")];
        }
    }

    /// <summary>A date's clock as a document holds it, without what follows it.</summary>
    private static string Clock(DateTime moment) => moment.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- values

    /// <summary>A value to compare with another: a date as its clock, or as its clock in UTC where one of the two has an offset.</summary>
    private Term Comparable(QueryValue value, Stored? stored, bool moments)
    {
        if (value is ConstantValue constant)
        {
            return Constant(constant.Value, stored, moments);
        }

        var term = Value(value, stored);
        return moments ? Instant(term) : Clock(term);
    }

    /// <summary>A value to compute with.</summary>
    private Term Computed(QueryValue value) => Computed(value, Kept(value));

    private Term Computed(QueryValue value, Stored? stored) => Value(value, stored) is { Computes: true } term
        ? term
        : throw Unsupported($"what is computed from '{stored?.Member.Name}', which a document does not hold as the value it reads as");

    private Term Value(QueryValue value, Stored? stored)
    {
        switch (value)
        {
            case ColumnValue or EnclosingValue:
                var member = value is ColumnValue column ? Of(column).Term : Of((EnclosingValue)value).Term;
                return _singles && IsSingle(value.Type) && member.Form == CosmosStoredForm.Value ? Single(member) : member;
            case ConstantValue { Value: DateTimeOffset moment } when stored is not { Term.Form: CosmosStoredForm.UtcDate }:
                return new Term(Json(moment.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)), Simple: true, Form: CosmosStoredForm.Date);
            case ConstantValue constant:
                return Constant(constant.Value, stored, moments: false);
            case NegatedValue negated:
                return Computed(negated.Operand) is var number ? number with { Sql = $"(- {number.Sql})", Simple = false } : default;
            case WidenedValue widened when IsSingle(widened.Type) && !IsSingle(widened.Operand.Type):
                return Single(Computed(widened.Operand));
            case WidenedValue widened:
                return Value(widened.Operand, stored);
            case TruncatedValue truncated:
                return Call("TRUNC", Computed(truncated.Operand));
            case DefaultedValue defaulted:
                return Default(Value(defaulted.Value, stored), Value(defaulted.Other, stored), defaulted.Type);
            case ConditionalValue conditional:
                var (whenTrue, otherwise) = (Value(conditional.WhenTrue, stored), Value(conditional.Otherwise, stored));
                return Either(whenTrue, otherwise).As($"({Test(conditional.Test, definite: false)} ? {whenTrue.Sql} : {otherwise.Sql})", whenTrue.Nullable || otherwise.Nullable);
            case ArithmeticValue arithmetic:
                return Arithmetic(arithmetic);
            case FunctionValue function:
                // The year of a date, and its day, are read off its own clock.
                return Function(OwnDates.OnItsClock(function, OwnDates.Clock));
            default:
                throw Unsupported($"a value of the kind '{value.GetType().Name}'");
        }
    }

    /// <summary>A value, or another where it is null or not in the document.</summary>
    private Term Default(Term value, Term other, Type type)
    {
        if (!value.Nullable)
        {
            return value;
        }

        var unwrapped = Unwrapped(type);
        var there = value.Form is CosmosStoredForm.Other or CosmosStoredForm.Sortable or CosmosStoredForm.Label ? "IS_DEFINED({0}) AND NOT IS_NULL({0})"
            : value.Form != CosmosStoredForm.Value ? "IS_STRING({0})"
            : unwrapped == typeof(bool) ? "IS_BOOL({0})"
            : unwrapped.IsEnum || ValueInterpreter.IsNumber(unwrapped) ? "IS_NUMBER({0})"
            : "IS_STRING({0})";
        return Either(value, other).As(Bind(value, sql => $"({string.Format(CultureInfo.InvariantCulture, there, sql)} ? {sql} : {other.Sql})"), other.Nullable);
    }

    /// <summary>The one of two values that says how a document holds either.</summary>
    private static Term Either(Term one, Term other)
    {
        if (one.IsAs(other) || other.Sql == "null")
        {
            return one;
        }

        if (one.Sql == "null")
        {
            return other;
        }

        // Beside a date, a value is a clock: a date without what follows it.
        return one.Computes && other.Computes
            ? one.Form == CosmosStoredForm.Date || (other.Form != CosmosStoredForm.Date && one.Form == CosmosStoredForm.UtcDate) ? one : other
            : throw Unsupported("a choice between a value and one a document does not hold as the value it reads as");
    }

    private Term Arithmetic(ArithmeticValue arithmetic)
    {
        var (left, right) = (Computed(arithmetic.Left), Computed(arithmetic.Right));
        var nullable = left.Nullable || right.Nullable;
        // What is computed from whole numbers is one, and a double's last digits are the ones C# gives.
        var exact = Unwrapped(arithmetic.Type) == typeof(decimal) && !(IsWhole(arithmetic.Left) && IsWhole(arithmetic.Right));
        switch (arithmetic.Operator)
        {
            case ArithmeticOperator.Add when exact:
                return new Term(Of("+"), nullable);
            case ArithmeticOperator.Subtract when exact:
                return new Term(Of("-"), nullable);
            case ArithmeticOperator.Add:
                return OfItsType(new Term($"({left.Sql} + {right.Sql})", nullable));
            case ArithmeticOperator.Subtract:
                return OfItsType(new Term($"({left.Sql} - {right.Sql})", nullable));
            case ArithmeticOperator.Multiply:
                return OfItsType(Exact(new Term($"({left.Sql} * {right.Sql})", nullable), exact));
            case ArithmeticOperator.DivideWhole:
                return new Term($"INTDIV({left.Sql}, {right.Sql})", nullable || !IsKnown(arithmetic.Right));
            case ArithmeticOperator.Divide:
                return OfItsType(Exact(Divided("/"), Unwrapped(arithmetic.Type) == typeof(decimal)));
            case ArithmeticOperator.Remainder when exact:
                return Divided("%", Left);
            case ArithmeticOperator.Remainder:
                return Divided("%");
            default:
                throw Unsupported(arithmetic.Operator.ToString());
        }

        // A sum keeps the digits its greater side has, however small it is itself.
        string Of(string op) => Bind(left, one => Bind(right, other => Rounded($"({one} {op} {other})", $"(ABS({one}) + ABS({other}))")));

        // What a double leaves of 0.3 by 0.1 is a little less than 0.1, since 0.3 / 0.1 is a little less than 3: a quotient as
        // near a whole number as a double can miss it by is that number.
        string Left() => Bind(left, one => Bind(right, other => Bind(new Term($"({one} / {other})"), times =>
            Rounded($"({one} - {other} * (ABS({times} - ROUND({times})) <= ABS({times}) * 5e-16 ? ROUND({times}) : TRUNC({times})))", $"ABS({one})"))));

        // What is computed from floats is a double, rounded to a float once: for one operation of two floats that is what C# has.
        Term OfItsType(Term computed) => IsSingle(arithmetic.Type) ? Single(computed) : computed;

        // By zero C# throws, and Cosmos DB fails the whole query.
        Term Divided(string op, Func<string>? compute = null) => IsKnown(arithmetic.Right)
            ? new Term(compute?.Invoke() ?? $"({left.Sql} {op} {right.Sql})", nullable)
            : new Term(Bind(right, by =>
            {
                right = new Term(by, right.Nullable, Simple: true);
                return $"({by} = 0 ? undefined : {compute?.Invoke() ?? $"({left.Sql} {op} {by})"})";
            }), Nullable: true);

        static bool IsKnown(QueryValue value) => value is ConstantValue { Value: { } known } && Convert.ToDouble(known, CultureInfo.InvariantCulture) != 0
                                                 || value is WidenedValue widened && IsKnown(widened.Operand);
    }

    /// <summary>A decimal as a decimal has it, of the 15 digits a double is sure of.</summary>
    private Term Exact(Term number, bool exact) => exact
        ? new Term(Bind(number with { Simple = false }, value => Rounded(value, $"ABS({value})")), number.Nullable)
        : number;

    /// <summary>A number rounded to 15 digits, counted from the first one of a magnitude.</summary>
    private static string Rounded(string value, string magnitude)
    {
        // A small one is rounded as a whole number: how many digits ROUND takes after the point is not documented.
        var places = $"(14 - FLOOR(LOG10({magnitude})))";
        return $"({magnitude} = 0 ? 0 : {magnitude} < 1 ? ROUND({value} * POWER(10, {places})) / POWER(10, {places}) : ROUND({value}, {places}))";
    }

    /// <summary>
    ///     The number a float is: the nearest one of 24 binary digits, and of two as near, the even one. A document holds the
    ///     fewest decimal digits that tell a float from any other, and as a double 0.1 is not the number 0.1f is. The smallest have
    ///     fewer digits, and from halfway past the largest it is infinity, which <see cref="Infinite" /> stands for.
    /// </summary>
    private Term Single(Term number) => new(Bind(number with { Simple = false }, value =>
        $"({value} = 0 ? 0 : ABS({value}) >= 3.4028235677973366E+38 ? ({value} < 0 ? {Number(-Infinite)} : {Number(Infinite)}) : " +
        $"{Bind(new Term($"(ABS({value}) < 1.1754943508222875E-38 ? POWER(2, 149) : POWER(2, 23 - FLOOR(LOG(ABS({value}), 2))))"), scale => $"({Bind(new Term($"({value} * {scale})"), ToEven)} / {scale})")})"), number.Nullable);

    /// <summary>Past any float, multiplied by one or divided by one, and still a double when squared.</summary>
    private const double Infinite = 1E150;

    private static string ToEven(string value) => $"(ABS({value} - TRUNC({value})) = 0.5 ? 2 * ROUND({value} / 2) : ROUND({value}))";

    private static bool IsSingle(Type type) => Unwrapped(type) == typeof(float);

    /// <summary>Whether a value is computed from a float, or is one that is computed.</summary>
    private static bool ComputesSingles(QueryValue value) => value switch
    {
        ArithmeticValue arithmetic => IsSingle(arithmetic.Type) || Reads(arithmetic.Left) || Reads(arithmetic.Right),
        FunctionValue function => IsSingle(function.Type) || function.Arguments.Any(Reads),
        WidenedValue widened => IsSingle(widened.Type) || Reads(widened.Operand),
        TruncatedValue truncated => Reads(truncated.Operand),
        NegatedValue negated => ComputesSingles(negated.Operand),
        DefaultedValue defaulted => Reads(defaulted.Value) || Reads(defaulted.Other),
        ConditionalValue conditional => Reads(conditional.WhenTrue) || Reads(conditional.Otherwise),
        _ => false,
    };

    private static bool Reads(QueryValue value) => IsSingle(value.Type) || ComputesSingles(value);

    /// <summary>Whether a value is a float a document holds, with whatever digits.</summary>
    private static bool IsRead(QueryValue value) => IsSingle(value.Type) && value is not ConstantValue;

    private static bool IsWhole(QueryValue value) => value switch
    {
        ConstantValue constant => constant.Value is not null && Whole.IsMatch(Number(constant.Value)),
        WidenedValue widened => IsWhole(widened.Operand),
        ArithmeticValue { Operator: not ArithmeticOperator.Divide } arithmetic => IsWhole(arithmetic.Left) && IsWhole(arithmetic.Right),
        _ => ValueInterpreter.Integral(value.Type) || value.Type.IsEnum,
    };

    // ---------------------------------------------------------------- functions

    private Term Function(FunctionValue function)
    {
        var arguments = function.Arguments;
        switch (function.Function)
        {
            case ValueFunction.Length:
                return Call("LENGTH", Computed(arguments[0]));
            case ValueFunction.Count:
                return Counted(arguments[0]);
            case ValueFunction.Concat:
                var parts = arguments.Select(part => part.Type == typeof(string) ? Written(Computed(part)) : Digits(Computed(part))).ToList();
                return new Term(parts is [var only] ? only : $"CONCAT({string.Join(", ", parts)})");
            case ValueFunction.Substring:
                var (text, start) = (Computed(arguments[0]), Computed(arguments[1]));
                return arguments.Count > 2
                    ? Call("SUBSTRING", text, start, Computed(arguments[2]))
                    : new Term(Bind(text, whole => $"SUBSTRING({whole}, {start.Sql}, LENGTH({whole}))"), text.Nullable || start.Nullable);
            case ValueFunction.Replace:
                return Call("REPLACE", Computed(arguments[0]), Computed(arguments[1]), arguments[2] is ConstantValue { Value: null } ? Literal(string.Empty) : Computed(arguments[2]));
            case ValueFunction.Trim:
                return Call("TRIM", Computed(arguments[0]), Letters());
            case ValueFunction.TrimStart:
                return Call("LTRIM", Computed(arguments[0]), Letters());
            case ValueFunction.TrimEnd:
                return Call("RTRIM", Computed(arguments[0]), Letters());
            case ValueFunction.Lower:
                return Call("LOWER", Computed(arguments[0]));
            case ValueFunction.Upper:
                return Call("UPPER", Computed(arguments[0]));
            case ValueFunction.Year:
                return Computed(arguments[0]) is var dated ? new Term(Year(dated.Sql), dated.Nullable) : default;
            case ValueFunction.Month:
                return Part(5);
            case ValueFunction.Day:
                return Part(8);
            case ValueFunction.Hour:
                return Part(11);
            case ValueFunction.Minute:
                return Part(14);
            case ValueFunction.Second:
                return Part(17);
            case ValueFunction.DayOfYear:
                return InItsYear(DayOfYear);
            case ValueFunction.DayOfWeek:
                // Counted from the first day of the year 1, a Monday.
                return InItsYear(day => $"((365 * ({day}.y - 1) + FLOOR(({day}.y - 1) / 4) - FLOOR(({day}.y - 1) / 100) + FLOOR(({day}.y - 1) / 400) + {DayOfYear(day)}) % 7)");
            case ValueFunction.Date:
                return Computed(arguments[0]) is var moment
                    ? new Term($"CONCAT(LEFT({moment.Sql}, 10), \"T00:00:00\")", moment.Nullable)
                    : default;
            case ValueFunction.AddMonths or ValueFunction.AddTicks or ValueFunction.AddDays or ValueFunction.AddHours or ValueFunction.AddMinutes or ValueFunction.AddSeconds:
                return Moved(function);
            case ValueFunction.Abs:
                return Call("ABS", Computed(arguments[0]));
            case ValueFunction.Sign:
                return Call("SIGN", Computed(arguments[0]));
            case ValueFunction.RoundToEven:
                return ToDigits(number => Bind(number, ToEven));
            case ValueFunction.RoundAwayFromZero:
                return ToDigits(number => $"ROUND({number.Sql})");
            case ValueFunction.Floor:
                return ToDigits(number => $"FLOOR({number.Sql})");
            case ValueFunction.Ceiling:
                return ToDigits(number => $"CEILING({number.Sql})");
            case ValueFunction.Truncate:
                return ToDigits(number => $"TRUNC({number.Sql})");
            case ValueFunction.Min:
                return Extreme("<=", ">");
            case ValueFunction.Max:
                return Extreme(">=", "<");
            case ValueFunction.Sqrt:
                // Below zero C# answers that it is not a number, which compares as a null does; Cosmos DB fails the query.
                return new Term(Bind(Computed(arguments[0]), number => $"({number} >= 0 ? SQRT({number}) : undefined)"), Nullable: true);
            case ValueFunction.Power:
                return new Term(Bind(Computed(arguments[0]), number => Bind(Computed(arguments[1]), exponent =>
                    $"({number} > 0 OR ({exponent} = FLOOR({exponent}) AND ({number} != 0 OR {exponent} >= 0)) ? POWER({number}, {exponent}) : undefined)")), Nullable: true);
            default:
                throw Unsupported($"'{function.Method ?? function.Function.ToString()}'");
        }

        // What a trimming takes off: the letters it was given, or white space.
        Term Letters() => Literal(arguments.Count > 1 ? (string)((ConstantValue)arguments[1]).Value! : WhiteSpace.All);

        Term Part(int position) => Computed(arguments[0]) is var date
            ? new Term($"(StringToNumber(CONCAT(\"1\", SUBSTRING({date.Sql}, {position}, 2))) - 100)", date.Nullable)
            : default;

        Term InItsYear(Func<string, string> compute)
        {
            var date = Computed(arguments[0]);
            return new Term(Bind(date, text => Bind(new Term($"{{y: {Year(text)}, m: {Two(text, 5)}, d: {Two(text, 8)}}}"), compute)), date.Nullable);

            static string Two(string text, int position) => $"StringToNumber(CONCAT(\"1\", SUBSTRING({text}, {position}, 2))) - 100";
        }

        static string DayOfYear(string day) =>
            $"(FLOOR(275 * {day}.m / 9) - ({day}.m > 2 ? ({day}.y % 4 = 0 AND ({day}.y % 100 != 0 OR {day}.y % 400 = 0) ? 1 : 2) : 0) + {day}.d - 30)";

        Term ToDigits(Func<Term, string> round)
        {
            var number = Computed(arguments[0]);
            var digits = arguments.Count > 1 ? Convert.ToInt32(((ConstantValue)arguments[1]).Value, CultureInfo.InvariantCulture) : 0;
            if (digits == 0)
            {
                return new Term(round(number), number.Nullable);
            }

            var (scale, exact) = (Number(Math.Pow(10, digits)), Unwrapped(function.Type) == typeof(decimal));
            var scaled = Exact(new Term($"({number.Sql} * {scale})", number.Nullable), exact);
            return Exact(new Term($"({round(scaled)} / {scale})", number.Nullable), exact);
        }

        Term Extreme(string first, string second)
        {
            var (one, other) = (Computed(arguments[0]), Computed(arguments[1]));
            return new Term(Bind(one, a => Bind(other, b => $"({a} {first} {b} ? {a} : {a} {second} {b} ? {b} : undefined)")), one.Nullable || other.Nullable);
        }
    }

    /// <summary>How many a list of the document holds.</summary>
    private Term Counted(QueryValue list)
    {
        var stored = Listed(list);
        return forms.IsList(stored.Member)
            ? new Term($"ARRAY_LENGTH({stored.Term.Sql})", stored.Term.Nullable)
            : throw Unsupported($"the count of '{stored.Member.Name}', which a document does not hold as an array");
    }

    private Stored Listed(QueryValue list) => list switch
    {
        ColumnValue column => Of(column),
        EnclosingValue outer => Of(outer),
        _ => throw Unsupported("the count of a list that is not the document's own"),
    };

    /// <summary>
    ///     What has to be there for a test to answer: C# throws over the count of a list that is null, so a document without the
    ///     list meets neither the test nor its negation, and no write takes it for its lack. A choice asks for what it chooses
    ///     alone (<c>x.Tags == null ? 0 : x.Tags.Count</c>), and <c>??</c> says itself what to do without.
    /// </summary>
    private string? Needed(QueryFilter filter) => filter switch
    {
        ValueFilter values => Both(Needed(values.Left), Needed(values.Right)),
        ValueInFilter among => Needed(among.Value),
        ValueTextFilter text => Both(Needed(text.Text), Needed(text.Part)),
        EmptyTextFilter empty => Needed(empty.Text),
        _ => null,
    };

    private string? Needed(QueryValue value)
    {
        switch (value)
        {
            case FunctionValue { Function: ValueFunction.Count, Arguments: [var list] }:
                return $"IS_ARRAY({Listed(list).Term.Sql})";
            case FunctionValue function:
                return function.Arguments.Select(Needed).Aggregate((string?)null, Both);
            case ArithmeticValue arithmetic:
                return Both(Needed(arithmetic.Left), Needed(arithmetic.Right));
            case NegatedValue negated:
                return Needed(negated.Operand);
            case WidenedValue widened:
                return Needed(widened.Operand);
            case TruncatedValue truncated:
                return Needed(truncated.Operand);
            case DefaultedValue defaulted:
                return Both(IsCount(defaulted.Value) ? null : Needed(defaulted.Value),
                    Needed(defaulted.Other) is { } other ? $"({Present(Value(defaulted.Value, null))} != null OR {other})" : null);
            case ConditionalValue conditional:
                var (whenTrue, otherwise) = (Needed(conditional.WhenTrue), Needed(conditional.Otherwise));
                var test = Test(conditional.Test, definite: true);
                // A test that lacks what it needs answers nothing, and the choice would take that for a no.
                return Both(Reads(conditional.Test) ? $"IS_BOOL({test})" : null,
                    whenTrue is null && otherwise is null ? null : $"({test} ? {whenTrue ?? "true"} : {otherwise ?? "true"})");
            default:
                return null;
        }

        static bool IsCount(QueryValue value) => value is WidenedValue widened ? IsCount(widened.Operand) : value is FunctionValue { Function: ValueFunction.Count };

        bool Reads(QueryFilter test) => test is LogicalFilter logical ? logical.Operands.Any(Reads) : test is NegatedOrderFilter negated ? Reads(negated.Reversed) : Needed(test) is not null;
    }

    private static string? Both(string? one, string? other) => one is null ? other : other is null || other == one ? one : $"({one} AND {other})";

    /// <summary>A date's year. A number does not start with a zero, so the year of four digits is read with a one before it.</summary>
    private static string Year(string date) => $"(StringToNumber(CONCAT(\"1\", LEFT({date}, 4))) - 10000)";

    /// <summary>A function that answers nothing for a null, or for a property that is not in the document.</summary>
    private static Term Call(string name, params Term[] arguments) =>
        new($"{name}({string.Join(", ", arguments.Select(argument => argument.Sql))})", arguments.Any(argument => argument.Nullable));

    /// <summary>A text added to another, where a null is an empty one.</summary>
    private string Written(Term text) => text.Nullable ? Bind(text, value => $"(IS_STRING({value}) ? {value} : \"\")") : text.Sql;

    private string Digits(Term number) => number.Nullable ? Bind(number, value => $"(IS_NUMBER({value}) ? ToString({value}) : \"\")") : $"ToString({number.Sql})";

    // ---------------------------------------------------------------- dates

    /// <summary>
    ///     A date's clock, to compare with another's: what follows it left out, whether <c>Z</c>, an offset or nothing, and the
    ///     zeros its fraction may end in. C# compares two <see cref="DateTime" />s by their clocks, whatever their kind.
    /// </summary>
    private Term Clock(Term date) => date.Form switch
    {
        CosmosStoredForm.UtcDate => new Term($"RTRIM({date.Sql}, \"Z\")", date.Nullable),
        CosmosStoredForm.Date => new Term(Bind(date, text => Bind(new Term($"(INDEX_OF({text}, \":\", 19) > 0 ? LEFT({text}, LENGTH({text}) - 6) : RTRIM({text}, \"Z\"))", date.Nullable), Trimmed)), date.Nullable),
        // One computed already, or no date.
        _ => date,
    };

    private static string Trimmed(string clock) => $"(INDEX_OF({clock}, \".\") > 0 ? RTRIM(RTRIM({clock}, \"0\"), \".\") : {clock})";

    /// <summary>A date's clock in UTC, to compare with another's: two that have an offset are compared by the moment they are.</summary>
    private Term Instant(Term date) => date.Form != CosmosStoredForm.Date
        ? Clock(date)
        : new Term(Bind(date, text => $"(INDEX_OF({text}, \":\", 19) > 0 ? {Moved($"LEFT({text}, LENGTH({text}) - 6)", [("mi", $"(- {Offset(text)})")])} : {Bind(new Term($"RTRIM({text}, \"Z\")", date.Nullable), Trimmed)})"),
            date.Nullable);

    /// <summary>A date's offset in minutes.</summary>
    private static string Offset(string date) =>
        $"((SUBSTRING({date}, LENGTH({date}) - 6, 1) = \"-\" ? -1 : 1) * ((StringToNumber(CONCAT(\"1\", SUBSTRING({date}, LENGTH({date}) - 5, 2))) - 100) * 60 + StringToNumber(CONCAT(\"1\", RIGHT({date}, 2))) - 100))";

    /// <summary>A date moved by amounts known beforehand or computed, as C# moves it, each day of 24 hours.</summary>
    private Term Moved(FunctionValue function)
    {
        // The moves from the first to the last, with those of a known length added up.
        var moves = new Stack<(ValueFunction Function, QueryValue By)>();
        QueryValue date = function;
        for (; date is FunctionValue
             {
                 Function: ValueFunction.AddMonths or ValueFunction.AddTicks or ValueFunction.AddDays or ValueFunction.AddHours or ValueFunction.AddMinutes or ValueFunction.AddSeconds,
                 Arguments: [var moved, var by],
             } move; date = moved)
        {
            moves.Push((move.Function, by));
        }

        var steps = new List<(string Unit, string Amount)>();
        var nullable = false;
        long span = 0;
        foreach (var (move, by) in moves)
        {
            if (move == ValueFunction.AddTicks)
            {
                span += (long)((ConstantValue)by).Value!;
                continue;
            }

            Known();
            var amount = Computed(by);
            nullable |= amount.Nullable;
            var (unit, ticks) = move switch
            {
                ValueFunction.AddMonths => ("mm", 0),
                ValueFunction.AddDays => ("dd", TimeSpan.TicksPerDay),
                ValueFunction.AddHours => ("hh", TimeSpan.TicksPerHour),
                ValueFunction.AddMinutes => ("mi", TimeSpan.TicksPerMinute),
                _ => ("ss", TimeSpan.TicksPerSecond),
            };
            if (ticks == 0 || IsWhole(by))
            {
                steps.Add((unit, amount.Sql));
                continue;
            }

            // Cosmos DB moves a date by whole units, and C# by the ticks of what is left of one too.
            steps.Add((unit, $"TRUNC({amount.Sql})"));
            steps.Add(("ns", $"({Bind(amount, value => $"TRUNC(({value} - TRUNC({value})) * {ticks})")} * 100)"));
        }

        Known();
        var start = Computed(date);
        nullable |= start.Nullable;
        if (steps.Count == 0)
        {
            return start;
        }

        // A date that has an offset keeps it.
        return !IsMoment(function.Type)
            ? new Term(Moved(Clock(start).Sql, steps), nullable)
            : new Term(Bind(start, text => $"CONCAT({Moved(Clock(new Term(text, start.Nullable, Simple: true, start.Form)).Sql, steps)}, (INDEX_OF({text}, \":\", 19) > 0 ? RIGHT({text}, 6) : \"Z\"))"),
                nullable, Form: CosmosStoredForm.Date);

        void Known()
        {
            if (span / TimeSpan.TicksPerDay is not 0 and var days)
            {
                steps.Add(("dd", days.ToString(CultureInfo.InvariantCulture)));
            }

            if (span % TimeSpan.TicksPerDay is not 0 and var rest)
            {
                steps.Add(("ns", (rest * 100).ToString(CultureInfo.InvariantCulture)));
            }

            span = 0;
        }
    }

    /// <summary>
    ///     A clock moved by whole units. <c>DateTimeAdd</c> answers nothing before the year 1601, so an earlier date is moved
    ///     from 2000 years later, whose calendar is the same, and back.
    /// </summary>
    private string Moved(string clock, IReadOnlyList<(string Unit, string Amount)> steps) => Bind(new Term(clock), from =>
    {
        var ages = $"({from} < \"4000\" ? 2000 : 0)";
        var start = $"CONCAT(ToString({Year(from)} + {ages}), SUBSTRING(CONCAT({from}, (LENGTH({from}) > 19 ? \"\" : \".\"), \"0000000\"), 4, 23), \"Z\")";
        return Bind(new Term(steps.Aggregate(start, (date, step) => $"DateTimeAdd(\"{step.Unit}\", {step.Amount}, {date})")),
            to => $"CONCAT(SUBSTRING(ToString(10000 + {Year(to)} - {ages}), 1, 4), RTRIM(RTRIM(SUBSTRING({to}, 4, 23), \"0\"), \".\"))");
    });

    // ---------------------------------------------------------------- members

    /// <summary>The first member a value is, or chooses, that a document does not hold as the value it reads as.</summary>
    private Stored? Kept(QueryValue value) => value switch
    {
        ColumnValue column => Kept(Of(column)),
        EnclosingValue outer => Kept(Of(outer)),
        WidenedValue widened => Kept(widened.Operand),
        DefaultedValue defaulted => Kept(defaulted.Value) ?? Kept(defaulted.Other),
        ConditionalValue conditional => Kept(conditional.WhenTrue) ?? Kept(conditional.Otherwise),
        FunctionValue { Function: ValueFunction.AddMonths or ValueFunction.AddTicks or ValueFunction.AddDays or ValueFunction.AddHours or ValueFunction.AddMinutes or ValueFunction.AddSeconds } moved =>
            Kept(moved.Arguments[0]),
        _ => null,
    };

    private static Stored? Kept(Stored stored) => stored.Term.Form == CosmosStoredForm.Value ? null : stored;

    /// <summary>Whether a member is compared by what a converter writes, and has no value to choose.</summary>
    private bool IsHeldOtherwise(ColumnValue column) => !Of(column).Term.Computes;

    private ColumnValue Column(string path) => new(path, Known(row, path).Type);

    private Stored Of(ColumnValue column) => Of(row, column.Path);

    private Stored Of(EnclosingValue outer) => Of(enclosing[outer.Member.Parameter], outer.Member.Path);

    private Stored Of(ParameterExpression owner, string path)
    {
        var member = Known(owner, path);
        var index = _read.IndexOf((owner, path));
        if (index < 0)
        {
            index = _read.Count;
            _read.Add((owner, path));
            _members.Add(member);
        }

        var nullable = false;
        for (Expression? step = member; !nullable && step is MemberExpression access;)
        {
            nullable = access.Member is PropertyInfo each ? MemberNullability.CanBeNull(each) : !access.Type.IsValueType || Nullable.GetUnderlyingType(access.Type) is not null;
            step = access.Expression;
            while (step is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast)
            {
                step = cast.Operand;
            }

            if (step is MemberExpression { Type: var list } && forms.HasNoMembers(list))
            {
                throw Unsupported($"'{access.Member.Name}' of a list, which a document holds as an array; call Count() to count it");
            }
        }

        var property = CosmosMarker.Member(index);
        var term = new Term(property, nullable, Simple: true, forms.Of(member.Member), forms.ConverterOf(member.Member));
        var none = forms.NullOf(member.Member);
        return new Stored(none is null ? term : term.As($"((({property} = {none}) ?? false) ? null : {property})", nullable: true), member.Member, none, property);
    }

    private MemberExpression Known(ParameterExpression owner, string path) =>
        Member(owner, path, taken) ?? throw Unsupported($"'{path}', which is no member of a '{owner.Type.Name}'");

    /// <summary>A member by its path, read through a nullable as the SDK names it; <c>null</c> for one the owner's type does not have.</summary>
    public static MemberExpression? Member(ParameterExpression owner, string path, IReadOnlyDictionary<(ParameterExpression, string), MemberExpression> taken)
    {
        if (taken.TryGetValue((owner, path), out var known))
        {
            return known;
        }

        Expression current = owner;
        foreach (var name in path.Split('.'))
        {
            var from = Nullable.GetUnderlyingType(current.Type) is { } type ? Expression.Convert(current, type) : current;
            var members = from.Type.GetMember(name, MemberTypes.Property | MemberTypes.Field, BindingFlags.Public | BindingFlags.Instance);
            if ((Array.Find(members, each => each.DeclaringType == from.Type) ?? members.FirstOrDefault()) is not { } member)
            {
                return null;
            }

            current = Expression.MakeMemberAccess(from, member);
        }

        return current as MemberExpression;
    }

    // ---------------------------------------------------------------- constants

    /// <summary>A value of the application's, as a document holds it beside a member.</summary>
    /// <param name="value">The value.</param>
    /// <param name="stored">The member it is compared with, or stands for, where a document holds that otherwise than as its value.</param>
    /// <param name="moments">Whether dates are compared by the moment they are.</param>
    private Term Constant(object? value, Stored? stored, bool moments)
    {
        switch (value)
        {
            case null:
                return (stored is { Term.Computes: false } absent ? absent.Term : default).As("null", nullable: true, simple: true);
            case var _ when stored is { Term.Computes: false } member:
                return member.Term.As(forms.Json(member.Member, Typed(value, member)), nullable: false, simple: true);
            case DateTime or DateTimeOffset when stored is { Term.Form: CosmosStoredForm.UtcDate }:
                return Literal(Clock(DateStorageRules.ToUtc(value, precision: -1)!.Value));
            case DateTimeOffset moment:
                return Literal(Clock(moment.UtcDateTime));
            case DateTime moment:
                return Literal(Clock(moments ? moment.ToUniversalTime() : moment));
            case string or char:
                return Literal(value.ToString()!);
            case bool flag:
                return new Term(flag ? "true" : "false", Simple: true);
            case float single when _singles:
                return new Term(Number(float.IsInfinity(single) ? Math.CopySign(Infinite, single) : (double)single), Simple: true);
            case var _ when value.GetType().IsEnum || ValueInterpreter.IsNumber(value.GetType()):
                return new Term(Number(value), Simple: true);
            default:
                throw Unsupported($"a value of the type '{value.GetType().Name}'");
        }
    }

    /// <summary>A value as one of the member's own type, which alone its converter writes: C# compares an enum as its number.</summary>
    private object Typed(object value, Stored member) => Fitted(value, member) is (var typed, 0) ? typed
        : throw Unsupported(string.Create(CultureInfo.InvariantCulture, $"'{member.Member.Name}' beside {value}, which a '{member.Type.Name}' cannot be"));

    /// <summary>A value as one of the member's own type, or the nearest one and on which side of the value it is (<see cref="CosmosNumber.As" />).</summary>
    private (object Value, int Beside) Fitted(object value, Stored member)
    {
        var type = member.Type;
        var isInfinite = value is double.PositiveInfinity or double.NegativeInfinity or float.PositiveInfinity or float.NegativeInfinity;
        if (isInfinite && (type == typeof(double) || type == typeof(float)))
        {
            // JSON has no infinity, and a converter may write one all the same, as a text.
            var infinity = Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
            return forms.Holds(member.Member, infinity) is null ? CosmosNumber.As(type, value) : (infinity, 0);
        }

        if (type.IsInstanceOfType(value))
        {
            return (value, 0);
        }

        if (!(type.IsEnum || ValueInterpreter.IsNumber(type)) || !(value is Enum || ValueInterpreter.IsNumber(value.GetType())))
        {
            throw Unsupported($"'{member.Member.Name}' beside a value of the type '{value.GetType().Name}'");
        }

        return CosmosNumber.IsSeveral(type, value)
            ? throw Unsupported(string.Create(CultureInfo.InvariantCulture, $"'{member.Member.Name}' beside {value}, to which C# finds more than one '{type.Name}' equal"))
            : CosmosNumber.As(type, value);
    }

    private static string Number(object value) => value switch
    {
        double.NaN or double.PositiveInfinity or double.NegativeInfinity or float.NaN or float.PositiveInfinity or float.NegativeInfinity => throw Unsupported($"the number {value}"),
        Enum member => Number(Convert.ChangeType(member, Enum.GetUnderlyingType(member.GetType()), CultureInfo.InvariantCulture)),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => throw Unsupported($"a value of the type '{value.GetType().Name}'"),
    };

    private static Term Literal(string text) => new(Json(text), Simple: true);

    private static string Json(string text) => JsonSerializer.Serialize(text);

    // ---------------------------------------------------------------- expressions

    /// <summary>The value, a null in place of a property that is not in the document.</summary>
    private static string Present(Term value) => !value.Nullable || value.Sql == "null" ? value.Sql : $"({value.Sql} ?? null)";

    /// <summary>Names a value used more than once, so that it is computed once.</summary>
    private string Bind(Term value, Func<string, string> body)
    {
        if (value.Simple)
        {
            return body(value.Sql);
        }

        var name = string.Create(CultureInfo.InvariantCulture, $"eq{_bound++}");
        return $"(SELECT VALUE {body(name)} FROM (SELECT VALUE {Present(value)}) {name})";
    }

    private static bool IsMoment(Type type) => Unwrapped(type) == typeof(DateTimeOffset);

    private static Type Unwrapped(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static NotSupportedException Unsupported(string what) => new($"Cosmos DB has no exact expression for {what}.");
}
