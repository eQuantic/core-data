using System.Data.Common;
using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A badge: identifiers another system assigned, a person's name, bytes and a long text.</summary>
public sealed class Badge : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 40, Comparison = TextComparison.Ordinal, Required = true)]
    public string Code { get; set; } = "";

    /// <summary>Compared as the model says, since it says nothing of its own.</summary>
    [Facet(Length = 100)]
    public string Owner { get; set; } = "";

    /// <summary>Unique among the badges that have one.</summary>
    [Facet(Length = 40)]
    public string? Holder { get; set; }

    /// <summary>With the floor, unique among the badges that have both.</summary>
    [Facet(Length = 40)]
    public string? Site { get; set; }

    public int? Floor { get; set; }

    [Facet(Length = 64)]
    public byte[]? Fingerprint { get; set; }

    [Facet(Length = FacetAttribute.Unbounded)]
    public string? Notes { get; set; }

    [Facet(Length = FacetAttribute.Unbounded)]
    public byte[]? Picture { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The badges' table as an older model had it: shorter, and compared as the database compares.</summary>
public sealed class BadgeBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Facet(Length = 20, Required = true)]
    public string Code { get; set; } = "";

    [Facet(Length = 100)]
    public string Owner { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     Text compared as the model declares, sizes over and under what the engine keeps, and unique indexes over members that
///     may be missing. The same on every relational engine, whatever its database compares by default.
/// </summary>
internal static class TextAndSizeScenarios
{
    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model
            .CompareText(TextComparison.CaseSensitive)
            .Entity<Badge>(badge => badge.Table("badges")));

    /// <summary>The older badge mapped to the table the newer one is mapped to, comparing as the database does.</summary>
    internal static void RegisterBefore(IServiceCollection services) =>
        services.AddRelationalModel(model => model
            .Entity<BadgeBefore>(badge => badge.Table("badges"))
            .Entity<Badge>(badge => badge.Table("badges").CompareText(x => x.Owner, TextComparison.CaseSensitive)));

    private static Task ApplyAsync(IServiceScope scope, Action<IMigrationBuilder> steps)
    {
        var builder = new MigrationBuilder();
        steps(builder);
        return scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    private static Task CreateAsync(IServiceScope scope) => ApplyAsync(scope, migration => migration.For<Badge>(badge => badge
        .EnsureCollection()
        .Index(x => x.Code, options => options.Unique().Named("ux_badges_code"))
        .Index(x => x.Holder, options => options.Unique().Named("ux_badges_holder"))
        .Index(x => x.Fingerprint, options => options.Unique().Named("ux_badges_fingerprint"))
        .CompositeIndex(keys => keys.Ascending(x => x.Site).Ascending(x => x.Floor),
            options => options.Unique().Named("ux_badges_place"))));

    private static IAsyncRepository<Badge, Guid> Badges(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Badge, Guid>>();

    private static async Task AddAsync(IServiceScope scope, params Badge[] badges)
    {
        foreach (var badge in badges)
        {
            await Badges(scope).AddAsync(badge);
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
    }

    private static async Task<DuplicateKeyException> RefusedAsync(Func<IServiceScope> newScope, Badge badge)
    {
        using var scope = newScope();
        try
        {
            await AddAsync(scope, badge);
        }
        catch (DuplicateKeyException taken)
        {
            return taken;
        }

        throw new AssertionException("The store took a second row for a key it holds.");
    }

    private static async Task<IReadOnlyList<DriftFinding>> DriftAsync(IServiceScope scope)
    {
        var source = scope.ServiceProvider.GetRequiredService<IDatabaseSnapshotSource>();
        return DriftComparer.Compare(source.Expect(), await source.ObserveAsync()).Findings
            .Where(finding => finding.EntityType == typeof(Badge).FullName).ToList();
    }

    public static async Task TextThatDiffersByCaseOrAccentIsTwoTexts(Func<IServiceScope> newScope)
    {
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            await AddAsync(scope,
                new Badge { Code = "resume", Owner = "ana", Holder = "h-a" },
                new Badge { Code = "RESUME", Owner = "Ana", Holder = "H-A" },
                new Badge { Code = "résumé", Owner = "aná", Holder = "h-á" });
        }

        using var reading = newScope();
        var badges = Badges(reading);
        foreach (var code in new[] { "resume", "RESUME", "résumé" })
        {
            Assert.That((await badges.GetFilteredAsync(x => x.Code == code)).Select(badge => badge.Code), Is.EqualTo(new[] { code }));
        }

        var wanted = new[] { "Ana", "nobody" };
        Assert.That((await badges.GetFilteredAsync(x => x.Owner == "ana")).Single().Code, Is.EqualTo("resume"));
        Assert.That((await badges.GetFilteredAsync(x => wanted.Contains(x.Owner))).Single().Code, Is.EqualTo("RESUME"));
        Assert.That((await badges.GetFilteredAsync(x => x.Code != "resume")).Count(), Is.EqualTo(2));
        Assert.That((await badges.GetFilteredAsync(x => x.Code.Contains("SUM"))).Single().Code, Is.EqualTo("RESUME"));
        Assert.That((await badges.GetFilteredAsync(x => x.Owner.StartsWith("A"))).Single().Code, Is.EqualTo("RESUME"));

        // Asked to ignore case, it still does, over a column that keeps it.
        Assert.That((await badges.GetFilteredAsync(x => x.Code.Equals("Resume", StringComparison.OrdinalIgnoreCase))).Count(), Is.EqualTo(2));
        Assert.That((await badges.GetFilteredAsync(x => x.Owner.Contains("AN", StringComparison.OrdinalIgnoreCase))).Count(), Is.EqualTo(3));

        Assert.That((await RefusedAsync(newScope, new Badge { Code = "resume" })).ConstraintName, Is.EqualTo("ux_badges_code"));
        Assert.That((await RefusedAsync(newScope, new Badge { Code = "other", Holder = "H-A" })).ConstraintName, Is.EqualTo("ux_badges_holder"));
    }

    /// <summary>
    ///     Texts that look the same and are not: an invisible character inside, an accent apart from its letter, a full-width
    ///     letter. Only <see cref="TextComparison.Ordinal" /> promises it, which is why what identifies something takes it.
    /// </summary>
    public static async Task TextThatOnlyLooksTheSameIsAnotherText(Func<IServiceScope> newScope)
    {
        string[] codes = ["caf\u00e9", "cafe\u0301", "caf\u200b\u00e9", "ca\u00adf\u00e9", "\uff43af\u00e9", "caf\u0001\u00e9"];
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            await AddAsync(scope, codes.Select(code => new Badge { Code = code, Owner = "o" }).ToArray());
        }

        using var reading = newScope();
        foreach (var code in codes)
        {
            Assert.That((await Badges(reading).GetFilteredAsync(x => x.Code == code)).Select(badge => badge.Code), Is.EqualTo(new[] { code }));
        }
    }

    /// <summary>Where the engine sorts by the collation the declaration gives; PostgreSQL sorts by its database's.</summary>
    public static async Task TextSortsAsItsComparisonSays(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        await AddAsync(scope,
            new Badge { Code = "cherry", Owner = "cherry" },
            new Badge { Code = "Banana", Owner = "Banana" },
            new Badge { Code = "apple", Owner = "apple" });

        using var reading = newScope();
        Assert.That((await Badges(reading).GetAllAsync(new QueryOptions<Badge>().OrderBy(x => x.Owner))).Select(badge => badge.Owner),
            Is.EqualTo(new[] { "apple", "Banana", "cherry" }), "as a person reads it");
        Assert.That((await Badges(reading).GetAllAsync(new QueryOptions<Badge>().OrderBy(x => x.Code))).Select(badge => badge.Code),
            Is.EqualTo(new[] { "Banana", "apple", "cherry" }), "by code point");
    }

    public static async Task AnUpsertFindsTheTextItWasGiven(Func<IServiceScope> newScope)
    {
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            await AddAsync(scope, new Badge { Code = "abc", Owner = "first", Holder = "h" });
        }

        using (var scope = newScope())
        {
            var upserts = scope.ServiceProvider.GetRequiredService<IUpsertRepository<Badge, Guid>>();
            await upserts.UpsertAsync(new Badge { Code = "ABC", Owner = "second" }, x => x.Code, x => new Badge { Owner = "changed" });
            await upserts.UpsertAsync(new Badge { Code = "abc", Owner = "third" }, x => x.Code, x => new Badge { Owner = "changed" });
            await upserts.UpsertAsync(new Badge { Code = "k", Owner = "fourth", Holder = "H" }, x => x.Holder, x => new Badge { Owner = "taken" });
            await upserts.UpsertAsync(new Badge { Code = "l", Owner = "fifth", Holder = "H" }, x => x.Holder, x => new Badge { Owner = "taken" });
        }

        using var reading = newScope();
        Assert.That((await Badges(reading).GetAllAsync()).Select(badge => $"{badge.Code}:{badge.Owner}"),
            Is.EquivalentTo(new[] { "abc:changed", "ABC:second", "k:taken" }));
    }

    public static async Task AUniqueIndexKeepsMissingValuesApart(Func<IServiceScope> newScope)
    {
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            await AddAsync(scope,
                new Badge { Code = "a", Holder = "h", Site = "s", Floor = 1, Fingerprint = [1, 2] },
                new Badge { Code = "b" },
                new Badge { Code = "c" },
                new Badge { Code = "d", Site = "s" },
                new Badge { Code = "e", Site = "s" },
                new Badge { Code = "f", Floor = 1 },
                new Badge { Code = "g", Floor = 1 });
        }

        Assert.That((await RefusedAsync(newScope, new Badge { Code = "x", Holder = "h" })).ConstraintName, Is.EqualTo("ux_badges_holder"));
        Assert.That((await RefusedAsync(newScope, new Badge { Code = "y", Site = "s", Floor = 1 })).ConstraintName, Is.EqualTo("ux_badges_place"));
        Assert.That((await RefusedAsync(newScope, new Badge { Code = "z", Fingerprint = [1, 2] })).ConstraintName,
            Is.EqualTo("ux_badges_fingerprint"));
    }

    public static async Task SizesTheEngineCannotKeepAreItsUnboundedTypes(Func<IServiceScope> newScope)
    {
        var notes = new string('é', 100_000);
        var picture = Enumerable.Range(0, 100_000).Select(index => (byte)index).ToArray();
        byte[] fingerprint = [.. Enumerable.Range(0, 64).Select(index => (byte)(255 - index))];
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            await AddAsync(scope, new Badge { Code = "a", Notes = notes, Picture = picture, Fingerprint = fingerprint });
        }

        using var reading = newScope();
        var read = (await Badges(reading).GetFilteredAsync(x => x.Fingerprint == fingerprint)).Single();
        Assert.That(read.Notes, Is.EqualTo(notes));
        Assert.That(read.Picture, Is.EqualTo(picture));
        Assert.That(read.Fingerprint, Is.EqualTo(fingerprint));
    }

    public static async Task TheDriftCheckKnowsWhatTheMigrationsCreate(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);

        Assert.That(await DriftAsync(scope), Is.Empty);
    }

    /// <summary>
    ///     An older table brought to the model: the column is resized and compared as the model now says, it stays
    ///     <c>NOT NULL</c>, and the drift check, which had found the difference, is silent.
    /// </summary>
    public static async Task AResizedColumnTakesItsComparisonAndStaysRequired(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await ApplyAsync(scope, migration => migration.For<BadgeBefore>(badge => badge.EnsureCollection()));
        var before = await DriftAsync(scope);
        Assert.That(before.Where(finding => finding.Field == "code").Select(finding => finding.Kind), Is.EqualTo(new[] { DriftKind.TypeDiffers }));
        Assert.That(before.Any(finding => finding.Field == "owner"), Is.EqualTo(dialect.Collation(TextComparison.CaseSensitive) is not null),
            "a column of the size declared and compared another way is a difference, where the engine has one to give");

        await ApplyAsync(scope, migration => migration.For<Badge>(badge => badge
            .ResizeField(x => x.Code)
            .ResizeField(x => x.Owner)
            .AddField(x => x.Holder).AddField(x => x.Site).AddField(x => x.Floor)
            .AddField(x => x.Fingerprint).AddField(x => x.Notes).AddField(x => x.Picture)));

        Assert.That(await DriftAsync(scope), Is.Empty, "the code is still NOT NULL, and both compare as declared");
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {dialect.Quote("badges")} SET {dialect.Quote("code")} = NULL";
        await AddAsync(scope, new Badge { Code = "a" });
        Assert.That(async () => await command.ExecuteNonQueryAsync(), Throws.InstanceOf<DbException>());
    }

    /// <summary>What an account that may only read asks before the first migration ran.</summary>
    public static async Task AnEmptyDatabaseHasNoAppliedMigration(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        var history = scope.ServiceProvider.GetRequiredService<IMigrationHistory>();

        Assert.That(await history.GetAppliedIdsAsync(), Is.Empty);

        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {dialect.Quote("_migrations")}";
        Assert.That(async () => await command.ExecuteScalarAsync(), Throws.InstanceOf<DbException>(), "reading it created nothing");
    }
}
