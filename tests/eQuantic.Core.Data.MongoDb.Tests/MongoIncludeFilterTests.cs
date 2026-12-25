using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson.Serialization.Attributes;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>A fleet whose vans live in a collection of their own; the navigation is in no document.</summary>
public sealed class Fleet : IEntity<string>
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";

    [BsonIgnoreIfNull]
    public Van[]? Vans { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A van of a fleet.</summary>
public sealed class Van : IEntity<string>
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string FleetId { get; set; } = "";

    public string Plate { get; set; } = "";

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>
///     An include loads the related documents a read of their entity would return: the global filter runs in the
///     <c>$match</c> of the include's own <c>$lookup</c>, against a real MongoDB.
/// </summary>
[TestFixture]
public sealed class MongoIncludeFilterTests : MongoIntegrationTest
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly ShapeRunner Ana = new() { Name = "ana" };
    private static readonly ShapeRunner Bia = new() { Name = "bia" };
    private static readonly ShapeRun Build = new() { Name = "build" };
    private static readonly ShapeRun Deploy = new() { Name = "deploy" };

    // The secret step is the newest of its run: a limit that counted it would answer one step short.
    private static readonly ShapeStep[] Steps =
    [
        Step(Build, "old", 1, Ana), Step(Build, "middle", 2, Bia), Step(Build, "new", 3, Ana), Step(Build, "secret", 4, Ana),
        Step(Deploy, "secret", 5, Bia),
    ];

    private static ShapeStep Step(ShapeRun run, string status, int minute, ShapeRunner runner) =>
        new() { ShapeRunId = run.Id, Status = status, StartedAt = T0.AddMinutes(minute), RunnerId = runner.Id };

    private static QueryFilters HidingSecrets => new QueryFilters().For<ShapeStep>(step => step.Status != "secret");

    private static async Task<MongoTestDatabase> SeedAsync(QueryFilters filters)
    {
        var db = NewDatabase(services => services.AddSingleton(filters));
        await db.Database.GetCollection<ShapeRun>("ShapeRun").InsertManyAsync([Build, Deploy]);
        await db.Database.GetCollection<ShapeRunner>("ShapeRunner").InsertManyAsync([Ana, Bia]);
        await db.Database.GetCollection<ShapeStep>("ShapeStep").InsertManyAsync(Steps);
        return db;
    }

    private static QueryOptions<ShapeRun> Runs => new QueryOptions<ShapeRun>().OrderBy(run => run.Name);

    private static async Task<List<TEntity>> ReadAsync<TEntity>(MongoTestDatabase db, QueryOptions<TEntity> options)
        where TEntity : class, IEntity<string> =>
        (await db.Resolve<IAsyncRepository<TEntity, string>>().GetAllAsync(options)).ToList();

    private static IEnumerable<string> Statuses(ShapeRun run) => run.Steps!.Select(step => step.Status);

    [Test]
    public async Task A_collection_leaves_out_what_the_global_filter_hides()
    {
        using var db = await SeedAsync(HidingSecrets);

        var runs = await ReadAsync(db, Runs.Include(run => run.Steps));
        var all = await ReadAsync(db, Runs.Include(run => run.Steps).IgnoringQueryFilters());

        Assert.That(Statuses(runs[0]), Is.EquivalentTo(new[] { "old", "middle", "new" }));
        Assert.That(runs[1].Name, Is.EqualTo("deploy"), "a run whose every step is hidden is still read");
        Assert.That(runs[1].Steps, Is.Empty);
        Assert.That(all.Select(run => run.Steps!.Count), Is.EqualTo(new[] { 4, 1 }));
    }

    [Test]
    public async Task A_shape_counts_its_skip_and_limit_over_the_documents_the_filter_lets_through()
    {
        using var db = await SeedAsync(HidingSecrets);

        var newest = await ReadAsync(db, Runs.Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));
        var next = await ReadAsync(db, Runs.Include(run => run.Steps,
            steps => steps.Where(step => step.Status != "old").OrderByDescending(step => step.StartedAt).Skip(1).Take(2)));
        var all = await ReadAsync(db, Runs.IgnoringQueryFilters()
            .Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));

        Assert.That(Statuses(newest[0]), Is.EqualTo(new[] { "new", "middle" }), "the hidden step takes no place in the limit");
        Assert.That(newest[1].Steps, Is.Empty);
        Assert.That(Statuses(next[0]), Is.EqualTo(new[] { "middle" }));
        Assert.That(Statuses(all[0]), Is.EqualTo(new[] { "secret", "new" }));
    }

    [Test]
    public async Task A_reference_to_a_hidden_document_stays_null_and_its_owner_is_read()
    {
        using var db = await SeedAsync(new QueryFilters().For<ShapeRunner>(runner => runner.Name != "bia"));
        var options = () => new QueryOptions<ShapeStep>().OrderBy(step => step.StartedAt).Include(nameof(ShapeStep.Runner));

        var steps = await ReadAsync(db, options());
        var all = await ReadAsync(db, options().IgnoringQueryFilters());

        Assert.That(steps.Select(step => step.Runner?.Name), Is.EqualTo(new[] { "ana", null, "ana", "ana", null }));
        Assert.That(steps[1].RunnerId, Is.EqualTo(Bia.Id), "the key still says who it is");
        Assert.That(all.Select(step => step.Runner?.Name), Is.EqualTo(new[] { "ana", "bia", "ana", "ana", "bia" }));
    }

    [Test]
    public async Task Two_includes_of_one_read_are_each_filtered()
    {
        using var db = await SeedAsync(new QueryFilters()
            .For<ShapeRunner>(runner => runner.Name != "bia")
            .For<ShapeLog>(log => log.Text != "noise"));
        await db.Database.GetCollection<ShapeLog>("ShapeLog").InsertManyAsync(
        [
            new ShapeLog { ShapeStepId = Steps[1].Id, Text = "kept" }, new ShapeLog { ShapeStepId = Steps[1].Id, Text = "noise" },
        ]);

        var step = (await ReadAsync(db, new QueryOptions<ShapeStep>().Where(step => step.Status == "middle")
            .Include(nameof(ShapeStep.Runner), nameof(ShapeStep.Logs)))).Single();

        Assert.That(step.Runner, Is.Null);
        Assert.That(step.Logs!.Select(log => log.Text), Is.EqualTo(new[] { "kept" }));
        Assert.That(step.StartedAt, Is.EqualTo(T0.AddMinutes(2)), "the entity's own fields survive the joins");
    }

    [Test]
    public async Task An_array_navigation_is_filtered_as_a_list_is()
    {
        using var db = NewDatabase(services => services.AddSingleton(new QueryFilters().For<Van>(van => van.Plate != "hidden")));
        var fleet = new Fleet { Name = "north" };
        await db.Database.GetCollection<Fleet>("Fleet").InsertOneAsync(fleet);
        await db.Database.GetCollection<Van>("Van").InsertManyAsync(
            [new Van { FleetId = fleet.Id, Plate = "seen" }, new Van { FleetId = fleet.Id, Plate = "hidden" }]);

        var loaded = (await ReadAsync(db, new QueryOptions<Fleet>().Include(nameof(Fleet.Vans)))).Single();

        Assert.That(loaded.Vans!.Select(van => van.Plate), Is.EqualTo(new[] { "seen" }));
    }

    /// <summary>A document written before the member existed has no such field, and the live-rows filter reads it as null.</summary>
    [Test]
    public async Task A_soft_deleted_document_stays_out_and_one_without_the_field_does_not()
    {
        using var db = NewDatabase(services => services.AddSingleton(new QueryFilters().For<ShapeVersion>(version => version.DeletedAt == null)));
        var package = new ShapePackage { Name = "core" };
        await db.Database.GetCollection<ShapePackage>("ShapePackage").InsertOneAsync(package);
        await db.Database.GetCollection<ShapeVersion>("ShapeVersion").InsertManyAsync(
        [
            new ShapeVersion { ShapePackageId = package.Id, Label = "live" },
            new ShapeVersion { ShapePackageId = package.Id, Label = "deleted", DeletedAt = T0 },
        ]);
        await db.Database.GetCollection<MongoDB.Bson.BsonDocument>("ShapeVersion").InsertOneAsync(
            new MongoDB.Bson.BsonDocument { { "_id", "older" }, { "ShapePackageId", package.Id }, { "Label", "older" } });

        var loaded = (await ReadAsync(db, new QueryOptions<ShapePackage>().Include(nameof(ShapePackage.Versions)))).Single();

        Assert.That(loaded.Versions!.Select(version => version.Label), Is.EquivalentTo(new[] { "live", "older" }));
    }

    [Test]
    public async Task A_global_filter_that_crosses_a_relation_filters_an_include()
    {
        using var db = await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Runner!.Name != "bia"));

        var plain = await ReadAsync(db, Runs.Include(run => run.Steps));
        var shaped = await ReadAsync(db, Runs.Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(1)));
        var synchronous = db.Resolve<IRepository<ShapeRun, string>>().GetAll(Runs.Include(run => run.Steps)).ToList();

        Assert.That(Statuses(plain[0]), Is.EquivalentTo(new[] { "old", "new", "secret" }));
        Assert.That(plain[1].Steps, Is.Empty);
        Assert.That(Statuses(shaped[0]), Is.EqualTo(new[] { "secret" }));
        Assert.That(synchronous.Select(run => run.Steps!.Count), Is.EqualTo(new[] { 3, 0 }), "a synchronous read is filtered too");
    }

    /// <summary>Past 10,000 related keys the filter's relation is a <c>$lookup</c> inside the include's own, whose field no document keeps.</summary>
    [Test]
    public async Task A_global_filter_whose_relation_holds_more_keys_than_an_in_filters_an_include()
    {
        using var db = await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Runner!.Name != "bia"));
        await db.Database.GetCollection<ShapeRunner>("ShapeRunner").InsertManyAsync(
            Enumerable.Range(0, 10_001).Select(index => new ShapeRunner { Name = "runner-" + index }));

        var plain = await ReadAsync(db, Runs.Include(run => run.Steps));
        var shaped = await ReadAsync(db, Runs.Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(1)));

        Assert.That(Statuses(plain[0]), Is.EquivalentTo(new[] { "old", "new", "secret" }));
        Assert.That(plain[1].Steps, Is.Empty);
        Assert.That(Statuses(shaped[0]), Is.EqualTo(new[] { "secret" }));
    }

    [Test]
    public async Task The_plan_shows_the_filter_inside_the_lookup()
    {
        using var db = await SeedAsync(HidingSecrets);
        var runs = (IExplainableRepository<ShapeRun>)db.Resolve<IAsyncRepository<ShapeRun, string>>();

        Assert.That(runs.Explain(Runs.Include(run => run.Steps)).Statement, Does.Contain("$lookup").And.Contain("secret"));
        Assert.That(runs.Explain(Runs.Include(run => run.Steps).IgnoringQueryFilters()).Statement, Does.Not.Contain("secret"));
    }
}
