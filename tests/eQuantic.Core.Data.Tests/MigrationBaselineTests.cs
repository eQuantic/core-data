using eQuantic.Core.Data.Migration;

namespace eQuantic.Core.Data.Tests;

/// <summary>
///     The rule every provider's runner applies to a baseline before it runs any of its steps: a baseline describes a
///     schema as it stands, so it holds only steps that ensure a collection or an index.
/// </summary>
[TestFixture]
public sealed class MigrationBaselineTests
{
    private static IReadOnlyList<MigrationOperation> Steps(Action<IMigrationBuilder> up)
    {
        var builder = new MigrationBuilder();
        up(builder);
        return builder.Operations;
    }

    private static MigrationAttribute Attribute(bool baseline) => new("Probe", 2026, 12, 16, 0, 0, 0) { Baseline = baseline };

    [Test]
    public void A_baseline_of_ensures_passes() =>
        Assert.That(() => MigrationBaseline.Check(Attribute(baseline: true), Steps(migration =>
            migration.For<Sample>(sample => sample.EnsureCollection().Index(x => x.Name)
                .CompositeIndex(keys => keys.Ascending(x => x.TenantId).Descending(x => x.Total))))), Throws.Nothing);

    [Test]
    public void A_baseline_with_other_steps_is_refused_naming_them()
    {
        var steps = Steps(migration =>
        {
            migration.For<Sample>(sample => sample.EnsureCollection()
                .Update(x => x.Name == "", set => set.Set(x => x.Name, "unnamed")));
            migration.Run((_, _) => Task.CompletedTask);
        });

        Assert.That(() => MigrationBaseline.Check(Attribute(baseline: true), steps),
            Throws.InvalidOperationException.With.Message.Contain("holds Update, Run")
                .And.Message.Contain("20261216000000_Probe"));
    }

    [Test]
    public void A_migration_that_is_not_a_baseline_holds_any_step() =>
        Assert.That(() => MigrationBaseline.Check(Attribute(baseline: false), Steps(migration =>
            migration.Run((_, _) => Task.CompletedTask))), Throws.Nothing);
}
