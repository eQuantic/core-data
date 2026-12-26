using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.MongoDb.Extensions;
using eQuantic.Core.Data.MongoDb.Migration;
using eQuantic.Core.Domain.Entities;
using MongoDB.Bson;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>A document whose collection the migrations of these tests evolve.</summary>
[Entity("vouchers")]
public sealed class Voucher
{
    public string Id { get; set; } = "";

    public string Series { get; set; } = "";

    public int Number { get; set; }

    public int Amount { get; set; }

    [DefaultValue("web")]
    public string Channel { get; set; } = "";

    public DateTime UsedAt { get; set; }
}

/// <summary>A document whose collection the migrations of these tests create, with every index a model declares.</summary>
[Entity("coupons")]
[TimeToLive(3600)]
public sealed class Coupon : IEntityTimeMark
{
    public string Id { get; set; } = "";

    [ClusteringKey(Order = 0)]
    public string Series { get; set; } = "";

    [ClusteringKey(Order = 1, Descending = true)]
    public int Number { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
///     A migration whose steps a test states. It declares none unless one does: the assembly scan of every test database
///     finds it too, and records it empty.
/// </summary>
[Migration("Runs again", 2026, 12, 26, 0, 0, 1)]
public sealed class RerunMigration : Data.Migration.Migration
{
    public Action<IMigrationBuilder>? Steps { get; init; }

    public override void Up(IMigrationBuilder migration) => Steps?.Invoke(migration);
}

/// <summary>A step of a migration, by name.</summary>
/// <param name="Name">What the step is.</param>
/// <param name="Declare">Declares it.</param>
public sealed record RerunStep(string Name, Action<IMigrationBuilder> Declare)
{
    public override string ToString() => Name;
}

/// <summary>
///     A migration that made its change and was not recorded, against a real server: the process stopped in between, or the
///     answer was lost. It runs again whole, so each of its steps meets the change it made.
/// </summary>
[TestFixture]
public sealed class MongoMigrationRerunTests : MongoIntegrationTest
{
    /// <summary>Every declared step the provider has.</summary>
    internal static readonly RerunStep[] Steps =
    [
        new("EnsureCollection", migration => migration.For<Coupon>(coupon => coupon.EnsureCollection())),
        Of("Index", voucher => voucher.Index(x => x.Channel)),
        Of("Index, unique and named", voucher => voucher.Index(x => x.Number, options => options.Unique().Named("ux_number"))),
        Of("Index, filtered", voucher => voucher.Index(x => x.Number, options => options.Filtered(x => x.Number > 1))),
        Of("Index, text", voucher => voucher.Index(x => x.Series, options => options.Text())),
        Of("Index, TTL", voucher => voucher.Index(x => x.UsedAt, options => options.Ttl(TimeSpan.FromDays(7)))),
        Of("CompositeIndex", voucher => voucher.CompositeIndex(keys => keys.Descending(x => x.Amount).Ascending(x => x.Series))),
        Of("AddField", voucher => voucher.AddField(x => x.Channel)),
        Of("DropField", voucher => voucher.DropField("Legacy")),
        Of("ConvertField, to a number", voucher => voucher.ConvertField(x => x.Amount, MigrationFieldType.String, MigrationFieldType.Int32)),
        Of("ConvertField, to a text", voucher => voucher.ConvertField(x => x.Number, MigrationFieldType.Int32, MigrationFieldType.String)),
        Of("RenameField", voucher => voucher.RenameField("Bearer", "Holder")),
        Of("Update", voucher => voucher.Update(x => x.Series == "a", set => set.Set(x => x.Series, "z"))),
        Of("RenameCollection", voucher => voucher.RenameCollection("vouchers", "slips")),
        Of("DropCollection", voucher => voucher.DropCollection("vouchers")),
    ];

    private static RerunStep Of(string name, Action<ICollectionMigration<Voucher>> declare) => new(name, migration => migration.For(declare));

    [TestCaseSource(nameof(Steps))]
    public async Task A_migration_stopped_before_it_was_recorded_runs_again_and_is_recorded(RerunStep step)
    {
        var stops = true;
        using var db = await NewVouchersAsync(new RerunMigration
        {
            Steps = migration =>
            {
                step.Declare(migration);
                migration.Run((_, _) =>
                {
                    // The first run stops here: the step before this one is made, and nothing records it.
                    var stopped = stops;
                    stops = false;
                    return stopped ? throw new OperationCanceledException("the process stopped") : Task.CompletedTask;
                });
            },
        });
        var before = await ContentsAsync(db.Database);

        Assert.That(() => db.Resolve<IMigrationRunner>().RunAsync(), Throws.InstanceOf<OperationCanceledException>());
        var made = await ContentsAsync(db.Database);
        Assert.That(made, Is.Not.EqualTo(before), "the step made its change");
        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Is.Empty, "and nothing recorded it");

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await ContentsAsync(db.Database), Is.EqualTo(made), "the second run found it made, and changed nothing");
        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Has.Count.EqualTo(1));
        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.Zero, "and nothing is pending any more");
    }

    [Test]
    public async Task A_rename_that_landed_after_its_answer_was_lost_is_found_made()
    {
        var rename = new RerunMigration { Steps = migration => migration.For<Voucher>(voucher => voucher.RenameCollection("vouchers", "slips")) };
        using var db = await NewVouchersAsync(rename);
        var settings = MongoTestServer.Client.Settings.Clone();
        settings.SocketTimeout = TimeSpan.FromSeconds(1);
        using var impatient = new MongoClient(settings);
        var name = db.Database.DatabaseNamespace.DatabaseName;
        await impatient.GetDatabase(name).RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1)); // Connected before the stall.

        IAsyncDisposable? stall = null;
        var renamesMeanwhile = new RerunMigration
        {
            Steps = migration =>
            {
                migration.Run(async (_, _) => stall = await MongoTestServer.StallAsync(TimeSpan.FromSeconds(3)));
                rename.Up(migration);
            },
        };
        try
        {
            Assert.That(() => ApplyAsync(impatient.GetDatabase(name), renamesMeanwhile), Throws.InstanceOf<MongoConnectionException>());
        }
        finally
        {
            await (stall?.DisposeAsync() ?? ValueTask.CompletedTask);
        }

        Assert.That(() => NamesAsync(db.Database), Is.EqualTo(new[] { "slips" }).After(15_000, 100), "the server renamed it all the same");

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Has.Count.EqualTo(1));
        Assert.That(await db.Database.GetCollection<BsonDocument>("slips").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty), Is.EqualTo(2));
    }

    [Test]
    public async Task A_rename_that_is_neither_to_make_nor_made_still_fails()
    {
        using var db = await NewVouchersAsync();
        await db.Database.GetCollection<BsonDocument>("slips").InsertOneAsync(new BsonDocument("_id", "3"));
        await db.Database.CreateViewAsync("seen", "vouchers", new EmptyPipelineDefinition<BsonDocument>());
        var before = await ContentsAsync(db.Database);

        Assert.Multiple(() =>
        {
            Assert.That(() => RenameAsync("vouchers", "slips"), Throws.InstanceOf<MongoCommandException>()
                .With.Property(nameof(MongoCommandException.CodeName)).EqualTo("NamespaceExists"), "both names are there");
            Assert.That(() => RenameAsync("nowhere", "somewhere"), Throws.InstanceOf<MongoCommandException>()
                .With.Property(nameof(MongoCommandException.CodeName)).EqualTo("NamespaceNotFound"), "neither name is there");
            Assert.That(() => RenameAsync("nowhere", "seen"), Throws.InstanceOf<MongoCommandException>()
                .With.Property(nameof(MongoCommandException.CodeName)).EqualTo("NamespaceNotFound"), "the new name is a view's, which no rename leaves");
            Assert.That(() => RenameAsync("seen", "slips"), Throws.InstanceOf<MongoCommandException>(), "both names are there, the old one a view's");
            Assert.That(() => RenameAsync("vouchers", "vouchers"), Throws.InstanceOf<MongoCommandException>(), "the two names are one");
        });
        Assert.That(await ContentsAsync(db.Database), Is.EqualTo(before), "and nothing changed");

        Task RenameAsync(string from, string to) => ApplyAsync(db.Database,
            new RerunMigration { Steps = migration => migration.For<Voucher>(voucher => voucher.RenameCollection(from, to)) });
    }

    [Test]
    public async Task A_database_created_after_a_collection_was_renamed_or_dropped_passes_over_it()
    {
        using var db = NewDatabase(services => services.AddMongoMigrations(source => source.Add(new RerunMigration
        {
            Steps = migration => migration.For<Voucher>(voucher => voucher
                .EnsureCollection()
                .RenameCollection("slips", "vouchers")
                .DropCollection("stubs")),
        })));

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await NamesAsync(db.Database), Is.EqualTo(new[] { "vouchers" }));
    }

    private static Task ApplyAsync(IMongoDatabase database, RerunMigration migration)
    {
        var builder = new MigrationBuilder();
        migration.Up(builder);
        return new MongoMigrationExecutor(database).ApplyAsync(builder.Operations);
    }

    /// <summary>The collections of a database but the ones the provider keeps for itself, by name.</summary>
    private static async Task<string[]> NamesAsync(IMongoDatabase database) =>
        [.. (await (await database.ListCollectionNamesAsync()).ToListAsync()).Where(name => !name.StartsWith('_')).Order(StringComparer.Ordinal)];

    private static async Task<MongoTestDatabase> NewVouchersAsync(params Data.Migration.Migration[] migrations)
    {
        var db = NewDatabase(services => services.AddMongoMigrations(source =>
        {
            foreach (var migration in migrations)
            {
                source.Add(migration);
            }
        }));
        await db.Database.GetCollection<BsonDocument>("vouchers").InsertManyAsync(
        [
            new BsonDocument { { "_id", "1" }, { "Series", "a" }, { "Number", 1 }, { "Amount", "10" }, { "Bearer", "ana" }, { "Legacy", true } },
            new BsonDocument { { "_id", "2" }, { "Series", "b" }, { "Number", 2 }, { "Amount", "20" }, { "Bearer", "rui" }, { "Channel", "phone" } },
        ]);
        return db;
    }

    /// <summary>
    ///     Everything a database holds but what the provider keeps for itself: its collections, the indexes and the documents of
    ///     each.
    /// </summary>
    private static async Task<string> ContentsAsync(IMongoDatabase database)
    {
        var contents = new BsonDocument();
        foreach (var collection in (await (await database.ListCollectionsAsync()).ToListAsync())
                     .Where(collection => collection["name"].AsString is var name && !name.StartsWith('_') && !name.StartsWith("system."))
                     .OrderBy(collection => collection["name"].AsString, StringComparer.Ordinal))
        {
            var held = database.GetCollection<BsonDocument>(collection["name"].AsString);
            contents.Add(collection["name"].AsString, new BsonDocument
            {
                { "type", collection["type"] },
                { "options", collection["options"] },
                { "indexes", new BsonArray(collection["type"] == "view" ? [] : (await (await held.Indexes.ListAsync()).ToListAsync())
                    .OrderBy(index => index["name"].AsString, StringComparer.Ordinal)) },
                { "documents", new BsonArray(await held.Find(FilterDefinition<BsonDocument>.Empty).SortBy(document => document["_id"]).ToListAsync()) },
            });
        }

        return contents.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { Indent = true });
    }
}
