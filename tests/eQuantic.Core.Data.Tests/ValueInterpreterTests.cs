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
        Assert.That(((ColumnValue)value.Right).Path, Is.EqualTo("Quantity"),
            "the int-to-decimal widening C# inserts changes no value, so it is read through");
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
    public void Integer_division_is_refused_because_the_stores_disagree_on_it()
    {
        Assert.Catch<NotSupportedException>(() => Interpret(line => line.Quantity / line.Packs));
    }

    [Test]
    public void A_narrowing_conversion_is_refused()
    {
        Assert.Catch<NotSupportedException>(() => Interpret(line => (int)line.Price),
            "C# truncates, and PostgreSQL rounds");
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
