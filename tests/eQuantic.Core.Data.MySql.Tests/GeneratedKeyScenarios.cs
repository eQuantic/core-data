using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>A parcel: the store numbers it and stamps it.</summary>
public sealed class Parcel : IEntity<int>
{
    public int Id { get; set; }

    public string Label { get; set; } = "";

    public DateTime ReceivedAt { get; set; }

    public int GetKey() => Id;

    public void SetKey(int key) => Id = key;
}

/// <summary>A key the store generates comes back into the entity it numbered, whichever way the engine hands it back.</summary>
internal static class GeneratedKeyScenarios
{
    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model.Entity<Parcel>(parcel => parcel
            .Table("parcels")
            .Key(x => x.Id, generated: true)
            .Generated(x => x.ReceivedAt, StoreValue.Clock)));

    private static IAsyncRepository<Parcel, int> Parcels(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Parcel, int>>();

    private static Task CommitAsync(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

    private static async Task ExecuteAsync(IServiceScope scope, string sql)
    {
        await using var command = scope.ServiceProvider.GetRequiredService<DbDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateAsync(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        var builder = new MigrationBuilder();
        builder.For<Parcel>(parcel => parcel.EnsureCollection());
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    /// <summary>Several rows of one commit, and a trigger that numbers a row of another table after each.</summary>
    public static async Task EachRowTakesItsOwnKey(Func<IServiceScope> newScope)
    {
        await CreateAsync(newScope);
        using var scope = newScope();
        await ExecuteAsync(scope, "CREATE TABLE parcel_log (id int NOT NULL AUTO_INCREMENT PRIMARY KEY, label varchar(255)) AUTO_INCREMENT = 5000");
        await ExecuteAsync(scope, "CREATE TRIGGER parcels_log AFTER INSERT ON parcels FOR EACH ROW INSERT INTO parcel_log (label) VALUES (NEW.label)");

        var parcels = Enumerable.Range(0, 20).Select(index => new Parcel { Label = $"p{index}" }).ToList();
        foreach (var parcel in parcels)
        {
            await Parcels(scope).AddAsync(parcel);
        }

        await CommitAsync(scope);

        Assert.That(parcels.Select(parcel => parcel.Id), Is.Unique.And.All.InRange(1, 4999));
        Assert.That(parcels.Select(parcel => parcel.ReceivedAt), Is.All.Not.EqualTo(default(DateTime)), "read back beside the key");
        using var reading = newScope();
        Assert.That((await Parcels(reading).GetAllAsync()).ToDictionary(parcel => parcel.Id, parcel => parcel.Label),
            Is.EqualTo(parcels.ToDictionary(parcel => parcel.Id, parcel => parcel.Label)), "each entity has the key of its own row");
    }

    /// <summary>Connections that insert at once: each reads the key its own insert took.</summary>
    public static async Task KeysTakenAtOnceAreNotMixed(Func<IServiceScope> newScope)
    {
        await CreateAsync(newScope);

        var written = await Task.WhenAll(Enumerable.Range(0, 8).Select(async writer =>
        {
            var parcels = new List<Parcel>();
            for (var round = 0; round < 10; round++)
            {
                using var scope = newScope();
                var parcel = new Parcel { Label = $"w{writer}-{round}" };
                await Parcels(scope).AddAsync(parcel);
                await CommitAsync(scope);
                parcels.Add(parcel);
            }

            return parcels;
        }));

        using var reading = newScope();
        Assert.That((await Parcels(reading).GetAllAsync()).ToDictionary(parcel => parcel.Id, parcel => parcel.Label),
            Is.EqualTo(written.SelectMany(parcels => parcels).ToDictionary(parcel => parcel.Id, parcel => parcel.Label)));
    }
}
