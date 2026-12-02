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

/// <summary>An enum stored as its number whose members share a value, as flags often do.</summary>
[Flags]
public enum Access
{
    None = 0,
    Default = 0,
    Read = 1,
    Write = 2,
}

/// <summary>A row whose enum is stored as its number.</summary>
public sealed class Grant
{
    public string Name { get; set; } = "";

    public Access Access { get; set; }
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
        Assert.That(() => EnumOrder.Satisfying(typeof(BuildState), ComparisonOperator.GreaterThanOrEqual, 3),
            Throws.InvalidOperationException.With.Message.Contains("no label to write or to compare with"),
            "nor as the number C# compiles x.State >= BuildState.Unrecognized into");
        Assert.That(EnumOrder.Extreme([BuildState.Queued, BuildState.Unrecognized, null], largest: true), Is.EqualTo(1m),
            "the largest of what was read leaves out a label it cannot place");
        Assert.That(EnumOrder.Extreme([BuildState.Unrecognized], largest: false), Is.Null);
    }

    [Test]
    public void An_enum_with_no_mark_is_asked_without_the_rules_an_enum_stored_as_labels_follows()
    {
        Assert.That(EnumLabels.Unknown(typeof(Access)), Is.Null);
        Assert.That(EnumLabels.IsUnknown(Access.Read), Is.False);
        Assert.That(EnumLabels.Unknown(typeof(System.Net.HttpStatusCode)), Is.Null, "whose members share values too");

        var rows = new[]
        {
            new Grant { Name = "write", Access = Access.Write },
            new Grant { Name = "none", Access = Access.None },
            new Grant { Name = "read", Access = Access.Read },
        };
        System.Linq.Expressions.Expression<Func<Grant, Access>> key = x => x.Access;
        Assert.That(ReadShapes.Order(rows, [new MemorySort(key, false, Repository.Options.NullsOrder.Default)]).Select(x => x.Name),
            Is.EqualTo(new[] { "none", "read", "write" }), "an order in memory");
        System.Linq.Expressions.Expression<Func<Grant, bool>> predicate = x => x.Access >= Access.Read;
        Assert.That(rows.Where(PredicateNormalizer.CompileResidual<Grant>(predicate)).Select(x => x.Name),
            Is.EqualTo(new[] { "write", "read" }), "and a filter evaluated in memory");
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
