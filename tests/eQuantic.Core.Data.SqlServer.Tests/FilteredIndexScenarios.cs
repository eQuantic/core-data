using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>Where a permit is.</summary>
public enum PermitState
{
    Draft,
    Issued,
    Closed,
}

/// <summary>A permit: what it may share with another one depends on where each of them is.</summary>
public sealed class Permit : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>One open per address: neither accepted nor revoked.</summary>
    [Facet(Length = 254, Comparison = TextComparison.Ordinal)]
    public string Address { get; set; } = Guid.NewGuid().ToString();

    public DateTime? AcceptedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>Unique among the permits that have one.</summary>
    [Facet(Length = 64, Comparison = TextComparison.Ordinal)]
    public string? Token { get; set; }

    /// <summary>Unique among the issued ones of two kinds.</summary>
    [Facet(Length = 40)]
    public string Number { get; set; } = Guid.NewGuid().ToString("N");

    public PermitState State { get; set; }

    [Facet(Length = 20, Comparison = TextComparison.Ordinal)]
    public string Kind { get; set; } = "none";

    /// <summary>With the floor, unique among the permits over an amount.</summary>
    [Facet(Length = 40)]
    public string? Site { get; set; }

    public int? Floor { get; set; }

    public decimal Amount { get; set; }

    /// <summary>Unique among the permits whose score is more than a half, as a float has it.</summary>
    [Facet(Length = 40)]
    public string? Badge { get; set; }

    public double Score { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     An index over the rows a filter takes means the same on every relational engine, whether or not it has one of its own:
///     what a unique one refuses, what it lets through, and nothing the drift check would report.
/// </summary>
internal static class FilteredIndexScenarios
{
    private static readonly string[] Numbered = ["it's", "back\\slash"];

    private static readonly double? Half = 0.5;

    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model.Entity<Permit>(permit => permit.Table("permits")));

    private static Task ApplyAsync(IServiceScope scope, Action<ICollectionMigration<Permit>> steps)
    {
        var builder = new MigrationBuilder();
        builder.For(steps);
        return scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    private static Task IndexAsync(IServiceScope scope) => ApplyAsync(scope, permit => permit
        .Index(x => x.Address, options => options.Unique().Named("ux_permits_open").Filtered(x => x.AcceptedAt == null && x.RevokedAt == null))
        .Index(x => x.Token, options => options.Unique().Named("ux_permits_token").Filtered(x => x.Token != null))
        .Index(x => x.Badge, options => options.Unique().Named("ux_permits_badge").Filtered(x => (float)x.Score > Half))
        .Index(x => x.Number, options => options.Unique().Named("ux_permits_number")
            .Filtered(x => x.State == PermitState.Issued && Numbered.Contains(x.Kind)))
        .CompositeIndex(keys => keys.Ascending(x => x.Site).Descending(x => x.Floor),
            options => options.Unique().Named("ux_permits_place").Filtered(x => x.Amount > 1.5m))
        .CompositeIndex(keys => keys.Ascending(x => x.State).Descending(x => x.Amount),
            options => options.Named("ix_permits_drafts").Filtered(x => x.State == PermitState.Draft)));

    private static async Task CreateAsync(IServiceScope scope)
    {
        await ApplyAsync(scope, permit => permit.EnsureCollection());
        await IndexAsync(scope);
    }

    private static IAsyncRepository<Permit, Guid> Permits(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Permit, Guid>>();

    private static Task CommitAsync(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

    private static async Task AddAsync(Func<IServiceScope> newScope, params Permit[] permits)
    {
        using var scope = newScope();
        foreach (var permit in permits)
        {
            await Permits(scope).AddAsync(permit);
        }

        await CommitAsync(scope);
    }

    private static async Task RefusedAsync(Func<IServiceScope> newScope, string index, Permit permit)
    {
        try
        {
            await AddAsync(newScope, permit);
        }
        catch (DuplicateKeyException taken)
        {
            Assert.That(taken.ConstraintName, Is.EqualTo(index));
            return;
        }

        throw new AssertionException($"'{index}' took a second row for a key it holds.");
    }

    public static async Task AUniqueIndexComparesTheRowsItsFilterTakes(Func<IServiceScope> newScope)
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        using (var scope = newScope())
        {
            await CreateAsync(scope);
        }

        // Two of each that the filter leaves out, and one that it takes.
        await AddAsync(newScope,
            new Permit { Address = "a", AcceptedAt = at }, new Permit { Address = "a", RevokedAt = at }, new Permit { Address = "a" },
            new Permit { Token = null }, new Permit { Token = "t" }, new Permit { Token = "T" },
            new Permit { Number = "7", State = PermitState.Draft, Kind = "it's" }, new Permit { Number = "7", State = PermitState.Issued },
            new Permit { Number = "7", State = PermitState.Issued, Kind = "IT'S" }, new Permit { Number = "7", State = PermitState.Issued, Kind = "it's" },
            new Permit { Site = "s", Floor = 1, Amount = 1.5m }, new Permit { Site = "s", Floor = 1, Amount = 1.4m },
            new Permit { Site = "s", Floor = 1, Amount = 1.6m },
            new Permit { Site = "s", Amount = 2 }, new Permit { Site = "s", Amount = 2 }, new Permit { Amount = 2 }, new Permit { Amount = 2 },
            new Permit { Badge = "b", Score = 0.5 }, new Permit { Badge = "b", Score = 0.500000001 }, new Permit { Badge = "b", Score = 0.6 });

        await RefusedAsync(newScope, "ux_permits_open", new Permit { Address = "a" });
        await RefusedAsync(newScope, "ux_permits_token", new Permit { Token = "t" });
        await RefusedAsync(newScope, "ux_permits_number", new Permit { Number = "7", State = PermitState.Issued, Kind = "back\\slash" });
        await RefusedAsync(newScope, "ux_permits_badge", new Permit { Badge = "b", Score = 1e300 });
        await RefusedAsync(newScope, "ux_permits_place", new Permit { Site = "s", Floor = 1, Amount = 3 });
    }

    /// <summary>A row enters the index and leaves it as its members change, not only as it is written.</summary>
    public static async Task ARowThatStopsMatchingTheFilterFreesItsKey(Func<IServiceScope> newScope)
    {
        var first = new Permit { Address = "a" };
        using (var scope = newScope())
        {
            await CreateAsync(scope);
        }

        await AddAsync(newScope, first);
        using (var scope = newScope())
        {
            var stored = (await Permits(scope).GetFilteredAsync(x => x.Id == first.Id)).Single();
            stored.RevokedAt = DateTimeOffset.UtcNow;
            await Permits(scope).ModifyAsync(stored);
            await Permits(scope).AddAsync(new Permit { Address = "a" });
            await CommitAsync(scope);
        }

        using var again = newScope();
        var revoked = (await Permits(again).GetFilteredAsync(x => x.Id == first.Id)).Single();
        revoked.RevokedAt = null;
        await Permits(again).ModifyAsync(revoked);
        Assert.That(() => CommitAsync(again),
            Throws.TypeOf<DuplicateKeyException>().With.Property(nameof(DuplicateKeyException.ConstraintName)).EqualTo("ux_permits_open"));
    }

    /// <summary>Over a table that holds rows already: created when they allow it, and refused when they do not.</summary>
    public static async Task AnIndexIsCreatedOverTheRowsAlreadyThere(Func<IServiceScope> newScope)
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        using (var scope = newScope())
        {
            await ApplyAsync(scope, permit => permit.EnsureCollection());
        }

        await AddAsync(newScope, new Permit { Address = "a", AcceptedAt = at }, new Permit { Address = "a", AcceptedAt = at }, new Permit { Address = "a" });
        using (var scope = newScope())
        {
            await IndexAsync(scope);
        }

        await RefusedAsync(newScope, "ux_permits_open", new Permit { Address = "a" });

        using var refusing = newScope();
        Assert.That(() => ApplyAsync(refusing, permit => permit.Index(x => x.Address,
                options => options.Unique().Named("ux_permits_accepted").Filtered(x => x.AcceptedAt != null))),
            Throws.InstanceOf<System.Data.Common.DbException>());
    }

    /// <summary>What an engine keeps to hold the filter is its own: no read, write or drift check meets it.</summary>
    public static async Task WhatHoldsTheFilterIsNoColumnOfTheModel(Func<IServiceScope> newScope)
    {
        var permit = new Permit { Address = "a", Token = "t", Number = "7", Kind = "it's", State = PermitState.Issued, Amount = 2 };
        using (var scope = newScope())
        {
            await CreateAsync(scope);
        }

        await AddAsync(newScope, permit);
        using (var scope = newScope())
        {
            var source = scope.ServiceProvider.GetRequiredService<IDatabaseSnapshotSource>();
            Assert.That(DriftComparer.Compare(source.Expect(), await source.ObserveAsync()).Findings
                .Where(finding => finding.EntityType == typeof(Permit).FullName), Is.Empty);
        }

        using var reading = newScope();
        var upserts = reading.ServiceProvider.GetRequiredService<IUpsertRepository<Permit, Guid>>();
        await upserts.UpsertAsync(new Permit { Address = "a", Amount = 9 }, x => x.Address, x => new Permit { Amount = 3 },
            conflictFilter: x => x.AcceptedAt == null && x.RevokedAt == null);
        var read = (await Permits(reading).GetAllAsync(new QueryOptions<Permit>())).Single();
        Assert.That((read.Id, read.Token, read.Kind, read.Amount), Is.EqualTo((permit.Id, "t", "it's", 3m)));
    }
    /// <summary>
    ///     A column of the key, and one the filter reads, are restated under the index and it goes on holding. SQL Server
    ///     refuses it, as it refuses any change to a column a filtered index names.
    /// </summary>
    public static async Task AColumnUnderTheIndexIsRestated(Func<IServiceScope> newScope)
    {
        using (var scope = newScope())
        {
            await CreateAsync(scope);
        }

        await AddAsync(newScope, new Permit { Number = "7", State = PermitState.Issued, Kind = "it's" });
        using (var scope = newScope())
        {
            await ApplyAsync(scope, permit => permit.ResizeField(x => x.Number).ResizeField(x => x.Kind));
        }

        await RefusedAsync(newScope, "ux_permits_number", new Permit { Number = "7", State = PermitState.Issued, Kind = "it's" });
        await AddAsync(newScope, new Permit { Number = "7", State = PermitState.Closed, Kind = "it's" });
    }
}
