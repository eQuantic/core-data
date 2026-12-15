using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.MongoDb.Migration;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>What a baseline that changes data would touch.</summary>
public sealed class BaselineProbe
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";
}

/// <summary>
///     A baseline that changes data. Its steps are declared only while a test arms it: the assembly scan of every test
///     database finds it too, and records it empty.
/// </summary>
[Migration("Baseline that changes data", 2026, 12, 16, 0, 0, 5, Baseline = true)]
public sealed class DataChangingBaseline : Data.Migration.Migration
{
    internal static readonly AsyncLocal<bool> Armed = new();

    public override void Up(IMigrationBuilder migration)
    {
        if (!Armed.Value)
        {
            return;
        }

        migration.For<BaselineProbe>(probe => probe.EnsureCollection()
            .Update(x => x.Name == "", set => set.Set(x => x.Name, "unnamed")));
    }
}

/// <summary>A baseline holds only ensures, on this engine too: one that changes data is refused before it runs.</summary>
[TestFixture]
public sealed class MongoBaselineTests : MongoIntegrationTest
{
    [Test]
    public void A_baseline_that_changes_data_is_refused()
    {
        DataChangingBaseline.Armed.Value = true;
        using var db = NewDatabase(typeof(MongoBaselineTests).Assembly);
        var runner = new MongoMigrationRunner(db.Resolve<IMigrationExecutor>(), db.Resolve<IMigrationHistory>(), [],
            new MigrationSource().Add(new DataChangingBaseline()));

        Assert.That(() => runner.RunAsync(), Throws.InvalidOperationException.With.Message.Contain("holds Update"));
    }
}
