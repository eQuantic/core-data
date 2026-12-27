using System.Linq.Expressions;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>A float beside a double value is compared with the float that answers the same, for every float around it.</summary>
[TestFixture]
public sealed class FloatComparisonTests
{
    private sealed class Reading
    {
        public float Value { get; init; }

        public float? Other { get; init; }
    }

    private static readonly double[] Values =
        [0.1, 0.7, 0.3, 2.5, 1.0 / 3, 0, -0.1, -0.7, 1e-50, -1e-50, 1e300, -1e300, 16_777_217, float.MaxValue, float.MinValue, float.Epsilon, double.PositiveInfinity, double.NegativeInfinity, double.NaN];

    [TestCaseSource(nameof(Values))]
    public void A_double_is_answered_by_the_nearest_float(double value)
    {
        var nearest = (float)value;
        Reading[] rows =
        [
            .. new[] { nearest, MathF.BitIncrement(nearest), MathF.BitDecrement(nearest), 0, 1, -1, float.MaxValue, float.MinValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN }
                .Select(number => new Reading { Value = number, Other = number }),
            new Reading(),
        ];
        double? lifted = value;
        foreach (var test in new Expression<Func<Reading, bool>>[]
                 {
                     x => x.Value == value, x => x.Value != value, x => x.Value > value, x => x.Value >= value, x => x.Value < value, x => x.Value <= value,
                     x => value == x.Value, x => value > x.Value, x => value >= x.Value, x => value < x.Value, x => value <= x.Value,
                     x => x.Other == value, x => x.Other != value, x => x.Other > value, x => x.Other <= value, x => !(x.Other < value), x => x.Other >= lifted,
                 })
        {
            var settled = PredicateNormalizer.Normalize(test);

            Assert.That(rows.Select(settled.Compile()), Is.EqualTo(rows.Select(test.Compile())), $"{test} as {settled}");
            Assert.That(double.IsNaN(value) || !settled.ToString().Contains("Convert"), Is.True, settled.ToString());
        }
    }

    [Test]
    public void A_list_of_doubles_holds_the_floats_that_equal_one()
    {
        var values = new List<double> { 0.1, 2.5, 3, double.NaN };
        foreach (var test in new Expression<Func<Reading, bool>>[] { x => new[] { 0.1, 2.5, 3, double.NaN }.Contains(x.Value), x => values.Contains(x.Value), x => Enumerable.Contains(values, x.Value) })
        {
            var settled = PredicateNormalizer.Normalize(test);

            Assert.That(settled.ToString(), Does.Not.Contain("Convert"));
            Assert.That(new[] { 0.1f, 2.5f, 3f, 0f, float.NaN }.Select(number => settled.Compile()(new Reading { Value = number })), Is.EqualTo(new[] { false, true, true, false, true }));
        }
    }
}
