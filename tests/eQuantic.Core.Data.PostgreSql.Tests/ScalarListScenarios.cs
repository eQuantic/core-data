using System.Data.Common;
using eQuantic.Core.Data.Evolution;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Relational;
using eQuantic.Core.Data.Relational.Extensions;
using eQuantic.Core.Data.Relational.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.PostgreSql.Tests;

/// <summary>An enum stored as its labels.</summary>
[EnumType]
public enum MailingTone
{
    [StoredAs("very-calm")]
    Calm,

    Loud,
}

/// <summary>An enum stored as its number.</summary>
public enum MailingDay
{
    Monday = 1,
    Friday = 5,
}

/// <summary>A row with a list of every scalar.</summary>
public sealed class Mailing : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The scenario the row belongs to: a fixture may share its database.</summary>
    public string Scenario { get; set; } = "";

    public string Name { get; set; } = "";

    public List<string>? Tags { get; set; }

    public string[] EventTypes { get; set; } = [];

    public List<int> Codes { get; set; } = [];

    public long[] Numbers { get; set; } = [];

    public decimal[] Rates { get; set; } = [];

    public double[] Weights { get; set; } = [];

    public bool[] Flags { get; set; } = [];

    public IReadOnlyList<Guid> Owners { get; set; } = [];

    public float[] Ratios { get; set; } = [];

    public short[] Ranks { get; set; } = [];

    public List<byte> Levels { get; set; } = [];

    public MailingTone[] Tones { get; set; } = [];

    public List<MailingDay> Days { get; set; } = [];

    public DateTime[] Moments { get; set; } = [];

    public List<DateTimeOffset> Instants { get; set; } = [];

    public TimeSpan[] Spans { get; set; } = [];

    public byte[][] Blobs { get; set; } = [];

    public int?[] Gaps { get; set; } = [];

    public HashSet<string> Marks { get; set; } = [];

    public System.Collections.Generic.ISet<MailingDay> Rests { get; set; } = new HashSet<MailingDay>();

    public HashSet<MailingTone> Moods { get; set; } = [];

    /// <summary>Stored as the member's own converter writes it.</summary>
    public List<string> Joined { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>A type raw SQL reads into.</summary>
public sealed class MailingRow
{
    public string Name { get; set; } = "";

    public List<string>? Tags { get; set; }

    public int[] Codes { get; set; } = [];

    public MailingTone[] Tones { get; set; } = [];
}

/// <summary>A row whose list is required and has a default.</summary>
public sealed class PresetMailing : IEntity<Guid>
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public List<string> Tags { get; set; } = [];

    public HashSet<string> Marks { get; set; } = [];

    public Guid GetKey() => Id;

    public void SetKey(Guid key) => Id = key;
}

/// <summary>The mailings' table, the same on every engine.</summary>
internal static class ScalarListSchema
{
    public static RelationalModelBuilder Configure(RelationalModelBuilder builder) => builder
        .Entity<Mailing>(mailing => mailing
            .Converts<List<string>, string>(x => x.Joined, list => string.Join(';', list), text => text.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList()));

    public static void Migrate(IMigrationBuilder migration) => migration.For<Mailing>(mailing => mailing.EnsureCollection());
}

/// <summary>
///     A list of scalars is written, read back and searched the same on every relational engine: an array column on
///     PostgreSQL, a JSON array on SQL Server, MySQL and MariaDB.
/// </summary>
internal static class ScalarListScenarios
{
    // What JSON escapes, what LIKE reads as wildcards, an accent, a character beyond the basic plane and a trailing space.
    private static readonly string[] Awkward = ["vip", "olá \"x\"", @"back\slash", "v%", "a,b", "line\nbreak", "😀", "trail ", "", "<&'>"];

    private static IAsyncRepository<Mailing, Guid> Repo(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IAsyncRepository<Mailing, Guid>>();

    private static Task CommitAsync(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

    private static async Task StoreAsync(Func<IServiceScope> newScope, params Mailing[] mailings)
    {
        using var scope = newScope();
        foreach (var mailing in mailings)
        {
            await Repo(scope).AddAsync(mailing);
        }

        await CommitAsync(scope);
    }

    private static Mailing Filled(string scenario) => new()
    {
        Scenario = scenario,
        Name = "filled",
        Tags = [.. Awkward],
        EventTypes = ["user.created", "*"],
        Codes = [3, 1, 2, 1],
        // The second is one more than a double can tell from the first.
        Numbers = [9007199254740992, 9007199254740993, long.MinValue, long.MaxValue],
        // More digits than a double keeps.
        Rates = [1.5m, -0.01m, 1234567890.123456789012m, 0m],
        Weights = [0.1, 1e20, -2.5, 3],
        Flags = [true, false],
        Ratios = [0.1f, 1e20f, -2.5f],
        Ranks = [short.MinValue, 7],
        Levels = [0, 255],
        Owners = [Guid.Parse("0197C0DE-0000-7000-8000-00000000000A"), Guid.NewGuid()],
        Tones = [MailingTone.Loud, MailingTone.Calm],
        Days = [MailingDay.Friday, MailingDay.Monday],
        // One of each kind: a store takes the instant, wherever the process runs.
        Moments = [new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234560), new DateTime(2026, 7, 4, 5, 6, 7, DateTimeKind.Utc).ToLocalTime()],
        Instants = [new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(-3))],
        Spans = [TimeSpan.FromMinutes(90), new TimeSpan(1, 2, 3, 4)],
        Blobs = [[1, 2, 255], []],
        Gaps = [1, null, 3],
        Marks = ["one", "two"],
        Rests = new HashSet<MailingDay> { MailingDay.Friday },
        Moods = [MailingTone.Calm],
        Joined = ["one", "two"],
    };

    private static void AssertSame(Mailing read, Mailing written)
    {
        Assert.Multiple(() =>
        {
            Assert.That(read.Tags, Is.EqualTo(written.Tags));
            Assert.That(read.EventTypes, Is.EqualTo(written.EventTypes));
            Assert.That(read.Codes, Is.EqualTo(written.Codes));
            Assert.That(read.Numbers, Is.EqualTo(written.Numbers));
            Assert.That(read.Rates, Is.EqualTo(written.Rates));
            Assert.That(read.Weights, Is.EqualTo(written.Weights));
            Assert.That(read.Flags, Is.EqualTo(written.Flags));
            Assert.That(read.Ratios, Is.EqualTo(written.Ratios));
            Assert.That(read.Ranks, Is.EqualTo(written.Ranks));
            Assert.That(read.Levels, Is.EqualTo(written.Levels));
            Assert.That(read.Owners, Is.EqualTo(written.Owners));
            Assert.That(read.Tones, Is.EqualTo(written.Tones));
            Assert.That(read.Days, Is.EqualTo(written.Days));
            Assert.That(read.Moments, Is.EqualTo(written.Moments.Select(moment => moment.ToUniversalTime())), "the same instants");
            Assert.That(read.Moments.Select(moment => moment.Kind), Is.All.EqualTo(DateTimeKind.Utc));
            Assert.That(read.Instants, Is.EqualTo(written.Instants), "the same instants");
            Assert.That(read.Spans, Is.EqualTo(written.Spans));
            Assert.That(read.Blobs, Is.EqualTo(written.Blobs));
            Assert.That(read.Gaps, Is.EqualTo(written.Gaps));
            Assert.That(read.Marks, Is.EquivalentTo(written.Marks));
            Assert.That(read.Rests, Is.EquivalentTo(written.Rests));
            Assert.That(read.Moods, Is.EquivalentTo(written.Moods));
            Assert.That(read.Joined, Is.EqualTo(written.Joined));
        });
    }

    public static async Task EveryScalarRoundTrips(Func<IServiceScope> newScope)
    {
        var written = Filled(nameof(EveryScalarRoundTrips));
        await StoreAsync(newScope, written);

        using (var scope = newScope())
        {
            var read = (await Repo(scope).GetAsync(written.Id))!;
            AssertSame(read, written);
            AssertSame((await Repo(scope).GetFilteredAsync(x => x.Scenario == nameof(EveryScalarRoundTrips))).Single(), written);

            read.Tags!.Add("added");
            read.EventTypes = [];
            await Repo(scope).ModifyAsync(read);
            await CommitAsync(scope);
        }

        using (var scope = newScope())
        {
            var modified = (await Repo(scope).GetAsync(written.Id))!;
            Assert.That(modified.Tags, Is.EqualTo(Awkward.Append("added")), "a modified entity writes its list");
            Assert.That(modified.EventTypes, Is.Empty);
        }
    }

    public static async Task NullStaysNullAndEmptyStaysEmpty(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(NullStaysNullAndEmptyStaysEmpty);
        var none = new Mailing { Scenario = scenario, Name = "none", Tags = null };
        var empty = new Mailing { Scenario = scenario, Name = "empty", Tags = [] };
        await StoreAsync(newScope, none, empty);

        using var scope = newScope();
        Assert.That((await Repo(scope).GetAsync(none.Id))!.Tags, Is.Null);
        Assert.That((await Repo(scope).GetAsync(empty.Id))!.Tags, Is.Not.Null.And.Empty);
        Assert.That((await Repo(scope).GetFilteredAsync(x => x.Scenario == scenario && x.Tags == null)).Single().Name, Is.EqualTo("none"));
        Assert.That((await Repo(scope).GetFilteredAsync(x => x.Scenario == scenario && x.Tags != null)).Single().Name, Is.EqualTo("empty"));
    }

    public static async Task ASetBasedUpdateReplacesTheList(Func<IServiceScope> newScope)
    {
        var mailing = Filled(nameof(ASetBasedUpdateReplacesTheList));
        await StoreAsync(newScope, mailing);

        var tags = new List<string> { "new \"list\"", @"c:\temp" };
        using (var scope = newScope())
        {
            var matched = await Repo(scope).UpdateManyAsync(x => x.Id == mailing.Id,
                x => new Mailing { Tags = tags, EventTypes = new[] { "only" }, Tones = new[] { MailingTone.Calm } });
            Assert.That(matched, Is.EqualTo(1L));
        }

        using (var scope = newScope())
        {
            var read = (await Repo(scope).GetAsync(mailing.Id))!;
            Assert.That(read.Tags, Is.EqualTo(tags));
            Assert.That(read.EventTypes, Is.EqualTo(new[] { "only" }));
            Assert.That(read.Tones, Is.EqualTo(new[] { MailingTone.Calm }));

            await Repo(scope).UpdateManyAsync(x => x.Id == mailing.Id, x => new Mailing { Tags = null });
        }

        using (var scope = newScope())
        {
            Assert.That((await Repo(scope).GetAsync(mailing.Id))!.Tags, Is.Null);
        }
    }

    public static async Task AddingToAJsonListInASetBasedUpdateIsRefused(Func<IServiceScope> newScope)
    {
        var mailing = Filled(nameof(AddingToAJsonListInASetBasedUpdateIsRefused));
        await StoreAsync(newScope, mailing);

        using var scope = newScope();
        Assert.That(() => Repo(scope).UpdateManyAsync(x => x.Id == mailing.Id, x => new Mailing { Name = "changed", Tags = x.Tags!.Append("vip").ToList() }),
            Throws.TypeOf<NotSupportedException>());
        var read = (await Repo(scope).GetAsync(mailing.Id))!;
        Assert.That(read.Name, Is.EqualTo("filled"));
        Assert.That(read.Tags, Is.EqualTo(mailing.Tags));
    }

    public static async Task AnUpsertAndABulkInsertWriteLists(Func<IServiceScope> newScope)
    {
        var upserted = Filled(nameof(AnUpsertAndABulkInsertWriteLists));
        var bulked = Filled(nameof(AnUpsertAndABulkInsertWriteLists));
        var bare = new Mailing { Scenario = nameof(AnUpsertAndABulkInsertWriteLists), Tags = null };
        using (var scope = newScope())
        {
            var upserts = (IUpsertRepository<Mailing, Guid>)Repo(scope);
            await upserts.UpsertAsync(upserted);
            upserted.Tags = ["again"];
            await upserts.UpsertAsync(upserted);

            var unitOfWork = (RelationalUnitOfWork)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            Assert.That(await unitOfWork.BulkInsertAsync(new[] { bulked, bare }), Is.EqualTo(2L));
        }

        using (var scope = newScope())
        {
            AssertSame((await Repo(scope).GetAsync(upserted.Id))!, upserted);
            AssertSame((await Repo(scope).GetAsync(bulked.Id))!, bulked);
            Assert.That((await Repo(scope).GetAsync(bare.Id))!.Tags, Is.Null);
        }
    }

    public static async Task AProjectionAndRawSqlReadLists(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(AProjectionAndRawSqlReadLists);
        var mailing = Filled(scenario);
        await StoreAsync(newScope, mailing);

        using var scope = newScope();
        var projected = (await Repo(scope).GetMappedAsync(x => new { x.Name, x.Tags, x.Codes, x.Tones },
            new QueryOptions<Mailing>().Where(x => x.Scenario == scenario))).Single();
        Assert.That(projected.Tags, Is.EqualTo(mailing.Tags));
        Assert.That(projected.Codes, Is.EqualTo(mailing.Codes));
        Assert.That(projected.Tones, Is.EqualTo(mailing.Tones));

        var unitOfWork = (RelationalUnitOfWork)scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var row = (await unitOfWork.QueryAsync<MailingRow>("SELECT name, tags, codes, tones FROM mailing WHERE id = @p0", [mailing.Id])).Single();
        Assert.That(row.Tags, Is.EqualTo(mailing.Tags));
        Assert.That(row.Codes, Is.EqualTo(mailing.Codes));
        Assert.That(row.Tones, Is.EqualTo(mailing.Tones));
    }

    /// <summary>The names of the scenario's rows a predicate matches in the database, in order.</summary>
    private static async Task<string[]> NamesAsync(Func<IServiceScope> newScope, string scenario,
        System.Linq.Expressions.Expression<Func<Mailing, bool>> predicate)
    {
        // No opt-in to client evaluation: a predicate the store cannot take throws instead of being tested here.
        using var scope = newScope();
        var found = await Repo(scope).GetFilteredAsync(predicate);
        return found.Where(x => x.Scenario == scenario).Select(x => x.Name).Order(StringComparer.Ordinal).ToArray();
    }

    public static async Task AnArrayMemberTakesContains(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(AnArrayMemberTakesContains);
        await StoreAsync(newScope,
            new Mailing { Scenario = scenario, Name = "all", EventTypes = ["*"] },
            new Mailing { Scenario = scenario, Name = "created", EventTypes = ["user.updated", "user.created"] },
            new Mailing { Scenario = scenario, Name = "deleted", EventTypes = ["user.deleted"] });

        // Compiled as C# 14: both calls bind to MemoryExtensions.Contains over a span of the array.
        var type = "user.created";
        Assert.That(await NamesAsync(newScope, scenario, x => x.EventTypes.Contains("*") || x.EventTypes.Contains(type)),
            Is.EqualTo(new[] { "all", "created" }));
        Assert.That(await NamesAsync(newScope, scenario, x => x.EventTypes.Contains("user.updated") && x.Name != "all"),
            Is.EqualTo(new[] { "created" }));

        var names = new[] { "all", "deleted" };
        Assert.That(await NamesAsync(newScope, scenario, x => names.Contains(x.Name)), Is.EqualTo(names),
            "a member tested against a list of values is still an IN");

        using var scope = newScope();
        Assert.That(await Repo(scope).UpdateManyAsync(x => x.Scenario == scenario && x.EventTypes.Contains("*"), x => new Mailing { Name = "every" }),
            Is.EqualTo(1L), "a set-based write takes the same test");
    }

    public static async Task TextComparesExactly(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(TextComparesExactly);
        await StoreAsync(newScope,
        [
            new Mailing { Scenario = scenario, Name = "upper", Tags = ["VIP"] },
            new Mailing { Scenario = scenario, Name = "accent", Tags = ["víp"] },
            .. Awkward.Select((tag, index) => new Mailing { Scenario = scenario, Name = $"awkward {index}", Tags = ["first", tag] }),
        ]);

        for (var index = 0; index < Awkward.Length; index++)
        {
            var tag = Awkward[index];
            Assert.That(await NamesAsync(newScope, scenario, x => x.Tags!.Contains(tag)), Is.EqualTo(new[] { $"awkward {index}" }), $"'{tag}'");
        }

        Assert.That(await NamesAsync(newScope, scenario, x => x.Tags!.Contains("trail")), Is.Empty, "a trailing space counts");
        Assert.That(await NamesAsync(newScope, scenario, x => x.Tags!.Contains("irst")), Is.Empty, "a part of an element is not one");
    }

    public static async Task ANullListMatchesNeitherTheTestNorItsNegation(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(ANullListMatchesNeitherTheTestNorItsNegation);
        await StoreAsync(newScope,
            new Mailing { Scenario = scenario, Name = "vip", Tags = ["vip"] },
            new Mailing { Scenario = scenario, Name = "empty", Tags = [] },
            new Mailing { Scenario = scenario, Name = "none", Tags = null });

        Assert.That(await NamesAsync(newScope, scenario, x => x.Tags!.Contains("vip")), Is.EqualTo(new[] { "vip" }));
        Assert.That(await NamesAsync(newScope, scenario, x => !x.Tags!.Contains("vip")), Is.EqualTo(new[] { "empty" }));
        Assert.That(await NamesAsync(newScope, scenario, x => x.Tags == null || !x.Tags.Contains("vip")), Is.EqualTo(new[] { "empty", "none" }));
    }

    public static async Task EveryScalarIsFoundInItsList(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(EveryScalarIsFoundInItsList);
        var filled = Filled(scenario);
        await StoreAsync(newScope, filled,
            new Mailing
            {
                Scenario = scenario, Name = "other", Codes = [12], Numbers = [9007199254740992], Rates = [1234567890.123456789013m, 15m],
                Tones = [MailingTone.Loud], Days = [MailingDay.Friday], Flags = [false],
            });

        var one = 1;
        var next = 9007199254740993;
        var trailing = 1.50m;
        var owner = filled.Owners[0];
        var moment = filled.Moments[0];
        // The same instant, at another offset.
        var instant = filled.Instants[0].ToOffset(TimeSpan.FromHours(5));
        var span = filled.Spans[1];
        var calm = MailingTone.Calm;
        var tests = new Dictionary<string, System.Linq.Expressions.Expression<Func<Mailing, bool>>>
        {
            ["an integer, and not a digit of another"] = x => x.Codes.Contains(one),
            ["a long one apart from another"] = x => x.Numbers.Contains(next),
            ["a decimal, however many zeros it ends with"] = x => x.Rates.Contains(trailing),
            ["a decimal a double cannot tell from another"] = x => x.Rates.Contains(1234567890.123456789012m),
            ["a double"] = x => x.Weights.Contains(0.1),
            ["a large double"] = x => x.Weights.Contains(1e20),
            ["a boolean"] = x => x.Flags.Contains(true),
            ["a single"] = x => x.Ratios.Contains(0.1f),
            ["a short"] = x => x.Ranks.Contains(short.MinValue),
            ["a byte"] = x => x.Levels.Contains(255),
            ["a Guid"] = x => x.Owners.Contains(owner),
            ["an enum stored as its label"] = x => x.Tones.Contains(calm),
            ["an enum stored as its number"] = x => x.Days.Contains(MailingDay.Monday),
            ["a date"] = x => x.Moments.Contains(moment),
            ["an instant"] = x => x.Instants.Contains(instant),
            ["a time span"] = x => x.Spans.Contains(span),
        };
        foreach (var (what, test) in tests)
        {
            Assert.That(await NamesAsync(newScope, scenario, test), Is.EqualTo(new[] { "filled" }), what);
        }
    }

    public static async Task WhatIsNotAListIsNotSearched(Func<IServiceScope> newScope)
    {
        const string scenario = nameof(WhatIsNotAListIsNotSearched);
        await StoreAsync(newScope, Filled(scenario));

        Assert.That(() => NamesAsync(newScope, scenario, x => x.Joined.Contains("one")),
            Throws.TypeOf<NotSupportedException>(), "a member's own converter wrote the column");
        Assert.That(() => NamesAsync(newScope, scenario, x => Enumerable.Contains(x.Name, 'f')),
            Throws.TypeOf<NotSupportedException>(), "a text is one value, not a list of characters");

        using var scope = newScope();
        var snapshot = scope.ServiceProvider.GetRequiredService<IModelSnapshotSource>().Describe()
            .Entities.Single(entity => entity.EntityType == typeof(Mailing).FullName);
        Assert.That(snapshot.Fields.Single(field => field.Member == "Joined").StoredType, Is.EqualTo("System.String"));
        Assert.That(snapshot.Fields.Single(field => field.Member == "Tones").Labels, Is.Not.Empty, "a list of labels says which");
        Assert.That(snapshot.Fields.Single(field => field.Member == "Codes").StoredType, Does.Contain("List").And.Contain("System.Int32"));
    }

    internal static void RegisterPreset(IServiceCollection services) =>
        services.AddRelationalModel(model => model.Entity<PresetMailing>(preset => preset
            .Table("preset_mailings").Required(x => x.Tags).Default(x => x.Tags, new List<string> { @"a\b", "it's \"new\"" })
            .Required(x => x.Marks).Default(x => x.Marks, new HashSet<string> { "one" })));

    /// <summary>A required list added to a table with rows gives them its default. On a database of its own.</summary>
    public static async Task ARequiredListIsAddedWithItsDefault(Func<IServiceScope> newScope)
    {
        using var scope = newScope();
        var executor = scope.ServiceProvider.GetRequiredService<IMigrationExecutor>();
        var create = new MigrationBuilder();
        create.For<PresetMailing>(preset => preset.EnsureCollection());
        await executor.ApplyAsync(create.Operations);

        var dialect = scope.ServiceProvider.GetRequiredService<SqlDialect>();
        var id = Guid.NewGuid();
        await using (var connection = await scope.ServiceProvider.GetRequiredService<DbDataSource>().OpenConnectionAsync())
        {
            foreach (var check in dialect.System == "mssql"
                         ? new[] { "DECLARE @sql nvarchar(max) = (SELECT STRING_AGG('ALTER TABLE preset_mailings DROP CONSTRAINT ' + QUOTENAME(name), ';') FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('preset_mailings')); EXEC(@sql)" }
                         : [])
            {
                await using var drop = connection.CreateCommand();
                drop.CommandText = check;
                await drop.ExecuteNonQueryAsync();
            }

            foreach (var sql in new[] { "ALTER TABLE preset_mailings DROP COLUMN tags", "ALTER TABLE preset_mailings DROP COLUMN marks", $"INSERT INTO preset_mailings (id) VALUES ('{id}')" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
        }

        var add = new MigrationBuilder();
        add.For<PresetMailing>(preset => preset.AddField(x => x.Tags).AddField(x => x.Marks));
        await executor.ApplyAsync(add.Operations);

        var read = await scope.ServiceProvider.GetRequiredService<IAsyncRepository<PresetMailing, Guid>>().GetAsync(id);
        Assert.That(read!.Tags, Is.EqualTo(new[] { @"a\b", "it's \"new\"" }));
        Assert.That(read.Marks, Is.EqualTo(new[] { "one" }));
    }
}
