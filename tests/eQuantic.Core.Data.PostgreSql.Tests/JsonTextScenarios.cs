using System.Text.Json.Nodes;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A setting whose payload is JSON kept as its text: a <c>string</c> member declared stored as JSON.</summary>
public sealed class Setting : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public string? Payload { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The settings' table, the same on every engine.</summary>
internal static class JsonTextSchema
{
    public static RelationalModelBuilder Configure(RelationalModelBuilder builder) => builder
        .Entity<Setting>(entity => entity.Json(x => x.Payload));

    public static void Migrate(IMigrationBuilder migration) => migration
        .For<Setting>(setting => setting.EnsureCollection());
}

/// <summary>
///     A <c>string</c> member declared stored as JSON is written as JSON from an entity write and a set-based update, read
///     back equal as JSON, keeps a null, and refuses what is not JSON. The same on every engine.
/// </summary>
internal static class JsonTextScenarios
{
    private const string Written = """{"b": 1, "a": [true, null], "nested": {"text": "olá"}}""";

    private static IAsyncRepository<Setting, Guid> Repo(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Setting, Guid>>();

    private static Task CommitAsync(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

    private static bool SameJson(string? read, string expected) =>
        read is not null && JsonNode.DeepEquals(JsonNode.Parse(read), JsonNode.Parse(expected));

    public static async Task JsonTextRoundTrips(Func<IServiceScope> newScope)
    {
        var filled = new Setting { Name = "filled", Payload = Written };
        var empty = new Setting { Name = "empty" };
        using (var scope = newScope())
        {
            await Repo(scope).AddAsync(filled);
            await Repo(scope).AddAsync(empty);
            await CommitAsync(scope);
        }

        using (var scope = newScope())
        {
            var read = await Repo(scope).GetAsync(filled.Id);
            Assert.That(SameJson(read!.Payload, Written), Is.True, $"the same JSON comes back: {read.Payload}");
            Assert.That((await Repo(scope).GetAsync(empty.Id))!.Payload, Is.Null, "a null stays null");
            var nulls = await Repo(scope).GetAllAsync(new QueryOptions<Setting>().Where(x => x.Payload == null));
            Assert.That(nulls.Select(x => x.Name), Is.EqualTo(new[] { "empty" }), "a null test finds it");

            read.Payload = """{"changed": true}""";
            await Repo(scope).ModifyAsync(read);
            await CommitAsync(scope);
        }

        using (var scope = newScope())
        {
            Assert.That(SameJson((await Repo(scope).GetAsync(filled.Id))!.Payload, """{"changed": true}"""), Is.True,
                "a modified entity writes its JSON");
        }
    }

    public static async Task ASetBasedUpdateWritesJson(Func<IServiceScope> newScope)
    {
        var setting = new Setting { Name = "job", Payload = """{"state": "queued"}""" };
        using (var scope = newScope())
        {
            await Repo(scope).AddAsync(setting);
            await CommitAsync(scope);
        }

        using (var scope = newScope())
        {
            var matched = await Repo(scope).UpdateManyAsync(x => x.Id == setting.Id, x => new Setting { Payload = """{"state": "done"}""" });
            Assert.That(matched, Is.EqualTo(1L));
        }

        using (var scope = newScope())
        {
            Assert.That(SameJson((await Repo(scope).GetAsync(setting.Id))!.Payload, """{"state": "done"}"""), Is.True);
        }
    }

    public static async Task AnUpsertAndABulkInsertWriteJson(Func<IServiceScope> newScope)
    {
        var upserted = new Setting { Name = "upserted", Payload = """{"via": "upsert"}""" };
        var bulked = new Setting { Name = "bulked", Payload = """{"via": "bulk"}""" };
        using (var scope = newScope())
        {
            var upserts = (IUpsertRepository<Setting, Guid>)Repo(scope);
            await upserts.UpsertAsync(upserted);
            upserted.Payload = """{"via": "upsert", "again": true}""";
            await upserts.UpsertAsync(upserted);

            var unitOfWork = (eQuantic.Core.Data.Relational.Repository.RelationalUnitOfWork)
                scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Assert.That(await unitOfWork.BulkInsertAsync(new[] { bulked }), Is.EqualTo(1L));
        }

        using (var scope = newScope())
        {
            Assert.That(SameJson((await Repo(scope).GetAsync(upserted.Id))!.Payload, """{"via": "upsert", "again": true}"""),
                Is.True, "an upsert inserts and then updates its JSON");
            Assert.That(SameJson((await Repo(scope).GetAsync(bulked.Id))!.Payload, """{"via": "bulk"}"""), Is.True,
                "a bulk insert writes JSON");
        }
    }

    public static async Task WhatIsNotJsonIsRefused(Func<IServiceScope> newScope)
    {
        var broken = new Setting { Name = "broken", Payload = "not json" };
        using (var scope = newScope())
        {
            await Repo(scope).AddAsync(broken);
            Assert.That(() => CommitAsync(scope), Throws.Exception, "the store refuses text that is not JSON");
        }

        using (var scope = newScope())
        {
            Assert.That(await Repo(scope).GetAsync(broken.Id), Is.Null, "nothing was written");
        }
    }
}
