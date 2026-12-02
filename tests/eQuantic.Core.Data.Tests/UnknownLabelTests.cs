using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Query;

namespace eQuantic.Core.Data.Tests;

/// <summary>A build's state, stored as its labels, with a member for the labels a newer version adds.</summary>
[EnumType]
public enum BuildState
{
    [StoredAs("queued")]
    Queued = 1,

    [StoredAs("running")]
    Running = 2,

    [UnknownLabel]
    Unrecognized = 3,
}

/// <summary>Two members marked [UnknownLabel]: a label the enum does not declare would read as either.</summary>
[EnumType]
public enum TwoUnknowns
{
    A,

    [UnknownLabel]
    B,

    [UnknownLabel]
    C,
}

/// <summary>A member marked [UnknownLabel] that also declares a label.</summary>
[EnumType]
public enum LabelledUnknown
{
    A,

    [UnknownLabel, StoredAs("other")]
    Other,
}

/// <summary>
///     Unit tests for <see cref="UnknownLabelAttribute" />: a label the enum does not declare reads as the marked member,
///     which has no label of its own, so nothing writes it, compares with it or orders by it.
/// </summary>
[TestFixture]
public sealed class UnknownLabelTests
{
    [Test]
    public void A_label_the_enum_does_not_declare_reads_as_the_marked_member()
    {
        Assert.That(EnumLabels.Parse(typeof(BuildState), "running"), Is.EqualTo(BuildState.Running));
        Assert.That(EnumLabels.Parse(typeof(BuildState), "paused"), Is.EqualTo(BuildState.Unrecognized),
            "a label a newer version added");
        Assert.That(EnumLabels.Parse(typeof(BuildState), "Unrecognized"), Is.EqualTo(BuildState.Unrecognized),
            "the member's own name is no label either");
        Assert.That(EnumLabels.Unknown(typeof(BuildState)), Is.EqualTo(BuildState.Unrecognized));
        Assert.That(EnumLabels.IsUnknown(BuildState.Unrecognized), Is.True);
        Assert.That(EnumLabels.IsUnknown(BuildState.Queued), Is.False);
    }

    [Test]
    public void Without_the_marked_member_an_unknown_label_still_fails_the_read()
    {
        Assert.That(EnumLabels.Unknown(typeof(Priority)), Is.Null);
        Assert.That(() => EnumLabels.Parse(typeof(Priority), "critical"),
            Throws.InvalidOperationException.With.Message.Contains("'critical' is not a label of 'Priority'"));
    }

    [Test]
    public void The_marked_member_has_no_label_to_write_or_to_compare_with()
    {
        Assert.That(EnumLabels.Of(typeof(BuildState)), Is.EqualTo(new Dictionary<string, string>
        {
            ["Queued"] = "queued",
            ["Running"] = "running",
        }), "the stored type, the migrations and the drift check never see it");
        Assert.That(() => EnumLabels.Label(BuildState.Unrecognized),
            Throws.InvalidOperationException.With.Message.Contains("'BuildState.Unrecognized' stands for a label")
                .And.Message.Contains("no label to write or to compare with"));
        Assert.That(EnumLabels.Label(BuildState.Running), Is.EqualTo("running"));
    }

    [Test]
    public void The_marked_member_has_no_place_in_the_order()
    {
        Assert.That(EnumOrder.Ranks(typeof(BuildState)).Select(rank => rank.Key), Is.EqualTo(new[] { "queued", "running" }));
        Assert.That(EnumOrder.ByValue(typeof(BuildState)), Is.EqualTo(new Enum[] { BuildState.Queued, BuildState.Running }));
        Assert.That(EnumOrder.Satisfying(typeof(BuildState), ComparisonOperator.GreaterThanOrEqual, BuildState.Queued),
            Is.EqualTo(new Enum[] { BuildState.Queued, BuildState.Running }), "a row whose label is unknown satisfies no comparison");
        Assert.That(() => EnumOrder.Satisfying(typeof(BuildState), ComparisonOperator.LessThan, BuildState.Unrecognized),
            Throws.InvalidOperationException.With.Message.Contains("no label to write or to compare with"));
        Assert.That(EnumOrder.Extreme([BuildState.Queued, BuildState.Unrecognized, null], largest: true), Is.EqualTo(1m),
            "the largest of what was read leaves out a label it cannot place");
        Assert.That(EnumOrder.Extreme([BuildState.Unrecognized], largest: false), Is.Null);
    }

    [Test]
    public void One_member_without_a_label_of_its_own_carries_the_mark()
    {
        Assert.That(() => EnumLabels.Of(typeof(TwoUnknowns)),
            Throws.InvalidOperationException.With.Message.Contains("are both marked [UnknownLabel]"));
        Assert.That(() => EnumLabels.Of(typeof(LabelledUnknown)),
            Throws.InvalidOperationException.With.Message.Contains("marked [UnknownLabel] and [StoredAs(\"other\")]"));
    }
}
