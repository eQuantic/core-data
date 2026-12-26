using eQuantic.Core.Data.Relational.Migration;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>What a migration's command timeout may say.</summary>
[TestFixture]
public sealed class RelationalMigrationOptionsTests
{
    [TestCase(0d, TestName = "Zero, which a driver reads as no limit")]
    [TestCase(0.999d, TestName = "Less than a second, which a driver cannot count")]
    [TestCase(-5d, TestName = "Less than nothing")]
    [TestCase(2147484d, TestName = "More milliseconds than an int holds")]
    public void A_timeout_that_says_nothing_is_refused(double seconds)
    {
        var options = new RelationalMigrationOptions { CommandTimeout = TimeSpan.FromMinutes(3) };

        Assert.That(() => options.CommandTimeout = TimeSpan.FromSeconds(seconds), Throws.TypeOf<ArgumentOutOfRangeException>());

        Assert.That(options.CommandTimeout, Is.EqualTo(TimeSpan.FromMinutes(3)));
    }

    [Test]
    public void The_default_can_be_asked_for_again() =>
        Assert.That(new RelationalMigrationOptions { CommandTimeout = null }.CommandTimeout, Is.Null);
}
