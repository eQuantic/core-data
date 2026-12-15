using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

public sealed class Patron : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Goes with its patron (cascade).</summary>
public sealed class Loan : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatronId { get; set; }

    public string Title { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Outlives its patron, its reference set to null.</summary>
public sealed class Hold : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? PatronId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>Keeps its patron from being deleted while it exists (no action).</summary>
public sealed class Review : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatronId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A shelf holds at least one book; its open shelves are unique per aisle and capacity.</summary>
public sealed class Shelf : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Aisle { get; set; } = "";

    public int Capacity { get; set; }

    public bool Open { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The gauges' table as a newer model has it.</summary>
public sealed class Gauge : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Label { get; set; } = "";

    public int? Reading { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The same table as an older model had it: the label was the name, and a legacy column was still there.</summary>
public sealed class GaugeBefore : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "";

    public string? Legacy { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

public sealed class GaugeNote : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Text { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The notes' table under its older name.</summary>
public sealed class GaugeDraft : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Text { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A table an older model had, and a newer one dropped.</summary>
public sealed class GaugeArchive : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     Foreign keys and checks declared in the model, a composite index with its options, and evolution steps on a
///     database created from a newer model. The same on every relational engine.
/// </summary>
internal static class ConstraintScenarios
{
    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model
            .Entity<Patron>(_ => { })
            .Entity<Loan>(loan => loan.ForeignKey<Patron>(x => x.PatronId, OnDelete.Cascade))
            .Entity<Hold>(hold => hold.ForeignKey<Patron>(x => x.PatronId, OnDelete.SetNull, "fk_holds_patron"))
            .Entity<Review>(review => review.ForeignKey<Patron>(x => x.PatronId))
            .Entity<Shelf>(shelf => shelf.Check("ck_shelf_capacity", x => x.Capacity >= 1))
            .Entity<Gauge>(gauge => gauge.Table("gauges"))
            .Entity<GaugeBefore>(gauge => gauge.Table("gauges"))
            .Entity<GaugeNote>(note => note.Table("gauge_notes"))
            .Entity<GaugeDraft>(draft => draft.Table("gauge_drafts"))
            .Entity<GaugeArchive>(archive => archive.Table("gauge_archive")));

    private static Task ApplyAsync(IServiceScope scope, Action<IMigrationBuilder> steps)
    {
        var builder = new MigrationBuilder();
        steps(builder);
        return scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);
    }

    private static IAsyncRepository<TEntity, Guid> Repo<TEntity>(IServiceScope scope) where TEntity : class, IEntity<Guid> =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, Guid>>();

    private static IUnitOfWork UnitOfWork(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

    /// <summary>The dependents first: the migration adds the foreign keys once every table exists.</summary>
    private static Task CreateLibraryAsync(IServiceScope scope) => ApplyAsync(scope, migration =>
    {
        migration.For<Loan>(loan => loan.EnsureCollection());
        migration.For<Hold>(hold => hold.EnsureCollection());
        migration.For<Review>(review => review.EnsureCollection());
        migration.For<Patron>(patron => patron.EnsureCollection());
    });

    private static async Task<Dictionary<string, HashSet<string>>> CatalogAsync(IServiceScope scope)
    {
        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = dialect.IntrospectColumnsSql!;
        await using var reader = await command.ExecuteReaderAsync();
        var catalog = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
        {
            var table = reader.GetString(0);
            if (!catalog.TryGetValue(table, out var columns))
            {
                catalog[table] = columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            columns.Add(reader.GetString(1));
        }

        return catalog;
    }

    private static async Task<bool> IndexExistsAsync(IServiceScope scope, string index)
    {
        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = dialect.System switch
        {
            "postgresql" => $"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = current_schema() AND indexname = '{index}'",
            "mssql" => $"SELECT COUNT(*) FROM sys.indexes WHERE name = '{index}'",
            _ => $"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = DATABASE() AND index_name = '{index}'",
        };
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }

    public static async Task ACascadeDeletesTheDependents(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateLibraryAsync(scope);
        var patron = new Patron { Name = "Ada" };
        // Staged dependents first: the flush writes the patron before the loans that reference it.
        await Repo<Loan>(scope).AddAsync(new Loan { PatronId = patron.Id, Title = "Notes" });
        await Repo<Loan>(scope).AddAsync(new Loan { PatronId = patron.Id, Title = "Sketches" });
        await Repo<Patron>(scope).AddAsync(patron);
        await UnitOfWork(scope).CommitAsync();
        Assert.That(await Repo<Loan>(scope).CountAsync(), Is.EqualTo(2));

        await Repo<Patron>(scope).RemoveAsync(patron);
        await UnitOfWork(scope).CommitAsync();

        Assert.That(await Repo<Loan>(scope).CountAsync(), Is.Zero, "the loans went with their patron");
    }

    public static async Task SetNullKeepsTheDependent(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateLibraryAsync(scope);
        var patron = new Patron { Name = "Grace" };
        var hold = new Hold { PatronId = patron.Id };
        await Repo<Patron>(scope).AddAsync(patron);
        await Repo<Hold>(scope).AddAsync(hold);
        await UnitOfWork(scope).CommitAsync();

        await Repo<Patron>(scope).RemoveAsync(patron);
        await UnitOfWork(scope).CommitAsync();

        var kept = await Repo<Hold>(scope).GetAsync(hold.Id);
        Assert.That(kept, Is.Not.Null);
        Assert.That(kept!.PatronId, Is.Null);
    }

    public static async Task ARowThatPointsNowhereIsRefused(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateLibraryAsync(scope);
        await Repo<Loan>(scope).AddAsync(new Loan { PatronId = Guid.NewGuid(), Title = "Orphan" });

        Assert.That(() => UnitOfWork(scope).CommitAsync(), Throws.InstanceOf<DbException>());
    }

    public static async Task AFlushDeletesDependentsBeforeTheirPrincipal(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateLibraryAsync(scope);
        var patron = new Patron { Name = "Linus" };
        var review = new Review { PatronId = patron.Id };
        await Repo<Patron>(scope).AddAsync(patron);
        await Repo<Review>(scope).AddAsync(review);
        await UnitOfWork(scope).CommitAsync();

        // Staged principal first: the review, which keeps its patron from being deleted, goes first.
        await Repo<Patron>(scope).RemoveAsync(patron);
        await Repo<Review>(scope).RemoveAsync(review);
        await UnitOfWork(scope).CommitAsync();

        Assert.That(await Repo<Patron>(scope).CountAsync(), Is.Zero);
        Assert.That(await Repo<Review>(scope).CountAsync(), Is.Zero);
    }

    public static async Task AFlushMovesAReferenceOffARowBeforeDeletingIt(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateLibraryAsync(scope);
        var leaving = new Patron { Name = "Edsger" };
        var staying = new Patron { Name = "Barbara" };
        var review = new Review { PatronId = leaving.Id };
        await Repo<Patron>(scope).AddAsync(leaving);
        await Repo<Patron>(scope).AddAsync(staying);
        await Repo<Review>(scope).AddAsync(review);
        await UnitOfWork(scope).CommitAsync();

        // Staged delete first: the review moves to the other patron before the one it pointed at goes.
        await Repo<Patron>(scope).RemoveAsync(leaving);
        review.PatronId = staying.Id;
        await Repo<Review>(scope).ModifyAsync(review);
        await UnitOfWork(scope).CommitAsync();

        Assert.That((await Repo<Review>(scope).GetAsync(review.Id))!.PatronId, Is.EqualTo(staying.Id));
        Assert.That(await Repo<Patron>(scope).CountAsync(), Is.EqualTo(1));
    }

    public static async Task ACheckRefusesAWriteThatBreaksIt(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await ApplyAsync(scope, migration => migration.For<Shelf>(shelf => shelf.EnsureCollection()));
        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "A", Capacity = 2 });
        await UnitOfWork(scope).CommitAsync();

        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "B", Capacity = 0 });

        Assert.That(() => UnitOfWork(scope).CommitAsync(), Throws.InstanceOf<DbException>());
        Assert.That(await Repo<Shelf>(scope).CountAsync(), Is.EqualTo(1));
    }

    public static async Task ANamedFilteredCompositeIndex(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        var filtered = scope.ServiceProvider.GetRequiredService<SqlDialect>().System is "postgresql" or "mssql";
        await ApplyAsync(scope, migration => migration.For<Shelf>(shelf => shelf.EnsureCollection()));

        if (!filtered)
        {
            Assert.That(() => ApplyAsync(scope, migration => migration.For<Shelf>(shelf => shelf.CompositeIndex(
                    keys => keys.Ascending(x => x.Aisle).Ascending(x => x.Capacity),
                    options => options.Unique().Named("ix_shelf_open").Filtered(x => x.Open == true)))),
                Throws.TypeOf<NotSupportedException>().With.Message.Contain("filtered"));
            await ApplyAsync(scope, migration => migration.For<Shelf>(shelf => shelf.CompositeIndex(
                keys => keys.Ascending(x => x.Aisle).Ascending(x => x.Capacity), options => options.Named("ix_shelf_aisle"))));
            Assert.That(await IndexExistsAsync(scope, "ix_shelf_aisle"), Is.True);
            return;
        }

        await ApplyAsync(scope, migration => migration.For<Shelf>(shelf => shelf.CompositeIndex(
            keys => keys.Ascending(x => x.Aisle).Ascending(x => x.Capacity),
            options => options.Unique().Named("ix_shelf_open").Filtered(x => x.Open == true))));
        Assert.That(await IndexExistsAsync(scope, "ix_shelf_open"), Is.True);

        // Unique among the open shelves only.
        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "C", Capacity = 3, Open = false });
        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "C", Capacity = 3, Open = false });
        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "C", Capacity = 3, Open = true });
        await UnitOfWork(scope).CommitAsync();
        await Repo<Shelf>(scope).AddAsync(new Shelf { Aisle = "C", Capacity = 3, Open = true });
        Assert.That(() => UnitOfWork(scope).CommitAsync(), Throws.TypeOf<DuplicateKeyException>());
    }

    /// <summary>Renames the name to the label, adds the reading, drops the legacy column, renames the drafts, drops the archive.</summary>
    private static Task EvolveAsync(IServiceScope scope) => ApplyAsync(scope, migration =>
    {
        migration.For<Gauge>(gauge => gauge.RenameField("name", "label").AddField(x => x.Reading).DropField("legacy"));
        migration.For<GaugeNote>(note => note.RenameCollection("gauge_drafts", "gauge_notes"));
        migration.For<GaugeArchive>(archive => archive.DropCollection("gauge_archive"));
    });

    private static async Task AssertEvolvedAsync(IServiceScope scope)
    {
        var catalog = await CatalogAsync(scope);
        Assert.That(catalog["gauges"], Is.EquivalentTo(new[] { "id", "label", "reading" }));
        Assert.That(catalog.Keys, Does.Contain("gauge_notes"));
        Assert.That(catalog.Keys, Does.Not.Contain("gauge_drafts").And.Not.Contain("gauge_archive"));
    }

    public static async Task EvolutionStepsHoldOnADatabaseCreatedFromTheNewerModel(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await ApplyAsync(scope, migration =>
        {
            migration.For<Gauge>(gauge => gauge.EnsureCollection());
            migration.For<GaugeNote>(note => note.EnsureCollection());
        });

        await EvolveAsync(scope);

        await AssertEvolvedAsync(scope);
    }

    public static async Task EvolutionStepsStillApplyOnADatabaseCreatedFromTheOlderModel(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await ApplyAsync(scope, migration =>
        {
            migration.For<GaugeBefore>(gauge => gauge.EnsureCollection());
            migration.For<GaugeDraft>(draft => draft.EnsureCollection());
            migration.For<GaugeArchive>(archive => archive.EnsureCollection());
        });

        await EvolveAsync(scope);

        await AssertEvolvedAsync(scope);
    }
}
