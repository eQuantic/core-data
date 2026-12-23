using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Repository.Options;

namespace eQuantic.Core.Data.Tests;

/// <summary>A customized read as options without a customization, and what is left of it to run in memory.</summary>
[TestFixture]
public sealed class LoweredReadTests
{
    private static LoweredRead<Sample> Lower(QueryOptions<Sample> options) => LoweredRead<Sample>.Of(options, null)!;

    private static QueryOptions<Sample> After(Func<IQueryable<Sample>, IQueryable<Sample>> customization) =>
        new QueryOptions<Sample>().WithAfterCustomization(customization);

    private static List<Sample> Rows() => Enumerable.Range(1, 6)
        .Select(index => new Sample { TenantId = index % 2, Name = "n" + index, Total = index, IsActive = index > 2 }).ToList();

    [Test]
    public void Options_without_a_customization_are_left_alone()
    {
        Assert.That(LoweredRead<Sample>.Of(new QueryOptions<Sample>().Where(x => x.IsActive), null), Is.Null);
        Assert.That(LoweredRead<Sample>.Of(null, null), Is.Null);
    }

    [Test]
    public void Filters_orders_and_a_limit_join_the_options()
    {
        var lowered = Lower(new QueryOptions<Sample>()
            .WithBeforeCustomization(rows => rows.Where(x => x.IsActive))
            .Where(x => x.TenantId == 1)
            .OrderBy(x => x.Name)
            .WithAfterCustomization(rows => rows.Where(x => x.Total > 3).OrderByDescending(x => x.Total).Take(5).Take(2)));

        Assert.That(lowered.HasClientSteps, Is.False);
        Assert.That(lowered.Take, Is.EqualTo(2));
        Assert.That(Rows().Where(lowered.Options.Filter!.Compile()).Select(row => row.Total), Is.EqualTo(new[] { 5m }));
        Assert.That(lowered.Options.Sortings.Select(sort => (sort.KeySelector.Body.ToString(), sort.Direction.ToString())),
            Is.EqualTo(new[] { ("x.Total", "Descending") }), "the customization's order replaces the options'");
    }

    [Test]
    public void The_sortings_keep_where_their_nulls_go()
    {
        var lowered = Lower(new QueryOptions<Sample>().OrderBy(x => x.Name, NullsOrder.Last).WithAfterCustomization(rows => rows.Take(1)));

        Assert.That(lowered.Options.NullsOrderOf(lowered.Options.Sortings.Single()), Is.EqualTo(NullsOrder.Last));
    }

    [Test]
    public async Task What_follows_a_limit_runs_over_its_rows()
    {
        var lowered = Lower(After(rows => rows.OrderBy(x => x.Total).Take(4).Where(x => x.IsActive)));

        Assert.That(lowered.HasClientSteps, Is.True);
        Assert.That(lowered.ClientText, Does.Contain("Where(").And.Contain("after-customization"));
        var finished = await lowered.FinishAsync(Rows().Take(4).ToList(), _ => throw new InvalidOperationException());
        Assert.That(finished.Select(row => row.Total), Is.EqualTo(new[] { 3m, 4m }));
    }

    [Test]
    public async Task A_filter_over_the_set_itself_runs_over_every_row_of_it()
    {
        var lowered = Lower(new QueryOptions<Sample>().Where(x => x.IsActive)
            .WithAfterCustomization(rows => rows.Where(row => !rows.Any(other => other.TenantId == row.TenantId && other.Total > row.Total))));

        Assert.That(lowered.HasClientSteps, Is.True, "the store cannot test a row against the others");
        Assert.That(lowered.Options.Filter, Is.Not.Null, "what comes before it is still the store's");
        var finished = await lowered.FinishAsync(Rows().Where(row => row.IsActive).ToList(), _ => throw new InvalidOperationException());
        Assert.That(finished.Select(row => row.Total), Is.EqualTo(new[] { 5m, 6m }));
    }

    [Test]
    public void The_global_filters_opt_out_carries_over()
    {
        Assert.That(Lower(After(rows => rows.Take(1)).IgnoringQueryFilters()).Options.IgnoreQueryFilters, Is.True);
    }
}
