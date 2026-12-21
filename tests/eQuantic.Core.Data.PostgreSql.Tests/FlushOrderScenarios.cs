using System.Data.Common;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>A page: one per slug, and it may sit under another page.</summary>
public sealed class WikiPage : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Slug { get; set; } = "";

    public Guid? ParentId { get; set; }

    public bool Archived { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A note on a page.</summary>
public sealed class WikiNote : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid WikiPageId { get; set; }

    public string Text { get; set; } = "";

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A reply to a note.</summary>
public sealed class WikiReply : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid WikiNoteId { get; set; }

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>An invitation: one open per address, where the engine has filtered indexes.</summary>
public sealed class Invite : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Address { get; set; } = "";

    public bool Open { get; set; } = true;

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>
///     A commit writes an insert after the updates and deletes that can free the unique value it takes, and never before a
///     row it needs or after one that needs it. The database has foreign keys the model does not declare, as one another
///     tool created does. The same on every relational engine.
/// </summary>
internal static class FlushOrderScenarios
{
    internal static void Register(IServiceCollection services) =>
        services.AddRelationalModel(model => model
            .Entity<WikiPage>(page => page.Table("wiki_pages"))
            .Entity<WikiNote>(note => note.Table("wiki_notes"))
            .Entity<WikiReply>(reply => reply.Table("wiki_replies"))
            .Entity<Invite>(invite => invite.Table("invites")));

    private static IAsyncRepository<TEntity, Guid> Repo<TEntity>(IServiceScope scope) where TEntity : class, IEntity<Guid> =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, Guid>>();

    private static Task CommitAsync(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

    private static SqlDialect Dialect(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<SqlDialect>();

    private static async Task CreateAsync(IServiceScope scope)
    {
        var filtered = Dialect(scope).System is "postgresql" or "mssql";
        var builder = new MigrationBuilder();
        builder.For<WikiPage>(page => page.EnsureCollection().Index(x => x.Slug, options => options.Unique().Named("ux_wiki_pages_slug")));
        builder.For<WikiNote>(note => note.EnsureCollection());
        builder.For<WikiReply>(reply => reply.EnsureCollection());
        builder.For<Invite>(invite =>
        {
            invite.EnsureCollection();
            if (filtered)
            {
                invite.Index(x => x.Address, options => options.Unique().Named("ux_invites_open").Filtered(x => x.Open == true));
            }
        });
        await scope.ServiceProvider.GetRequiredService<IMigrationExecutor>().ApplyAsync(builder.Operations);

        // The foreign keys the model says nothing of.
        await using var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync();
        foreach (var (table, column, principal) in new[]
                 {
                     ("wiki_pages", "parent_id", "wiki_pages"), ("wiki_notes", "wiki_page_id", "wiki_pages"), ("wiki_replies", "wiki_note_id", "wiki_notes"),
                 })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Dialect(scope).AddForeignKeySql(Dialect(scope).Quote(table), Dialect(scope).Quote($"fk_{table}"),
                Dialect(scope).Quote(column), Dialect(scope).Quote(principal), Dialect(scope).Quote("id"), OnDelete.NoAction);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<WikiPage> StoredPageAsync(IServiceScope scope, string slug, Guid? parentId = null)
    {
        var page = new WikiPage { Slug = slug, ParentId = parentId };
        await Repo<WikiPage>(scope).AddAsync(page);
        await CommitAsync(scope);
        return page;
    }

    private static async Task<Dictionary<Guid, string>> SlugsAsync(IServiceScope scope) =>
        (await Repo<WikiPage>(scope).GetAllAsync(new QueryOptions<WikiPage>())).ToDictionary(page => page.Id, page => page.Slug);

    public static async Task AnInsertWaitsForTheUpdateThatFreesItsValue(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var old = await StoredPageAsync(scope, "home");

        var replacement = new WikiPage { Slug = "home" };
        await Repo<WikiPage>(scope).AddAsync(replacement);
        old.Slug = "home-2025";
        await Repo<WikiPage>(scope).ModifyAsync(old);
        await CommitAsync(scope);

        Assert.That(await SlugsAsync(scope), Is.EquivalentTo(new Dictionary<Guid, string> { [old.Id] = "home-2025", [replacement.Id] = "home" }));
    }

    public static async Task AnInsertWaitsForTheDeleteThatFreesItsValue(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var old = await StoredPageAsync(scope, "home");

        var replacement = new WikiPage { Slug = "home" };
        await Repo<WikiPage>(scope).AddAsync(replacement);
        await Repo<WikiPage>(scope).RemoveAsync(old);
        await CommitAsync(scope);

        Assert.That(await SlugsAsync(scope), Is.EquivalentTo(new Dictionary<Guid, string> { [replacement.Id] = "home" }));
    }

    public static async Task AFilteredValueIsFreedBeforeItIsTaken(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var open = new Invite { Address = "ada@example.com" };
        await Repo<Invite>(scope).AddAsync(open);
        await CommitAsync(scope);

        await Repo<Invite>(scope).AddAsync(new Invite { Address = "ada@example.com" });
        open.Open = false;
        await Repo<Invite>(scope).ModifyAsync(open);
        await CommitAsync(scope);

        var invites = await Repo<Invite>(scope).GetAllAsync(new QueryOptions<Invite>());
        Assert.That(invites.Select(invite => invite.Open), Is.EquivalentTo(new[] { true, false }));
    }

    public static async Task TheRowsThatReferenceAWaitingInsertWaitWithIt(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var old = await StoredPageAsync(scope, "home");

        // The new page, a note on it and a reply to that note, and only then the update that frees the slug.
        var replacement = new WikiPage { Slug = "home" };
        var note = new WikiNote { WikiPageId = replacement.Id, Text = "first" };
        await Repo<WikiPage>(scope).AddAsync(replacement);
        await Repo<WikiNote>(scope).AddAsync(note);
        await Repo<WikiReply>(scope).AddAsync(new WikiReply { WikiNoteId = note.Id });
        old.Slug = "home-2025";
        await Repo<WikiPage>(scope).ModifyAsync(old);
        await CommitAsync(scope);

        Assert.That((await SlugsAsync(scope))[replacement.Id], Is.EqualTo("home"));
        Assert.That(await Repo<WikiReply>(scope).CountAsync(), Is.EqualTo(1));
    }

    public static async Task AnUpdateThatNeedsTheNewRowRunsAfterIt(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var child = await StoredPageAsync(scope, "child");
        var renamed = await StoredPageAsync(scope, "section");

        // The child moves under the new page: the new page first, though the update is of the same table.
        var parent = new WikiPage { Slug = "parent" };
        var section = new WikiPage { Slug = "section" };
        await Repo<WikiPage>(scope).AddAsync(parent);
        await Repo<WikiPage>(scope).AddAsync(section);
        child.ParentId = parent.Id;
        await Repo<WikiPage>(scope).ModifyAsync(child);
        renamed.Slug = "section-2025";
        await Repo<WikiPage>(scope).ModifyAsync(renamed);
        await CommitAsync(scope);

        Assert.That((await Repo<WikiPage>(scope).GetAsync(child.Id))!.ParentId, Is.EqualTo(parent.Id));
        Assert.That((await SlugsAsync(scope))[section.Id], Is.EqualTo("section"), "the other insert still waited for the slug it takes");
    }

    public static async Task ARowIsReplacedAndTheOldOneDeleted(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        var old = await StoredPageAsync(scope, "old");
        var note = new WikiNote { WikiPageId = old.Id, Text = "moves" };
        await Repo<WikiNote>(scope).AddAsync(note);
        await CommitAsync(scope);

        // The note moves off the old page before the old page goes, and onto a new page that has to be there already: the
        // staged order is the only one the database takes, and nothing in the model says so.
        var replacement = new WikiPage { Slug = "new" };
        await Repo<WikiPage>(scope).AddAsync(replacement);
        note.WikiPageId = replacement.Id;
        await Repo<WikiNote>(scope).ModifyAsync(note);
        await Repo<WikiPage>(scope).RemoveAsync(old);
        await CommitAsync(scope);

        Assert.That(await SlugsAsync(scope), Is.EquivalentTo(new Dictionary<Guid, string> { [replacement.Id] = "new" }));
        Assert.That((await Repo<WikiNote>(scope).GetAsync(note.Id))!.WikiPageId, Is.EqualTo(replacement.Id));
    }

    public static async Task ARowAddedAndThenModifiedInOneCommit(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);

        var page = new WikiPage { Slug = "draft" };
        await Repo<WikiPage>(scope).AddAsync(page);
        // Another instance: were the update sent first, it would find no row, and the insert would leave the draft.
        await Repo<WikiPage>(scope).ModifyAsync(new WikiPage { Id = page.Id, Slug = "published" });
        var gone = new WikiPage { Slug = "gone" };
        await Repo<WikiPage>(scope).AddAsync(gone);
        await Repo<WikiPage>(scope).RemoveAsync(gone);
        await CommitAsync(scope);

        Assert.That(await SlugsAsync(scope), Is.EquivalentTo(new Dictionary<Guid, string> { [page.Id] = "published" }));
    }

    public static async Task TwoRowsThatExchangeAValueAreRefused(Func<IServiceScope> newScope)
    {
        Guid first, second;
        using (var scope = newScope())
        {
            await CreateAsync(scope);
            var one = await StoredPageAsync(scope, "one");
            var two = await StoredPageAsync(scope, "two");
            (first, second) = (one.Id, two.Id);
            (one.Slug, two.Slug) = (two.Slug, one.Slug);
            await Repo<WikiPage>(scope).ModifyAsync(one);
            await Repo<WikiPage>(scope).ModifyAsync(two);

            var refusal = Assert.ThrowsAsync<DuplicateKeyException>(() => CommitAsync(scope))!;
            Assert.That(refusal.ConstraintName, Is.EqualTo("ux_wiki_pages_slug"));
            Assert.That(refusal.Message, Does.Contain("Two rows cannot exchange a unique value in one commit"));
            Assert.That(refusal.InnerException, Is.InstanceOf<DbException>());
        }

        using (var scope = newScope())
        {
            Assert.That(await SlugsAsync(scope), Is.EquivalentTo(new Dictionary<Guid, string> { [first] = "one", [second] = "two" }));
        }
    }

    public static async Task ATakenValueNothingFreesIsRefusedPlainly(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        await CreateAsync(scope);
        await StoredPageAsync(scope, "home");

        await Repo<WikiPage>(scope).AddAsync(new WikiPage { Slug = "home" });

        var refusal = Assert.ThrowsAsync<DuplicateKeyException>(() => CommitAsync(scope))!;
        Assert.That(refusal.Message, Does.Not.Contain("exchange"), "one insert has no order to speak of");
    }
}
