using System.Linq.Expressions;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     Reading a selector as a value a store computes per row. What it accepts must mean the same in SQL as in C#;
///     what it refuses must name the part, so the read can go through the gate instead of reading every row.
/// </summary>
[TestFixture]
public sealed class ValueInterpreterTests
{
    public sealed class Line
    {
        public decimal Price { get; set; }

        public int Quantity { get; set; }

        public int Packs { get; set; }

        public double Weight { get; set; }

        public decimal? Discount { get; set; }

        public DateTime PlacedAt { get; set; }

        public DateTime? ShippedAt { get; set; }

        public DateTimeOffset CalledAt { get; set; }
    }

    [Test]
    public void A_column_is_a_column()
    {
        var value = (ColumnValue)Interpret(line => line.Price);

        Assert.That(value.Path, Is.EqualTo("Price"));
    }

    [Test]
    public void A_product_of_two_columns_is_arithmetic_over_them()
    {
        var value = (ArithmeticValue)Interpret(line => line.Price * line.Quantity);

        Assert.That(value.Operator, Is.EqualTo(ArithmeticOperator.Multiply));
        Assert.That(((ColumnValue)value.Left).Path, Is.EqualTo("Price"));
        Assert.That(((ColumnValue)((WidenedValue)value.Right).Operand).Path, Is.EqualTo("Quantity"),
            "the int-to-decimal widening C# inserts is kept, for the store to divide and multiply in the type C# does");
    }

    [Test]
    public void A_widened_column_keeps_the_type_it_is_computed_in()
    {
        var quotient = (ArithmeticValue)Interpret(line => (decimal)line.Quantity / line.Packs);

        Assert.That(quotient.Type, Is.EqualTo(typeof(decimal)));
        Assert.That(quotient.Left, Is.TypeOf<WidenedValue>());
        Assert.That(quotient.Right, Is.TypeOf<WidenedValue>());
        Assert.That(((WidenedValue)quotient.Left).Operand.Type, Is.EqualTo(typeof(int)));
        Assert.That(((ArithmeticValue)Interpret(line => (long)line.Quantity * line.Packs)).Type, Is.EqualTo(typeof(long)));
    }

    [Test]
    public void A_constant_is_evaluated_with_its_conversion()
    {
        var units = 3;

        var value = (ArithmeticValue)Interpret(line => line.Price * units);

        Assert.That(((ConstantValue)value.Right).Value, Is.EqualTo(3m).And.TypeOf<decimal>());
    }

    [Test]
    public void A_captured_local_is_a_constant()
    {
        var rate = 1.2m;

        var value = (ArithmeticValue)Interpret(line => line.Price * rate);

        Assert.That(((ConstantValue)value.Right).Value, Is.EqualTo(1.2m));
    }

    [Test]
    public void Negation_and_subtraction_are_arithmetic()
    {
        var value = (NegatedValue)Interpret(line => -(line.Price - 1m));

        Assert.That(((ArithmeticValue)value.Operand).Operator, Is.EqualTo(ArithmeticOperator.Subtract));
    }

    [Test]
    public void Division_where_csharp_does_not_truncate_is_arithmetic()
    {
        var value = (ArithmeticValue)Interpret(line => line.Weight / 2);

        Assert.That(value.Operator, Is.EqualTo(ArithmeticOperator.Divide));
    }

    [Test]
    public void Integer_division_is_a_computation_of_its_own_because_the_stores_disagree_on_it()
    {
        Assert.That(((ArithmeticValue)Interpret(line => line.Quantity / line.Packs)).Operator, Is.EqualTo(ArithmeticOperator.DivideWhole));
        Assert.That(((ArithmeticValue)Interpret(line => line.Price / line.Packs)).Operator, Is.EqualTo(ArithmeticOperator.Divide));
    }

    [Test]
    public void A_narrowing_conversion_drops_the_fraction_itself()
    {
        var value = (TruncatedValue)Interpret(line => (int)line.Price);

        Assert.That(value.Type, Is.EqualTo(typeof(int)), "C# truncates, and a cast of PostgreSQL's rounds");
        Assert.That(((ColumnValue)value.Operand).Path, Is.EqualTo("Price"));
    }

    [Test]
    public void A_floating_number_holds_any_other_and_a_nullable_is_read_as_its_number()
    {
        Assert.That(((WidenedValue)Interpret(line => (double)line.Price)).Type, Is.EqualTo(typeof(double)));
        Assert.That(((WidenedValue)Interpret(line => (float?)line.Discount)).Operand, Is.TypeOf<ColumnValue>());
        Assert.That(((WidenedValue)Interpret(line => (double)line.Discount!)).Operand, Is.TypeOf<ColumnValue>(), "an aggregate skips a null, cast or not");
        Assert.That(Interpret(line => (decimal)line.Discount!), Is.TypeOf<ColumnValue>());
        Assert.That(((ColumnValue)Interpret(line => line.Discount!.Value)).Path, Is.EqualTo("Discount"));
    }

    [Test]
    public void A_cast_comes_back_from_the_node_model_as_it_went()
    {
        foreach (var selector in new LambdaExpression[]
                 {
                     (Expression<Func<Line, int>>)(line => (int)line.Price),
                     (Expression<Func<Line, long>>)(line => (long)line.Price),
                     (Expression<Func<Line, double>>)(line => (double)line.Price),
                     (Expression<Func<Line, float>>)(line => (float)line.Price),
                     (Expression<Func<Line, int?>>)(line => (int?)line.Discount),
                     (Expression<Func<Line, int>>)(line => (int)line.Discount!),
                     (Expression<Func<Line, int>>)(line => (int)line.Weight),
                     (Expression<Func<Line, long>>)(line => (long)(int)line.Price),
                     (Expression<Func<Line, int>>)(line => checked((int)line.Weight)),
                     (Expression<Func<Line, bool>>)(line => (int)(line.Price * line.Quantity) == line.Packs),
                 })
        {
            var back = (LambdaExpression)NodeEvaluation.ToExpression(NodeEvaluation.ToNode(selector));

            Assert.That(back.ToString(), Is.EqualTo(selector.ToString()));
            Assert.That(back.Body.NodeType, Is.EqualTo(selector.Body.NodeType));
            Assert.That(back.Compile().DynamicInvoke(new Line { Price = 10.9m, Discount = 3.7m, Weight = -2.5, Quantity = 1, Packs = 10 }),
                Is.EqualTo(selector.Compile().DynamicInvoke(new Line { Price = 10.9m, Discount = 3.7m, Weight = -2.5, Quantity = 1, Packs = 10 })));
        }
    }

    [Test]
    public void A_filter_reads_through_a_cast_only_when_it_drops_nothing()
    {
        Assert.That(((ComparisonFilter)FilterInterpreter.Interpret<Line>(line => (double)line.Price > 10)).Member, Is.EqualTo("Price"));
        Assert.That(((ComparisonFilter)FilterInterpreter.Interpret<Line>(line => (long)line.Quantity > 10)).Member, Is.EqualTo("Quantity"));
        Assert.That(FilterInterpreter.Interpret<Line>(line => !((double?)line.Discount > 10)), Is.TypeOf<LogicalFilter>(), "a null passes the negation");
        Assert.That(FilterInterpreter.Interpret<Line>(line => (int)line.Price == 10), Is.Not.TypeOf<ComparisonFilter>(), "10.90 passes it, and is not 10");
    }

    /// <summary>C# compares two dates by their clocks, whatever their kind; a driver moves one of the machine's own zone to another.</summary>
    [Test]
    public void A_date_beside_a_computed_one_is_its_clock_whatever_its_kind([Values] DateTimeKind kind)
    {
        var clock = new DateTime(2026, 7, 6, 1, 30, 0, kind);

        var moved = (ValueFilter)FilterInterpreter.Interpret<Line>(line => line.PlacedAt.AddDays(120) >= clock);
        var defaulted = (ValueFilter)FilterInterpreter.Interpret<Line>(line => (line.ShippedAt ?? clock) > line.PlacedAt);
        var among = (ValueInFilter)FilterInterpreter.Interpret<Line>(line => new[] { clock }.Contains(line.ShippedAt ?? line.PlacedAt));

        IsTheClock(((ConstantValue)moved.Right).Value, clock);
        IsTheClock(((ComparisonFilter)DateRanges.Over(moved, keepsOffsets: false)!).Value, clock.AddDays(-120));
        IsTheClock(((ConstantValue)((DefaultedValue)defaulted.Left).Other).Value, clock);
        IsTheClock(among.Values.Single(), clock);

        static void IsTheClock(object? value, DateTime expected)
        {
            Assert.That(value, Is.TypeOf<DateTime>(), "a DateTimeOffset would be the clock of the machine's own zone");
            Assert.That(((DateTime)value!).Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(((DateTime)value).Ticks, Is.EqualTo(expected.Ticks));
        }
    }

    [Test]
    public void A_moment_beside_a_moved_one_is_still_a_moment()
    {
        var moment = new DateTimeOffset(2026, 7, 6, 1, 30, 0, TimeSpan.FromHours(-3));

        var moved = (ValueFilter)FilterInterpreter.Interpret<Line>(line => line.CalledAt.AddDays(120) >= moment);

        Assert.That(((ComparisonFilter)DateRanges.Over(moved, keepsOffsets: true)!).Value, Is.EqualTo(moment.AddDays(-120)).And.TypeOf<DateTimeOffset>());
    }

    [Test]
    public void A_method_of_the_consumer_is_refused_by_name()
    {
        var failure = Assert.Catch<NotSupportedException>(() => Interpret(line => Discounted(line)));

        Assert.That(failure!.Message, Does.Contain("Discounted"));
    }

    [Test]
    public void A_nullable_column_widens_like_its_value()
    {
        var value = (ArithmeticValue)Interpret(line => line.Discount * line.Quantity);

        Assert.That(((ColumnValue)value.Left).Path, Is.EqualTo("Discount"));
    }

    private static decimal Discounted(Line line) => line.Price * 0.9m;

    private static QueryValue Interpret<TValue>(Expression<Func<Line, TValue>> selector) =>
        ValueInterpreter.Interpret(selector);
}
