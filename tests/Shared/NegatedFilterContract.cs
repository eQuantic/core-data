using System.Linq.Expressions;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Query;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.NegatedFilters.Contract;

/// <summary>A customization that negates, and its name.</summary>
/// <param name="Text">The test's name.</param>
/// <param name="Customization">The steps, for the store and for LINQ to Objects.</param>
public sealed record CustomizedCase(string Text, Func<IQueryable<Parcel>, IQueryable<Parcel>> Customization)
{
    public override string ToString() => Text;
}

/// <summary>
///     A negated filter answers as C# does on every relational engine: the rows whose member is null included, which SQL's
///     <c>NOT</c> alone leaves out, since the negation of what it cannot decide is still not true.
/// </summary>
public abstract class NegatedFilterContract
{
    private static readonly string[] Listed = ["alpha", "beta"];

    private Func<IServiceScope>? _shared;

    /// <summary>Opens a database of the engine under test with the given services; the contract's tables are created in it.</summary>
    protected abstract Task<Func<IServiceScope>> NewDatabaseAsync(Action<IServiceCollection> register);

    protected async Task<Func<IServiceScope>> SeededAsync(Action<IServiceCollection>? configure = null, Action<RelationalEntityBuilder<Parcel>>? map = null)
    {
        var newScope = await NewDatabaseAsync(services =>
        {
            services.AddRelationalModel(model => model
                .Entity<Parcel>(parcel =>
                {
                    parcel.Table("parcels");
                    map?.Invoke(parcel);
                })
                .Entity<ParcelItem>(item => item.Table("parcel_items")));
            configure?.Invoke(services);
        });

        using var scope = newScope();
        var builder = new MigrationBuilder();
        builder.For<Parcel>(parcel => parcel.EnsureCollection());
        builder.For<ParcelItem>(item => item.EnsureCollection());
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);

        var rows = NegatedFilterShapes.Rows();
        await Parcels(scope).AddRangeAsync(rows);
        await scope.ServiceProvider.GetRequiredService<IAsyncRepository<ParcelItem, string>>().AddRangeAsync(rows.SelectMany(row => row.Items!));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return newScope;
    }

    /// <summary>The database the reads share, which no test writes to.</summary>
    private async Task<IServiceScope> ReadingAsync() => (_shared ??= await SeededAsync())();

    protected static IAsyncRepository<Parcel, string> Parcels(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Parcel, string>>();

    // ---------------------------------------------------------------- reads

    /// <summary>Every shape.</summary>
    public static IEnumerable<NegatedCase> Shapes() =>
        [.. NegatedFilterShapes.Everywhere(), .. NegatedFilterShapes.AcrossARelation(), .. NegatedFilterShapes.Functions(),
            .. NegatedFilterShapes.OverALossyCast(), .. NegatedFilterShapes.AgainstAnotherMember(), .. NegatedFilterShapes.Nullables(), .. NegatedFilterShapes.ComputedPresence(),
            .. NegatedFilterShapes.ThatHoldForANull()];

    [TestCaseSource(nameof(Shapes))]
    public async Task A_negated_filter_answers_as_LINQ_to_Objects_does(NegatedCase negated)
    {
        using var scope = await ReadingAsync();
        var expected = NegatedFilterShapes.Rows().Where(negated.InMemory).ToList();

        var rows = await Parcels(scope).GetFilteredAsync(negated.Filter);

        Assert.That(NegatedFilterShapes.Difference(negated.Text, rows.Select(row => row.Id), expected), Is.Null);
        Assert.That(await Parcels(scope).CountAsync(new QueryOptions<Parcel>().Where(negated.Filter)), Is.EqualTo(expected.Count));
    }

    [Test]
    public async Task Any_negation_of_any_filter_answers_as_LINQ_to_Objects_does()
    {
        using var scope = await ReadingAsync();
        var rows = NegatedFilterShapes.Rows();
        var wrong = new List<string>();
        foreach (var negated in NegatedFilterShapes.Drawn(NegatedFilterShapes.RelationalAtoms, 300))
        {
            var found = await Parcels(scope).GetFilteredAsync(negated.Filter);
            if (NegatedFilterShapes.Difference(negated.Text, found.Select(row => row.Id), rows.Where(negated.InMemory)) is { } difference)
            {
                wrong.Add(difference);
            }
        }

        Assert.That(wrong, Is.Empty, $"{wrong.Count} of 300 differ:\n{string.Join("\n", wrong.Take(10))}");
    }

    /// <summary>What a customization negates over the set, or against the row outside it.</summary>
    public static IEnumerable<CustomizedCase> Customizations() =>
    [
        new("any other row that is not both alike", q => q.Where(x => q.Any(n => n.Kind == 1 && n.Name == "beta" && n.Grade == null && !(n.Weight == x.Weight && n.Kind == x.Kind)))),
        new("no row that is neither alike", q => q.Where(x => !q.Any(n => n.Kind == 1 && n.Code == "x-1" && n.Weight == null && !(n.Weight == x.Weight || n.Name == x.Name)))),
        new("no row that is not unlike", q => q.Where(x => !q.Any(n => n.Kind == 1 && n.Weight == null && n.Name == x.Name && !(n.Weight != x.Weight && n.Kind == 1)))),
        new("no row that is not heavier", q => q.Where(x => !q.Any(n => n.Kind == 1 && n.Name == "beta" && n.Weight != 3 && !(n.Weight > x.Weight && n.Kind == 1)))),
        new("a member that is never null against one that may be", q => q.Where(x => !q.Any(n => n.Name == null && n.Kind == 1 && !(n.Kind < x.Weight && n.Kind == 1)))),
        new("the largest of no rows", q => q.Where(x => !(q.Where(n => n.Kind == x.Weight).Max(n => n.Weight) > 5 && x.Kind == 1))),
        new("the largest of the row alone", q => q.Where(x => !(q.Where(n => n.Id == x.Id).Max(n => n.Weight) == 3 && x.Kind == 1))),
        new("the largest against the row's own", q => q.Where(x => !(q.Where(n => n.Name == "beta" && n.Weight != 7).Max(n => n.Weight) < x.Weight && x.Kind == 1))),
        new("the label of the first", q => q.Where(x => !(q.Where(n => n.Id == x.Id).OrderBy(n => n.Code).First().Grade >= ParcelGrade.Mid && x.Kind == 1))),
        new("a set that holds a null", q => q.Where(x => !(q.Where(n => n.Kind == 1 && n.Weight != 3).Select(n => n.Weight).Contains(x.Weight) && x.Kind == 1))),
        new("a function of a row against the row outside", q => q.Where(x => q.Any(n => n.Kind == 2 && n.Name == "beta" && n.Weight == null && n.Grade == null && !(n.Name!.Trim() == x.Name && n.Kind == 2)))),
        new("a function of a row unlike the row outside", q => q.Where(x => q.Any(n => n.Kind == 2 && n.Name == "beta" && n.Weight == null && n.Grade == null && n.Name!.Trim() != x.Name))),
        new("all but a pair", q => q.Where(x => q.All(n => !(n.Weight == x.Weight && n.Name == "zulu")))),
    ];

    [TestCaseSource(nameof(Customizations))]
    public async Task A_negation_inside_a_customization_answers_as_LINQ_to_Objects_does(CustomizedCase customized)
    {
        using var scope = await ReadingAsync();

        var rows = await Parcels(scope).GetAllAsync(new QueryOptions<Parcel>().WithAfterCustomization(customized.Customization));

        var expected = customized.Customization(NegatedFilterShapes.Rows().AsQueryable()).ToList();
        Assert.That(NegatedFilterShapes.Difference(customized.Text, rows.Select(row => row.Id), expected), Is.Null);
    }

    [Test]
    public async Task All_the_rows_without_a_value_pass_a_filter_that_negates()
    {
        using var scope = await ReadingAsync();
        var unnamed = new QueryOptions<Parcel>().Where(x => x.Name == null);

        Assert.That(await Parcels(scope).AllAsync(x => !(x.Name == "beta" && x.Kind == 1), unnamed), Is.True);
        Assert.That(await Parcels(scope).AllAsync(x => !Listed.Contains(x.Name), unnamed), Is.True);
    }

    /// <summary>The filters that read the member a converter writes, as letters that order the other way around.</summary>
    [Test]
    public async Task A_converted_enum_compares_as_its_member()
    {
        var newScope = await SeededAsync(map: parcel => parcel.Converts<ParcelGrade?, string?>(x => x.Grade,
            grade => grade switch { ParcelGrade.Low => "z", ParcelGrade.Mid => "m", ParcelGrade.High => "a", _ => null },
            letter => letter switch { "z" => ParcelGrade.Low, "m" => ParcelGrade.Mid, "a" => ParcelGrade.High, _ => null }));
        using var scope = newScope();
        var wrong = new List<string>();
        foreach (var negated in Shapes().Where(shape => shape.Text.Contains("label")))
        {
            try
            {
                var rows = await Parcels(scope).GetFilteredAsync(negated.Filter);
                if (NegatedFilterShapes.Difference(negated.Text, rows.Select(row => row.Id), NegatedFilterShapes.Rows().Where(negated.InMemory)) is { } difference)
                {
                    wrong.Add(difference);
                }
            }
            catch (Exception refused)
            {
                wrong.Add($"{negated.Text}: {refused.GetType().Name} {refused.Message}");
            }
        }

        Assert.That(wrong, Is.Empty, string.Join("\n", wrong));
    }

    [Test]
    public async Task A_global_filter_that_negates_keeps_the_rows_without_a_value()
    {
        var newScope = await SeededAsync(services => services.AddSingleton(
            new QueryFilters().For<Parcel>(_ => (Expression<Func<Parcel, bool>>)(x => !(x.Name == "beta" && x.Kind == 1)))));
        using var scope = newScope();

        var rows = await Parcels(scope).GetAllAsync();

        Assert.That(NegatedFilterShapes.Difference("the global filter", rows.Select(row => row.Id),
            NegatedFilterShapes.Rows().Where(x => !(x.Name == "beta" && x.Kind == 1))), Is.Null);
    }

    /// <summary>The filter an include carries, and the global one of the entity it loads, which joins it.</summary>
    [Test]
    public async Task An_include_that_negates_loads_the_related_rows_without_a_value([Values] bool global)
    {
        var newScope = await SeededAsync(services =>
        {
            if (global)
            {
                services.AddSingleton(new QueryFilters().For<ParcelItem>(_ => (Expression<Func<ParcelItem, bool>>)(i => !(i.Count == 1 && i.Label == "a"))));
            }
        });
        using var scope = newScope();
        var options = global
            ? new QueryOptions<Parcel>().Include(x => x.Items)
            : new QueryOptions<Parcel>().Include(x => x.Items, items => items.Where(i => !(i.Count == 1 && i.Label == "a")));

        var rows = await Parcels(scope).GetAllAsync(options);

        Assert.That(rows.SelectMany(row => row.Items ?? []).Select(item => item.Id), Is.EquivalentTo(
            NegatedFilterShapes.Rows().SelectMany(row => row.Items!).Where(i => !(i.Count == 1 && i.Label == "a")).Select(item => item.Id)));
    }

    // ---------------------------------------------------------------- writes

    /// <summary>A few of the shapes the reads test: a write by a filter renders it the same way.</summary>
    public static IEnumerable<NegatedCase> Written() => Shapes().Where(shape => shape.Text
        is "!(a && b)" or "!(a || b)" or "!list.Contains(member)" or "!member.StartsWith(v)" or "!(member > v && b)" or "x.Items.All(a && b)");

    [TestCaseSource(nameof(Written))]
    public async Task An_update_by_a_negated_filter_writes_the_rows_CSharp_answers(NegatedCase negated)
    {
        var newScope = await SeededAsync();
        var expected = NegatedFilterShapes.Rows().Where(negated.InMemory).ToList();
        long written;
        using (var scope = newScope())
        {
            written = await Parcels(scope).UpdateManyAsync(negated.Filter, x => new Parcel { Marked = true });
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using var reading = newScope();
        var marked = await Parcels(reading).GetFilteredAsync(x => x.Marked);
        Assert.That(NegatedFilterShapes.Difference(negated.Text, marked.Select(row => row.Id), expected), Is.Null);
        Assert.That(written, Is.EqualTo(expected.Count));
    }

    [TestCaseSource(nameof(Written))]
    public async Task A_delete_by_a_negated_filter_removes_the_rows_CSharp_answers(NegatedCase negated)
    {
        var newScope = await SeededAsync();
        long deleted;
        using (var scope = newScope())
        {
            deleted = await Parcels(scope).DeleteManyAsync(negated.Filter);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using var reading = newScope();
        var left = await Parcels(reading).GetAllAsync();
        Assert.That(NegatedFilterShapes.Difference($"what {negated.Text} left", left.Select(row => row.Id),
            NegatedFilterShapes.Rows().Where(row => !negated.InMemory(row))), Is.Null);
        Assert.That(deleted, Is.EqualTo(NegatedFilterShapes.Rows().Count(negated.InMemory)));
    }

    // ---------------------------------------------------------------- the statement

    [Test]
    public async Task A_member_that_is_never_null_is_negated_in_the_plain_form()
    {
        using var scope = await ReadingAsync();
        string Statement(Expression<Func<Parcel, bool>> filter) =>
            ((IExplainableRepository<Parcel>)Parcels(scope)).Explain(new QueryOptions<Parcel>().Where(filter)).Statement;

        var codes = new[] { "x-1", "z-9" };
        Assert.That(Statement(x => !(x.Kind == 1 && x.Code == "x-1")), Does.Contain("NOT (").And.Not.Contain("NULL"), "the form an index serves");
        Assert.That(Statement(x => !codes.Contains(x.Code)), Does.Contain("NOT (").And.Not.Contain("NULL"));
        Assert.That(Statement(x => !x.Code.StartsWith("x")), Does.Contain("NOT (").And.Not.Contain("NULL"));
        Assert.That(Statement(x => !(Db.Like(x.Code, "x%") && x.Kind == 1)), Does.Contain("NOT (").And.Not.Contain("CASE"));
        Assert.That(Statement(x => x.Kind == 1 && x.Name == "beta"), Does.Not.Contain("NULL"), "a filter that negates nothing is as it was");
    }
}
