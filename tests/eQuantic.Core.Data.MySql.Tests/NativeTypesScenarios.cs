using System.Text.Json;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     The scenarios MySQL and MariaDB both have to pass for enums stored as labels, JSON members and store-generated
///     members: the same assertions, each run against its own server.
/// </summary>
internal static class NativeTypesScenarios
{
    /// <summary>An enum is written as its label, read back as the enum, filtered on and updated.</summary>
    public static async Task EnumsAreStoredAsLabels(IAsyncRepository<RunRecord, Guid> repo, Func<Task> commit,
        Func<string, Task<object?>> scalar)
    {
        var running = new RunRecord { State = RunState.InProgress, Channel = Channel.Sms, Day = Weekday.Tuesday };
        var done = new RunRecord { State = RunState.Completed, Previous = RunState.InProgress, Channel = Channel.Email, Day = Weekday.Monday };
        await repo.AddAsync(running);
        await repo.AddAsync(done);
        await commit();

        Assert.That(await scalar($"SELECT state FROM run_record WHERE id = '{running.Id}'"), Is.EqualTo("in_progress"),
            "the row holds the label");
        Assert.That(Convert.ToInt32(await scalar($"SELECT day FROM run_record WHERE id = '{running.Id}'")), Is.EqualTo(2),
            "a plain enum still holds its number");

        var loaded = (await repo.GetAsync(running.Id))!;
        Assert.That(loaded.State, Is.EqualTo(RunState.InProgress));
        Assert.That(loaded.Previous, Is.Null);
        Assert.That(loaded.Channel, Is.EqualTo(Channel.Sms));
        Assert.That(loaded.Day, Is.EqualTo(Weekday.Tuesday));

        var ids = new[] { running.Id, done.Id };
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State == RunState.InProgress)).Single().Id,
            Is.EqualTo(running.Id));
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.Previous == RunState.InProgress)).Single().Id,
            Is.EqualTo(done.Id));
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.Channel != Channel.Sms)).Single().Id,
            Is.EqualTo(done.Id));

        loaded.State = RunState.Completed;
        await repo.ModifyAsync(loaded);
        await commit();
        Assert.That((await repo.GetAsync(running.Id))!.State, Is.EqualTo(RunState.Completed), "an update writes the label");

        var updated = await repo.UpdateManyAsync(x => x.Id == done.Id, x => new RunRecord { State = RunState.Queued });
        Assert.That(updated, Is.EqualTo(1L));
        Assert.That(await scalar($"SELECT state FROM run_record WHERE id = '{done.Id}'"), Is.EqualTo("Queued"),
            "a set-based update binds the label too");
    }

    /// <summary>
    ///     A label this version does not declare, which a newer version wrote during a rolling update or before a
    ///     rollback, reads as the member marked <c>[UnknownLabel]</c>. No filter matches it, and that member is never
    ///     written back or compared with: the row keeps the label it holds.
    /// </summary>
    /// <param name="allowing">What a newer version's migration does to a column (the first argument) so it takes a label (the second).</param>
    public static async Task ALabelANewerVersionAddedReadsAsTheUnknownLabelMember(IAsyncRepository<RunRecord, Guid> repo,
        Func<Task> commit, Func<string, Task<object?>> scalar, Func<string, string, Task> allowing)
    {
        var record = new RunRecord { State = RunState.Queued, Previous = RunState.Queued, Channel = Channel.Email };
        var other = new RunRecord { State = RunState.Completed, Channel = Channel.Sms };
        await repo.AddAsync(record);
        await repo.AddAsync(other);
        await commit();
        await allowing("state", "paused");
        await allowing("previous", "paused");
        await scalar($"UPDATE run_record SET state = 'paused', previous = 'paused' WHERE id = '{record.Id}'");

        var loaded = (await repo.GetAsync(record.Id))!;
        Assert.That(loaded.State, Is.EqualTo(RunState.Unrecognized));
        Assert.That(loaded.Previous, Is.EqualTo(RunState.Unrecognized), "a nullable member too");
        var ids = new[] { record.Id, other.Id };
        Assert.That(await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State == RunState.Queued), Is.Empty,
            "the row matches none of the labels this version declares");
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State >= RunState.Queued)).Select(x => x.Id),
            Is.EqualTo(new[] { other.Id }), "nor any ordered comparison");

        var both = new QueryOptions<RunRecord>().Where(x => ids.Contains(x.Id));
        Assert.That((await repo.GetAllAsync(both.OrderBy(x => x.State))).Select(x => x.Id), Is.EqualTo(new[] { record.Id, other.Id }),
            "a label with no rank sorts where null sorts");
        Assert.That(await ((IAggregateReadRepository<RunRecord>)repo).MaxAsync(x => x.State,
            new QueryOptions<RunRecord>().Where(x => ids.Contains(x.Id))), Is.EqualTo(RunState.Completed),
            "and takes no part in a maximum");

        Assert.That(await repo.UpdateManyAsync(x => x.Id == record.Id, x => new RunRecord { Day = Weekday.Tuesday }), Is.EqualTo(1L));
        Assert.That(await scalar($"SELECT state FROM run_record WHERE id = '{record.Id}'"), Is.EqualTo("paused"),
            "a write of other members keeps the label");

        loaded.Day = Weekday.Monday;
        Assert.That(async () =>
            {
                await repo.ModifyAsync(loaded);
                await commit();
            },
            Throws.InvalidOperationException.With.Message.Contains("'RunState.Unrecognized' stands for a label"),
            "a whole-row write would replace the label with one this version cannot name");
        Assert.That(() => repo.GetFilteredAsync(x => x.State == RunState.Unrecognized),
            Throws.InvalidOperationException.With.Message.Contains("no label to write or to compare with"));
        Assert.That(await scalar($"SELECT state FROM run_record WHERE id = '{record.Id}'"), Is.EqualTo("paused"));
    }

    /// <summary>Without a member marked <c>[UnknownLabel]</c>, a label the enum does not declare fails the read, naming it.</summary>
    /// <param name="allowing">What a newer version's migration does to a column (the first argument) so it takes a label (the second).</param>
    public static async Task WithoutAnUnknownLabelMemberALabelTheEnumDoesNotDeclareFailsTheRead(
        IAsyncRepository<RunRecord, Guid> repo, Func<Task> commit, Func<string, Task<object?>> scalar,
        Func<string, string, Task> allowing)
    {
        var record = new RunRecord { Channel = Channel.Email };
        await repo.AddAsync(record);
        await commit();
        await allowing("channel", "push");
        await scalar($"UPDATE run_record SET channel = 'push' WHERE id = '{record.Id}'");

        Assert.That(() => repo.GetAsync(record.Id),
            Throws.InvalidOperationException.With.Message.Contains("'push' is not a label of 'Channel'"));
    }

    /// <summary>A column of <c>run_record</c> as information_schema states it: its type, and whether it takes NULL.</summary>
    public static async Task<string> ColumnDefinition(Func<string, Task<object?>> scalar, string column) =>
        (string)(await scalar("SELECT CONCAT(COLUMN_TYPE, IF(IS_NULLABLE = 'YES', ' NULL', ' NOT NULL')) " +
                              "FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'run_record' " +
                              $"AND COLUMN_NAME = '{column}'"))!;

    /// <summary>What a newer version's migration does to an <c>ENUM</c> column so it takes one more label.</summary>
    public static Func<string, string, Task> Allowing(Func<string, Task<object?>> scalar) => async (column, label) =>
    {
        var definition = await ColumnDefinition(scalar, column);
        await scalar($"ALTER TABLE run_record MODIFY {column} {definition.Insert(definition.IndexOf(')'), $",'{label}'")}");
    };

    /// <summary>A JSON member holds an object, an array or a scalar, and gives it back equal.</summary>
    public static async Task JsonMembersRoundTrip(IAsyncRepository<RunRecord, Guid> repo, Func<Task> commit)
    {
        using var payload = JsonDocument.Parse("""{"name":"build","matrix":{"os":["linux","macos"]},"retries":2}""");
        var record = new RunRecord
        {
            Payload = payload,
            Steps = JsonNode.Parse("""[1,"two",{"three":3},null,true]"""),
            Meta = JsonDocument.Parse("\"just a string\"").RootElement.Clone(),
        };
        var empty = new RunRecord();
        await repo.AddAsync(record);
        await repo.AddAsync(empty);
        await commit();

        var loaded = (await repo.GetAsync(record.Id))!;
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(loaded.Payload!.RootElement.GetRawText()),
            JsonNode.Parse(payload.RootElement.GetRawText())), Is.True, "the object comes back equal");
        Assert.That(JsonNode.DeepEquals(loaded.Steps, record.Steps), Is.True, "the array comes back equal");
        Assert.That(loaded.Meta?.GetString(), Is.EqualTo("just a string"), "a scalar comes back equal");

        var blank = (await repo.GetAsync(empty.Id))!;
        Assert.That(blank.Payload, Is.Null);
        Assert.That(blank.Steps, Is.Null);
        Assert.That(blank.Meta, Is.Null);

        loaded.Steps = new JsonArray(JsonValue.Create("rewritten"));
        await repo.ModifyAsync(loaded);
        await commit();
        Assert.That((await repo.GetAsync(record.Id))!.Steps!.ToJsonString(), Is.EqualTo("""["rewritten"]"""));
    }

    /// <summary>The store numbers and stamps the row, the values come back on insert, and an update leaves them.</summary>
    public static async Task StoreGeneratedMembersAreTheStores(IAsyncRepository<RunRecord, Guid> repo, Func<Task> commit,
        Func<string, Task<object?>> scalar)
    {
        var before = DateTime.UtcNow.AddMinutes(-1);
        var first = new RunRecord();
        var second = new RunRecord();
        await repo.AddAsync(first);
        await repo.AddAsync(second);
        await commit();

        Assert.That(first.Sequence, Is.GreaterThan(0L), "the sequence was read back onto the entity");
        Assert.That(second.Sequence, Is.Not.EqualTo(first.Sequence), "each row took its own number");
        Assert.That(first.RecordedAt, Is.GreaterThan(before), "the clock was read back onto the entity");
        Assert.That(Convert.ToInt64(await scalar($"SELECT sequence FROM run_record WHERE id = '{first.Id}'")),
            Is.EqualTo(first.Sequence));

        var stored = (await repo.GetAsync(first.Id))!;
        Assert.That(stored.RecordedAt, Is.EqualTo(first.RecordedAt).Within(TimeSpan.FromMilliseconds(1)));

        stored.Sequence = 999_999;
        stored.RecordedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        stored.Channel = Channel.Sms;
        await repo.ModifyAsync(stored);
        await commit();

        var after = (await repo.GetAsync(first.Id))!;
        Assert.That(after.Channel, Is.EqualTo(Channel.Sms), "the update ran");
        Assert.That(after.Sequence, Is.EqualTo(first.Sequence), "the update left the sequence alone");
        Assert.That(after.RecordedAt, Is.EqualTo(first.RecordedAt).Within(TimeSpan.FromMilliseconds(1)));
    }
}
