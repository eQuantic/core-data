using System.Linq.Expressions;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     Unit tests for the reusable <see cref="FilterInterpreter" /> — pure expression analysis, no store. Proves it
///     produces the right dialect-agnostic filter model for every shape it claims to support.
/// </summary>
[TestFixture]
public sealed class FilterInterpreterTests
{
    [Test]
    public void Equality_becomes_a_comparison()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == 5);

        Assert.That(filter.Member, Is.EqualTo("TenantId"));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.Equal));
        Assert.That(filter.Value, Is.EqualTo(5));
    }

    private static class Remote
    {
        public static bool Always() => throw new InvalidOperationException("The store runs this.");
    }

    [Test]
    public void A_clause_that_is_known_decides_or_goes_away()
    {
        string? name = null;
        Sample? wanted = null;
        var all = true;
        static string Shape(Expression<Func<Sample, bool>> predicate) => FilterInterpreter.Interpret(predicate) switch
        {
            ConstantFilter known => known.Value ? "all" : "none",
            ComparisonFilter comparison => $"{comparison.Member} {comparison.Operator} {comparison.Value}",
            var other => other.GetType().Name,
        };

        Assert.Multiple(() =>
        {
            Assert.That(Shape(x => name == null || x.Name == name), Is.EqualTo("all"));
            Assert.That(Shape(x => wanted == null || x.Name == wanted.Name), Is.EqualTo("all"));
            Assert.That(Shape(x => x.TenantId == 5 || all), Is.EqualTo("all"));
            Assert.That(Shape(x => x.TenantId == 5 && !all), Is.EqualTo("none"));
            Assert.That(Shape(x => !(x.TenantId == 5 && !all)), Is.EqualTo("all"));
            Assert.That(Shape(x => !(x.TenantId == 5 || all)), Is.EqualTo("none"));
            Assert.That(Shape(x => all && x.TenantId == 5), Is.EqualTo("TenantId Equal 5"));
            Assert.That(Shape(x => x.TenantId == 5 || !all), Is.EqualTo("TenantId Equal 5"));
            Assert.That(Shape(x => true), Is.EqualTo("all"));
            Assert.That(Shape(x => false), Is.EqualTo("none"));
        });
    }

    [Test]
    public void A_normalized_predicate_keeps_no_known_clause()
    {
        string? name = null;
        var all = true;
        static string Text(Expression<Func<Sample, bool>> predicate) => PredicateNormalizer.Normalize(predicate).Body.ToString();
        static bool Keep(Expression node) => node is MethodCallExpression call && call.Method.DeclaringType == typeof(Remote);

        Assert.Multiple(() =>
        {
            Assert.That(Text(x => name == null || x.Name == name), Is.EqualTo("True"));
            Assert.That(Text(x => x.IsActive || all), Is.EqualTo("True"));
            Assert.That(Text(x => x.IsActive && (x.TenantId == 5 || !all)), Is.EqualTo("(x.IsActive AndAlso (x.TenantId == 5))"));
            Assert.That(Text(x => !(x.IsActive && !all)), Is.EqualTo("True"));
            Assert.That(Text(x => x.Tags.Any(tag => name == null || tag == name)), Is.EqualTo("x.Tags.Any(tag => True)"));
        });

        Expression<Func<Sample, bool>> remote = x => (name == null || x.Name == name) && Remote.Always() && x.TenantId == 5;
        Assert.That(PredicateNormalizer.Normalize(remote, Keep).Body.ToString(), Is.EqualTo("(Always() AndAlso (x.TenantId == 5))"));
        Expression<Func<Sample, string>> projection = x => x.Name;
        Assert.That(PredicateNormalizer.Normalize(projection), Is.SameAs(projection));
        Expression<Func<Sample, bool>> plain = x => x.IsActive;
        Assert.That(PredicateNormalizer.Normalize(plain), Is.SameAs(plain), "nothing to rewrite");
    }

    [Test]
    public void Range_becomes_a_comparison()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.Total > 100m);

        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.GreaterThan));
        Assert.That(filter.Value, Is.EqualTo(100m));
    }

    [Test]
    public void Reversed_comparison_is_flipped()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => 100m < x.Total);

        Assert.That(filter.Member, Is.EqualTo("Total"));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.GreaterThan));
    }

    [Test]
    public void Not_equal_becomes_a_comparison()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.Name != "x");
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.NotEqual));
    }

    [Test]
    public void And_becomes_a_logical_conjunction()
    {
        var filter = (LogicalFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == 5 && x.Total > 1m);

        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.And));
        Assert.That(filter.Operands, Has.Count.EqualTo(2));
    }

    [Test]
    public void Or_over_different_members_stays_a_disjunction()
    {
        var filter = (LogicalFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == 5 || x.Total > 1m);
        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Or));
    }

    [Test]
    public void Or_of_equalities_on_one_member_folds_into_in()
    {
        var filter = (InFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == 1 || x.TenantId == 2 || x.TenantId == 3);

        Assert.That(filter.Member, Is.EqualTo("TenantId"));
        Assert.That(filter.Values, Is.EqualTo(new object?[] { 1, 2, 3 }));
    }

    [Test]
    public void Array_contains_member_becomes_in()
    {
        var ids = new[] { 1, 2, 3 };
        var filter = (InFilter)FilterInterpreter.Interpret<Sample>(x => ids.Contains(x.TenantId));

        Assert.That(filter.Member, Is.EqualTo("TenantId"));
        Assert.That(filter.Values, Is.EqualTo(new object?[] { 1, 2, 3 }));
    }

    [Test]
    public void List_contains_member_becomes_in()
    {
        var names = new List<string> { "a", "b" };
        var filter = (InFilter)FilterInterpreter.Interpret<Sample>(x => names.Contains(x.Name));

        Assert.That(filter.Member, Is.EqualTo("Name"));
        Assert.That(filter.Values, Is.EqualTo(new object?[] { "a", "b" }));
    }

    [Test]
    public void Member_collection_contains_value_becomes_contains()
    {
        var filter = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => x.Tags.Contains("vip"));

        Assert.That(filter.Member, Is.EqualTo("Tags"));
        Assert.That(filter.Value, Is.EqualTo("vip"));
        Assert.That(filter.Key, Is.False);
    }

    [Test]
    public void A_member_array_contains_value_becomes_contains()
    {
        // Compiled as C# 14, which binds the call to MemoryExtensions.Contains over a span of the array.
        var filter = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => x.EventTypes.Contains("user.created"));

        Assert.That(filter.Member, Is.EqualTo("EventTypes"));
        Assert.That(filter.Value, Is.EqualTo("user.created"));
        Assert.That(filter.Key, Is.False);
    }

    [Test]
    public void A_member_array_contains_value_becomes_contains_once_normalized()
    {
        var filter = (CollectionFilter)FilterInterpreter.Interpret(
            PredicateNormalizer.Normalize<System.Linq.Expressions.Expression<Func<Sample, bool>>>(x => x.EventTypes.Contains("user.created")));

        Assert.That(filter.Member, Is.EqualTo("EventTypes"));
        Assert.That(filter.Value, Is.EqualTo("user.created"));
    }

    [Test]
    public void A_member_sequence_contains_value_as_a_static_call_becomes_contains()
    {
        var array = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => Enumerable.Contains(x.EventTypes, "user.created"));
        Assert.That(array.Member, Is.EqualTo("EventTypes"));

        var list = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => x.Codes.Contains(3));
        Assert.That(list.Member, Is.EqualTo("Codes"));
        Assert.That(list.Value, Is.EqualTo(3));
    }

    [Test]
    public void Two_membership_tests_of_a_member_array_stay_two()
    {
        var either = (LogicalFilter)FilterInterpreter.Interpret<Sample>(x => x.EventTypes.Contains("*") || x.EventTypes.Contains("user.created"));

        Assert.That(either.Operator, Is.EqualTo(LogicalOperator.Or));
        Assert.That(either.Operands, Is.All.InstanceOf<CollectionFilter>());
    }

    [Test]
    public void A_membership_test_with_its_own_comparer_is_refused()
    {
        Assert.That(() => FilterInterpreter.Interpret<Sample>(x => x.EventTypes.Contains("A", StringComparer.OrdinalIgnoreCase)),
            Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void A_list_of_characters_is_searched_as_any_other()
    {
        var filter = (CollectionFilter)FilterInterpreter.Interpret<Graded>(x => x.Letters.Contains('a'));

        Assert.That(filter.Member, Is.EqualTo("Letters"));
        Assert.That(filter.Value, Is.EqualTo('a'));
    }

    private sealed class Graded
    {
        public char[] Letters { get; set; } = [];
    }

    [Test]
    public void A_value_written_as_an_initializer_is_a_value()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Priced>(x => x.Amount == new Money { Value = 5, Tags = { "net" }, Unit = { Name = "EUR" } });

        Assert.That(filter.Member, Is.EqualTo("Amount"));
        Assert.That((filter.Value as Money)?.Value, Is.EqualTo(5));
        Assert.That((filter.Value as Money)?.Unit.Name, Is.EqualTo("EUR"));

        var read = Assert.Throws<NotSupportedException>(() => FilterInterpreter.Interpret<Priced>(x => x.Amount == new Money { Value = x.Quantity }));
        Assert.That(read!.Message, Does.Contain(nameof(Money)), "one that reads the row is no value beforehand");
    }

    private sealed class Priced
    {
        public Money? Amount { get; set; }

        public decimal Quantity { get; set; }
    }

    private sealed class Money
    {
        public decimal Value { get; set; }

        public List<string> Tags { get; } = [];

        public Currency Unit { get; } = new();
    }

    private sealed class Currency
    {
        public string Name { get; set; } = "";
    }

    [Test]
    public void A_folded_text_matches_either_case_when_the_test_ignores_it()
    {
        Assert.That(FilterInterpreter.Interpret<Sample>(x => x.Name.Trim().ToLower().Contains("AB", StringComparison.OrdinalIgnoreCase)), Is.InstanceOf<ValueTextFilter>());
        Assert.That(FilterInterpreter.Interpret<Sample>(x => x.Name.Trim().ToLower().Contains("AB")), Is.InstanceOf<ConstantFilter>());
    }

    /// <summary>The interpreter hands the days over as they were given, and a store that compares moments reads them off the calendar.</summary>
    [Test]
    public void A_day_in_a_list_is_the_day_on_the_wall_whatever_its_kind()
    {
        var days = new[] { new DateTime(2026, 7, 8, 0, 0, 0, DateTimeKind.Local), new DateTime(2026, 7, 9), new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc) };
        var filter = (ValueInFilter)FilterInterpreter.Interpret<Moment>(x => days.Contains(x.At.AddMonths(1).Date));

        var read = (ValueInFilter)OwnDates.Read(filter, source => OwnDates.IsDay(source) ? OwnDates.Clock : OwnDates.Moment, OwnDates.Moment, _ => false)!;

        Assert.That(filter.Values, Is.EqualTo(days));
        Assert.That(read.Values.Cast<DateTime>().Select(day => (day.Day, day.Hour, day.Kind)),
            Is.EqualTo(new[] { (8, 0, DateTimeKind.Utc), (9, 0, DateTimeKind.Utc), (10, 0, DateTimeKind.Utc) }));
    }

    private sealed class Moment
    {
        public DateTime At { get; set; }
    }

    [Test]
    public void A_row_that_no_one_declared_is_not_taken_for_the_one_tested()
    {
        var other = Expression.Parameter(typeof(Sample), "other");
        var tested = Expression.Parameter(typeof(Sample), "tested");
        var predicate = Expression.Lambda<Func<Sample, bool>>(Expression.Equal(Expression.Property(tested, nameof(Sample.TenantId)), Expression.Property(other, nameof(Sample.TenantId))), tested);

        Assert.That(FilterInterpreter.Interpret(predicate), Is.InstanceOf<ComparisonFilter>().With.Property(nameof(ComparisonFilter.Value)).InstanceOf<ParameterMember>());
        Assert.Throws<NotSupportedException>(() => FilterInterpreter.Interpret(FilterInterpreter.ToNode(predicate).Body), "a part of a predicate does not say which row is which");
    }

    [Test]
    public void A_marker_named_Contains_is_a_function()
    {
        var filter = (FunctionFilter)FilterInterpreter.Interpret<Sample>(x => FullText.Contains(x.Name, "word"));

        Assert.That(filter.Function, Is.EqualTo("Contains"));
        Assert.That(filter.Member, Is.EqualTo("Name"));
        Assert.That(filter.Arguments, Is.EqualTo(new object?[] { "word" }));

        // A third argument is one of the marker's own, not a comparer.
        var near = (FunctionFilter)FilterInterpreter.Interpret<Sample>(x => FullText.Contains(x.Name, "word", 3));
        Assert.That(near.Arguments, Is.EqualTo(new object?[] { "word", 3 }));
    }

    private static class FullText
    {
        public static bool Contains(string text, string word) => text.Contains(word);

        public static bool Contains(string text, string word, int distance) => distance >= 0 && text.Contains(word);
    }

    [Test]
    public void Member_map_contains_key_becomes_contains_key()
    {
        var filter = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => x.Attributes.ContainsKey("tier"));

        Assert.That(filter.Member, Is.EqualTo("Attributes"));
        Assert.That(filter.Value, Is.EqualTo("tier"));
        Assert.That(filter.Key, Is.True);
    }

    [Test]
    public void Boolean_member_becomes_equality_to_true()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.IsActive);

        Assert.That(filter.Member, Is.EqualTo("IsActive"));
        Assert.That(filter.Value, Is.EqualTo(true));
    }

    [Test]
    public void Negated_boolean_member_becomes_equality_to_false()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => !x.IsActive);
        Assert.That(filter.Value, Is.EqualTo(false));
    }

    [Test]
    public void Negated_comparison_is_pushed_into_the_operator()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => !(x.Total > 100m));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.LessThanOrEqual));
    }

    [Test]
    public void Captured_variable_is_partial_evaluated()
    {
        var tenant = 7;
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == tenant);
        Assert.That(filter.Value, Is.EqualTo(7));
    }

    [Test]
    public void Inline_constructed_value_is_evaluated_at_translation_time()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.CreatedAt >= new DateTime(2026, 1, 1));

        Assert.That(filter.Member, Is.EqualTo("CreatedAt"));
        Assert.That(filter.Value, Is.EqualTo(new DateTime(2026, 1, 1)));
    }

    [Test]
    public void Static_member_value_is_evaluated_at_translation_time()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.Name == string.Empty);
        Assert.That(filter.Value, Is.EqualTo(""));
    }

    [Test]
    public void StartsWith_becomes_a_string_filter()
    {
        var filter = (StringFilter)FilterInterpreter.Interpret<Sample>(x => x.Name.StartsWith("al"));

        Assert.That(filter.Member, Is.EqualTo("Name"));
        Assert.That(filter.Operator, Is.EqualTo(StringOperator.StartsWith));
        Assert.That(filter.Value, Is.EqualTo("al"));
    }

    [Test]
    public void String_contains_is_a_string_filter_while_collection_contains_stays_contains()
    {
        var text = (StringFilter)FilterInterpreter.Interpret<Sample>(x => x.Name.Contains("mid"));
        Assert.That(text.Operator, Is.EqualTo(StringOperator.Contains));

        var collection = (CollectionFilter)FilterInterpreter.Interpret<Sample>(x => x.Tags.Contains("vip"));
        Assert.That(collection.Member, Is.EqualTo("Tags"));
    }

    [Test]
    public void Instance_function_over_a_member_becomes_a_computed_value()
    {
        // ToLower()/ToUpper() compared with a value are text tests of their own (QueryPredicateInterpretationTests).
        var filter = (ValueFilter)FilterInterpreter.Interpret<Sample>(x => x.Name.Trim() == "abc");
        var trimmed = (FunctionValue)filter.Left;

        Assert.That((trimmed.Function, trimmed.Method), Is.EqualTo((ValueFunction.Trim, "Trim")), "an application may have mapped the name");
        Assert.That(((ColumnValue)trimmed.Arguments.Single()).Path, Is.EqualTo("Name"));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.Equal));
        Assert.That(((ConstantValue)filter.Right).Value, Is.EqualTo("abc"));
    }

    [Test]
    public void A_function_the_engine_gives_no_meaning_to_stays_a_function_filter()
    {
        var filter = (FunctionFilter)FilterInterpreter.Interpret<Sample>(x => Sound(x.Name) == "abc");

        Assert.That((filter.Function, filter.Member), Is.EqualTo(("Sound", "Name")));
        Assert.That((filter.Operator, filter.Value), Is.EqualTo((ComparisonOperator.Equal, (object)"abc")));

        var normalized = (FunctionValue)((ValueFilter)FilterInterpreter.Interpret<Sample>(x => x.Name.Normalize() == "abc")).Left;
        Assert.That((normalized.Function, normalized.Method), Is.EqualTo((ValueFunction.Named, "Normalize")), "a method of a text nobody mapped");
    }

    private static string Sound(string value) => value;

    [Test]
    public void Marker_function_of_a_date_is_the_part_it_names()
    {
        var filter = (ValueFilter)FilterInterpreter.Interpret<Sample>(x => Db.Year(x.CreatedAt) == 2026);
        var year = (FunctionValue)filter.Left;

        Assert.That((year.Function, year.Method), Is.EqualTo((ValueFunction.Year, "Year")));
        Assert.That(((ColumnValue)year.Arguments.Single()).Path, Is.EqualTo("CreatedAt"));
        Assert.That(((ConstantValue)filter.Right).Value, Is.EqualTo(2026));
    }

    [Test]
    public void Predicate_marker_function_carries_its_arguments()
    {
        var filter = (FunctionFilter)FilterInterpreter.Interpret<Sample>(x => Db.Like(x.Name, "a%"));

        Assert.That(filter.Function, Is.EqualTo("Like"));
        Assert.That(filter.Operator, Is.Null);
        Assert.That(filter.Arguments, Is.EqualTo(new object?[] { "a%" }));
    }

    [Test]
    public void CompareTo_against_zero_normalizes_to_the_direct_comparison()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Sample>(x => x.Name.CompareTo("m") > 0);

        Assert.That(filter.Member, Is.EqualTo("Name"));
        Assert.That(filter.Operator, Is.EqualTo(ComparisonOperator.GreaterThan));
        Assert.That(filter.Value, Is.EqualTo("m"));
    }

    [Test]
    public void An_operand_computed_from_the_row_is_a_value_on_its_side()
    {
        var filter = (ValueFilter)FilterInterpreter.Interpret<Sample>(x => x.TenantId == x.Name.Length);

        Assert.That(((ColumnValue)filter.Left).Path, Is.EqualTo("TenantId"));
        Assert.That(((FunctionValue)filter.Right).Function, Is.EqualTo(ValueFunction.Length));
    }

    [Test]
    public void A_negated_comparison_of_a_nullable_member_keeps_the_rows_whose_member_is_null()
    {
        // C# lifts the comparison, and a lifted comparison is false for null: its negation holds there.
        var filter = (LogicalFilter)FilterInterpreter.Interpret<Ticket>(x => !(x.Escalation >= Priority.High));

        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Or));
        var reversed = (ComparisonFilter)filter.Operands[0];
        Assert.That((reversed.Member, reversed.Operator, reversed.Value), Is.EqualTo(("Escalation", ComparisonOperator.LessThan, (object)3)));
        var isNull = (ComparisonFilter)filter.Operands[1];
        Assert.That((isNull.Member, isNull.Operator, isNull.Value), Is.EqualTo(("Escalation", ComparisonOperator.Equal, (object?)null)));
    }

    [Test]
    public void A_negated_comparison_with_a_captured_nullable_value_keeps_the_rows_whose_member_is_null()
    {
        // No conversion marks the lift here: both sides are already nullable, the captured value folded to a constant.
        Priority? high = Priority.High;
        var filter = (LogicalFilter)FilterInterpreter.Interpret<Ticket>(x => !(x.Escalation >= high));

        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Or));
        var isNull = (ComparisonFilter)filter.Operands[1];
        Assert.That((isNull.Member, isNull.Operator, isNull.Value), Is.EqualTo(("Escalation", ComparisonOperator.Equal, (object?)null)));
    }

    [Test]
    public void A_negated_comparison_of_two_members_keeps_the_rows_where_either_is_null()
    {
        var reversed = (ValueFilter)((NegatedOrderFilter)FilterInterpreter.Interpret<Ticket>(x => !(x.Escalation > x.Escalation))).Reversed;

        Assert.That(reversed.Operator, Is.EqualTo(ComparisonOperator.LessThanOrEqual));
    }

    [Test]
    public void A_negated_comparison_of_a_member_that_cannot_be_null_is_the_reversed_comparison()
    {
        var filter = (ComparisonFilter)FilterInterpreter.Interpret<Ticket>(x => !(x.Priority >= Priority.High));

        Assert.That((filter.Member, filter.Operator), Is.EqualTo(("Priority", ComparisonOperator.LessThan)));
    }

    [Test]
    public void A_negated_text_equality_without_regard_to_case_keeps_the_rows_whose_member_is_null()
    {
        Expression<Func<Alias, bool>>[] negations =
        [
            x => !string.Equals(x.Name, "alpha", StringComparison.OrdinalIgnoreCase),
            x => !x.Name!.Equals("alpha", StringComparison.OrdinalIgnoreCase),
            x => !"alpha".Equals(x.Name, StringComparison.OrdinalIgnoreCase),
            x => x.Name!.ToLower() != "alpha",
            x => !(x.Name!.ToUpper() == "ALPHA"),
        ];

        foreach (var negation in negations)
        {
            var filter = (LogicalFilter)FilterInterpreter.Interpret(negation);
            Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Or), negation.ToString());
            var not = (LogicalFilter)filter.Operands[0];
            Assert.That(not.Operator, Is.EqualTo(LogicalOperator.Not), negation.ToString());
            Assert.That(not.Operands.Single(), Is.InstanceOf<TextFilter>(), negation.ToString());
            var isNull = (ComparisonFilter)filter.Operands[1];
            Assert.That((isNull.Member, isNull.Operator, isNull.Value), Is.EqualTo(("Name", ComparisonOperator.Equal, (object?)null)),
                negation.ToString());
        }
    }

    [Test]
    public void A_negated_text_match_that_is_not_an_equality_stays_a_negation()
    {
        var filter = (LogicalFilter)FilterInterpreter.Interpret<Alias>(x => !x.Name!.Contains("al", StringComparison.OrdinalIgnoreCase));

        Assert.That(filter.Operator, Is.EqualTo(LogicalOperator.Not));
        Assert.That(filter.Operands.Single(), Is.InstanceOf<TextFilter>());
    }

    [Test]
    public void A_residual_reads_a_null_member_text_as_the_stores_do()
    {
        Expression<Func<Alias, bool>> folded = x => x.Name!.ToLower() != "alpha";
        Expression<Func<Alias, bool>> instance = x => x.Name!.Equals("alpha", StringComparison.OrdinalIgnoreCase);
        var unset = new Alias();

        Assert.That(PredicateNormalizer.CompileResidual<Alias>(folded)(unset), Is.True, "null is not 'alpha', as x.Name != v says");
        Assert.That(PredicateNormalizer.CompileResidual<Alias>(instance)(unset), Is.False, "a null member fails a text test");
        Assert.That(PredicateNormalizer.CompileResidual<Alias>(folded)(new Alias { Name = "ALPHA" }), Is.False);
        Assert.That(PredicateNormalizer.CompileResidual<Alias>(instance)(new Alias { Name = "Alpha" }), Is.True);
    }

    [Test]
    public void A_folded_text_compared_with_null_is_the_member_s_null_test()
    {
        string? nothing = null;
        Expression<Func<Alias, bool>>[] isNull =
        [
            x => x.Name!.ToLower() == null,
            x => x.Name!.ToUpper() == nothing,
            x => nothing == x.Name!.ToLowerInvariant(),
            x => !(x.Name!.ToUpperInvariant() != null),
        ];
        Expression<Func<Alias, bool>>[] isNotNull =
        [
            x => x.Name!.ToLower() != null,
            x => null != x.Name!.ToUpper(),
            x => !(x.Name!.ToLower() == nothing),
        ];

        foreach (var (predicates, op) in new[] { (isNull, ComparisonOperator.Equal), (isNotNull, ComparisonOperator.NotEqual) })
        {
            foreach (var predicate in predicates)
            {
                var filter = (ComparisonFilter)FilterInterpreter.Interpret(predicate);
                Assert.That((filter.Member, filter.Operator, filter.Value), Is.EqualTo(("Name", op, (object?)null)), predicate.ToString());
            }
        }
    }

    [Test]
    public void A_folded_text_s_equality_with_null_holds_for_no_row_and_its_negation_for_every_row()
    {
        string? nothing = null;
        var equals = (LogicalFilter)FilterInterpreter.Interpret<Alias>(x => x.Name!.ToLower().Equals(nothing));
        Assert.That(equals.Operator, Is.EqualTo(LogicalOperator.And));
        Assert.That(equals.Operands.Cast<ComparisonFilter>().Select(comparison => (comparison.Member, comparison.Operator, comparison.Value)),
            Is.EqualTo(new[] { ("Name", ComparisonOperator.NotEqual, (object?)null), ("Name", ComparisonOperator.Equal, (object?)null) }),
            "the member is a text, and its text is null: never both");

        var negated = (LogicalFilter)FilterInterpreter.Interpret<Alias>(x => !x.Name!.ToUpper().Equals(null));
        Assert.That(negated.Operator, Is.EqualTo(LogicalOperator.Not));
        Assert.That(negated.Operands.Single(), Is.InstanceOf<LogicalFilter>());
    }

    [Test]
    public void The_residual_reads_a_folded_text_against_null_as_the_interpreter_does()
    {
        string? nothing = null;
        var rows = new[] { new Alias(), new Alias { Name = "Alpha" } };
        bool[] Kept(Expression<Func<Alias, bool>> predicate) => rows.Select(PredicateNormalizer.CompileResidual<Alias>(predicate)).ToArray();

        Assert.That(Kept(x => x.Name!.ToLower() == nothing), Is.EqualTo(new[] { true, false }), "null folds to null");
        Assert.That(Kept(x => x.Name!.ToUpper() != null), Is.EqualTo(new[] { false, true }));
        Assert.That(Kept(x => x.Name!.ToLower().Equals(nothing)), Is.EqualTo(new[] { false, false }), "a folded text never equals null");
        Assert.That(Kept(x => !x.Name!.ToLower().Equals(nothing)), Is.EqualTo(new[] { true, true }));
    }

    /// <summary>A member that may hold no text.</summary>
    public sealed class Alias
    {
        public string? Name { get; set; }
    }
}
