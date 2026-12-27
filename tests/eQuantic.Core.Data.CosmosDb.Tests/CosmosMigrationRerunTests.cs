using System.Net;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.CosmosDb.Migration;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>An item whose container the migrations of these tests evolve.</summary>
public sealed class Voucher
{
    public string Id { get; set; } = "";

    public string Tenant { get; set; } = "";

    public string Series { get; set; } = "";

    public int Number { get; set; }

    public int Amount { get; set; }

    [DefaultValue("web")]
    public string Channel { get; set; } = "";
}

/// <summary>An item whose container the migrations of these tests create, with all that a model declares of one.</summary>
public sealed class Coupon
{
    public string Id { get; set; } = "";

    public string Tenant { get; set; } = "";

    public string Series { get; set; } = "";

    public int Number { get; set; }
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
///     A migration that made its change and was not recorded, against the Cosmos DB emulator: the process stopped in between,
///     or the answer was lost. It runs again whole, so each of its steps meets the change it made.
/// </summary>
[TestFixture]
public sealed class CosmosMigrationRerunTests : CosmosIntegrationTest
{
    private static readonly RerunStep[] Steps =
    [
        new("EnsureCollection", migration => migration.For<Coupon>(coupon => coupon.EnsureCollection())),
        Of("CompositeIndex", voucher => voucher.CompositeIndex(keys => keys.Descending(x => x.Amount).Ascending(x => x.Series))),
        Of("AddField", voucher => voucher.AddField(x => x.Channel)),
        Of("ConvertField, to a number", voucher => voucher.ConvertField(x => x.Amount, MigrationFieldType.String, MigrationFieldType.Int32)),
        Of("ConvertField, to a text", voucher => voucher.ConvertField(x => x.Number, MigrationFieldType.Int32, MigrationFieldType.String)),
        Of("ConvertField, to a number and then to another", voucher => voucher
            .ConvertField(x => x.Amount, MigrationFieldType.String, MigrationFieldType.Int32)
            .ConvertField(x => x.Amount, MigrationFieldType.Int32, MigrationFieldType.Int64)),
        Of("RenameField", voucher => voucher.RenameField("bearer", "holder")),
        Of("Update", voucher => voucher.Update(x => x.Series == "a", set => set.Set(x => x.Series, "z"))),
        Of("DropCollection", voucher => voucher.DropCollection("vouchers")),
    ];

    private static RerunStep Of(string name, Action<ICollectionMigration<Voucher>> declare) => new(name, migration => migration.For(declare));

    [TestCaseSource(nameof(Steps))]
    public async Task A_migration_stopped_before_it_was_recorded_runs_again_and_is_recorded(RerunStep step)
    {
        var stops = true;
        await using var db = await VoucherDatabase.CreateAsync(Database.Client, new RerunMigration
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
        var before = await db.ContentsAsync();

        Assert.That(() => db.Resolve<IMigrationRunner>().RunAsync(), Throws.InstanceOf<OperationCanceledException>());
        var made = await db.ContentsAsync();
        Assert.That(made, Is.Not.EqualTo(before), "the step made its change");
        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Is.Empty, "and nothing recorded it");

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await db.ContentsAsync(), Is.EqualTo(made), "the second run found it made, and changed nothing");
        Assert.That(await db.Resolve<IMigrationHistory>().GetAppliedIdsAsync(), Has.Count.EqualTo(1));
        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.Zero, "and nothing is pending any more");
    }

    [Test]
    public async Task A_database_created_after_a_container_was_dropped_passes_over_it()
    {
        await using var db = await VoucherDatabase.CreateAsync(Database.Client, new RerunMigration
        {
            Steps = migration => migration.For<Coupon>(coupon => coupon.EnsureCollection().DropCollection("stubs")),
        });

        Assert.That(await db.Resolve<IMigrationRunner>().RunAsync(), Is.EqualTo(1));

        Assert.That(await db.NamesAsync(), Is.EqualTo(new[] { "coupons", "vouchers" }));
    }

    [Test]
    public void Dropping_a_container_of_a_database_that_is_not_there_still_fails()
    {
        var nowhere = Database.Client.GetDatabase("nowhere_" + Guid.NewGuid().ToString("N"));
        var builder = new MigrationBuilder();
        builder.For<Voucher>(voucher => voucher.DropCollection("vouchers"));

        // The answer to the drop is the one a missing container has: only the database's own says which of the two is missing.
        Assert.That(() => new CosmosMigrationExecutor(nowhere, new CosmosModelBuilder().Build()).ApplyAsync(builder.Operations),
            Throws.InstanceOf<CosmosException>().With.Property(nameof(CosmosException.StatusCode)).EqualTo(HttpStatusCode.NotFound));
    }

    /// <summary>A database of a test's own, with the vouchers' container as an earlier version of the model left it.</summary>
    private sealed class VoucherDatabase : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;

        private VoucherDatabase(CosmosClient client, Data.Migration.Migration[] migrations)
        {
            var services = new ServiceCollection();
            services.AddSingleton(client);
            services.AddCosmosDatabase("emulator", "rerun_" + Guid.NewGuid().ToString("N"), model => model
                .Entity<Voucher>(entity => entity.Container("vouchers").PartitionKey(x => x.Tenant))
                .Entity<Coupon>(entity => entity.Container("coupons").PartitionKey(x => x.Tenant).TimeToLive(TimeSpan.FromHours(1))
                    .ClusteringKey(x => x.Series).ClusteringKey(x => x.Number, descending: true)));
            services.AddCosmosRepositories();
            services.AddCosmosMigrations(source =>
            {
                foreach (var migration in migrations)
                {
                    source.Add(migration);
                }
            });
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
        }

        public Database Database => Resolve<Database>();

        public static async Task<VoucherDatabase> CreateAsync(CosmosClient client, params Data.Migration.Migration[] migrations)
        {
            var db = new VoucherDatabase(client, migrations);
            Container container = await db.Database.CreateContainerAsync("vouchers", "/tenant");
            await container.CreateItemAsync(new JsonObject
            {
                ["id"] = "1", ["tenant"] = "acme", ["series"] = "a", ["number"] = 1, ["amount"] = "10", ["bearer"] = "ana",
            }, new PartitionKey("acme"));
            await container.CreateItemAsync(new JsonObject
            {
                ["id"] = "2", ["tenant"] = "acme", ["series"] = "b", ["number"] = 2, ["amount"] = "20", ["bearer"] = "rui", ["channel"] = "phone",
            }, new PartitionKey("acme"));
            return db;
        }

        public T Resolve<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

        /// <summary>The containers of the database but the ones the provider keeps for itself, by name.</summary>
        public async Task<string[]> NamesAsync() =>
            [.. (await ReadAsync(Database.GetContainerQueryIterator<ContainerProperties>()))
                .Select(properties => properties.Id).Where(name => !name.StartsWith('_')).Order(StringComparer.Ordinal)];

        /// <summary>
        ///     Everything the database holds but what the provider keeps for itself: its containers, with what each is indexed
        ///     by and expires after, and their items.
        /// </summary>
        public async Task<string> ContentsAsync()
        {
            var contents = new JsonObject();
            foreach (var properties in (await ReadAsync(Database.GetContainerQueryIterator<ContainerProperties>()))
                         .Where(properties => !properties.Id.StartsWith('_')).OrderBy(properties => properties.Id, StringComparer.Ordinal))
            {
                var items = await ReadAsync(Database.GetContainer(properties.Id).GetItemQueryIterator<JsonObject>("SELECT * FROM c"));
                contents[properties.Id] = new JsonObject
                {
                    ["partitionKey"] = properties.PartitionKeyPath,
                    ["timeToLive"] = properties.DefaultTimeToLive,
                    ["composites"] = new JsonArray([.. properties.IndexingPolicy.CompositeIndexes
                        .Select(composite => JsonValue.Create(string.Join(", ", composite.Select(path => $"{path.Path} {path.Order}"))))]),
                    ["items"] = new JsonArray([.. items.OrderBy(item => item["id"]!.GetValue<string>(), StringComparer.Ordinal).Select(Written)]),
                };
            }

            return contents.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }

        /// <summary>What was written of an item: a rewrite with the same values moves the server's own properties alone.</summary>
        private static JsonNode Written(JsonObject item) =>
            new JsonObject(item.Where(property => !property.Key.StartsWith('_'))
                .Select(property => KeyValuePair.Create(property.Key, property.Value?.DeepClone())));

        private static async Task<List<T>> ReadAsync<T>(FeedIterator<T> feed)
        {
            using var iterator = feed;
            var read = new List<T>();
            while (iterator.HasMoreResults)
            {
                read.AddRange(await iterator.ReadNextAsync());
            }

            return read;
        }

        public async ValueTask DisposeAsync()
        {
            await Database.DeleteAsync();
            _scope.Dispose();
            await _provider.DisposeAsync();
        }
    }
}
