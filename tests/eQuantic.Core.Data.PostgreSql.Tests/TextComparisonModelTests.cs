using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.PostgreSql.Extensions;
using eQuantic.Core.Data.Relational;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A place known by a code of its own.</summary>
public sealed class Site
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    [Facet(Comparison = TextComparison.Ordinal)]
    public string Reference { get; set; } = "";

    public int Floors { get; set; }
}

/// <summary>A visit to a place, by the place's code.</summary>
public sealed class Visit
{
    public Guid Id { get; set; }

    public string SiteId { get; set; } = "";
}

/// <summary>What a model says of how its text compares, and what it refuses to say. No database.</summary>
[TestFixture]
public sealed class TextComparisonModelTests
{
    private static RelationalModel Build(Action<RelationalModelBuilder> model) =>
        new ServiceCollection().AddPostgreSqlDatabase("Host=localhost", model).BuildServiceProvider()
            .GetRequiredService<RelationalModel>();

    [Test]
    public void The_models_comparison_is_for_the_text_that_declares_none()
    {
        // Said before or after the entities, it is the same.
        foreach (var site in new[]
                 {
                     Build(model => model.CompareText(TextComparison.CaseSensitive).Entity<Site>(_ => { })),
                     Build(model => model.Entity<Site>(_ => { }).CompareText(TextComparison.CaseSensitive)),
                 }.Select(model => model.For(typeof(Site))))
        {
            Assert.That(site.Columns.ToDictionary(column => column.Property.Name, column => column.Comparison), Is.EquivalentTo(
                new Dictionary<string, TextComparison>
                {
                    [nameof(Site.Id)] = TextComparison.CaseSensitive,
                    [nameof(Site.Name)] = TextComparison.CaseSensitive,
                    [nameof(Site.Reference)] = TextComparison.Ordinal,
                    [nameof(Site.Floors)] = TextComparison.Store,
                }));
        }
    }

    [Test]
    public void A_model_that_declares_no_comparison_has_none() =>
        Assert.That(Build(model => model.Entity<Visit>(_ => { })).For(typeof(Visit)).Columns.Select(column => column.Comparison),
            Is.All.EqualTo(TextComparison.Store));

    [Test]
    public void A_comparison_on_a_member_that_is_not_text_is_refused() =>
        Assert.That(() => Build(model => model.Entity<Site>(site => site.CompareText(x => x.Floors, TextComparison.Ordinal))),
            Throws.InvalidOperationException.With.Message.Contain("Floors"));

    [Test]
    public void Two_comparisons_for_the_whole_model_are_refused() =>
        Assert.That(() => Build(model => model.CompareText(TextComparison.Ordinal).CompareText(TextComparison.CaseSensitive)),
            Throws.InvalidOperationException);

    [Test]
    public void A_foreign_key_that_compares_another_way_than_its_key_is_refused()
    {
        Assert.That(() => Build(model => model
                .CompareText(TextComparison.CaseSensitive)
                .Entity<Site>(site => site.CompareText(x => x.Id, TextComparison.Ordinal))
                .Entity<Visit>(visit => visit.ForeignKey<Site>(x => x.SiteId))),
            Throws.InvalidOperationException.With.Message.Contain("Visit.SiteId").And.Message.Contain("Ordinal"));

        Assert.That(() => Build(model => model
            .CompareText(TextComparison.CaseSensitive)
            .Entity<Site>(site => site.CompareText(x => x.Id, TextComparison.Ordinal))
            .Entity<Visit>(visit => visit.CompareText(x => x.SiteId, TextComparison.Ordinal).ForeignKey<Site>(x => x.SiteId))), Throws.Nothing);
    }
}
