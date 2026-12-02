using System.Text.Json;
using System.Text.Json.Nodes;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>A run's state, stored as its labels by the annotation on the enum.</summary>
[EnumType]
public enum RunState
{
    Queued,
    [StoredAs("in_progress")]
    InProgress,
    Completed,

    /// <summary>A label a newer version added, which this one does not declare.</summary>
    [UnknownLabel]
    Unrecognized,
}

/// <summary>A delivery channel, stored as its labels by the model builder's <c>Enum&lt;Channel&gt;()</c>.</summary>
public enum Channel
{
    Email,
    Sms,
}

/// <summary>A weekday, kept as a plain enum: stored as its number.</summary>
public enum Weekday
{
    Monday = 1,
    Tuesday = 2,
}

/// <summary>Enums stored as labels, JSON members, and members the store fills (by annotation).</summary>
public sealed class RunRecord : IEntity<string>
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public RunState State { get; set; }

    public RunState? Previous { get; set; }

    public Channel Channel { get; set; }

    public Weekday Day { get; set; }

    public JsonDocument? Payload { get; set; }

    public JsonNode? Steps { get; set; }

    public JsonElement? Meta { get; set; }

    [StoreGenerated]
    public long Sequence { get; set; }

    [StoreGenerated]
    public DateTime RecordedAt { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>Members the store fills, declared by the fluent model instead of annotations.</summary>
public sealed class Receipt : IEntity<string>
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Note { get; set; } = "";

    public int Number { get; set; }

    public DateTimeOffset IssuedAt { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>An enum the driver serializes before anything declares it stored as labels.</summary>
public enum LateDeclared
{
    One,
    Two,
}

/// <summary>
///     Enums stored as labels, JSON members and store-generated members against a real MongoDB: the label as a BSON
///     string (filtered through the LINQ pipeline and through the driver's filter translation of a set-based write),
///     JSON as embedded BSON, a sequence from an atomic <c>$inc</c> counter and the server's clock read once per
///     commit, and a replace that keeps what the store generated.
/// </summary>
[TestFixture]
public sealed class MongoNativeTypesTests : MongoIntegrationTest
{
    private static readonly MongoModel Model = new MongoModelBuilder()
        .Enum<Channel>()
        .Entity<RunRecord>(_ => { })
        .Entity<Receipt>(entity => entity
            .Generated(x => x.Number)
            .Generated(x => x.IssuedAt, StoreValue.Clock))
        .Build();

    /// <summary>The driver's serializers are global and fixed on first use: the model is declared before any test writes.</summary>
    [OneTimeSetUp]
    public void DeclareTheModel() => Assert.That(Model, Is.Not.Null);

    private static IAsyncRepository<RunRecord, string> Runs(MongoTestDatabase db) =>
        db.Resolve<IAsyncRepository<RunRecord, string>>();

    private static Task<BsonDocument> Raw(MongoTestDatabase db, string collection, string id) =>
        db.Database.GetCollection<BsonDocument>(collection).Find(Builders<BsonDocument>.Filter.Eq("_id", id)).FirstAsync();

    [Test]
    public async Task Enums_are_stored_as_labels()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        var running = new RunRecord { State = RunState.InProgress, Channel = Channel.Sms, Day = Weekday.Tuesday };
        var done = new RunRecord { State = RunState.Completed, Previous = RunState.InProgress, Channel = Channel.Email, Day = Weekday.Monday };
        await repo.AddAsync(running);
        await repo.AddAsync(done);
        await Uow(db).CommitAsync();

        var raw = await Raw(db, "RunRecord", running.Id);
        Assert.That(raw["State"], Is.EqualTo(new BsonString("in_progress")), "the document holds the label");
        Assert.That(raw["Channel"], Is.EqualTo(new BsonString("Sms")), "the fluent declaration stores the label too");
        Assert.That(raw["Day"], Is.EqualTo(new BsonInt32(2)), "a plain enum still holds its number");
        Assert.That(raw["Previous"], Is.EqualTo(BsonNull.Value));
        Assert.That((await Raw(db, "RunRecord", done.Id))["Previous"], Is.EqualTo(new BsonString("in_progress")));

        var loaded = (await repo.GetAsync(running.Id))!;
        Assert.That(loaded.State, Is.EqualTo(RunState.InProgress));
        Assert.That(loaded.Previous, Is.Null);
        Assert.That(loaded.Channel, Is.EqualTo(Channel.Sms));
        Assert.That(loaded.Day, Is.EqualTo(Weekday.Tuesday));

        // The LINQ path: the driver's aggregation pipeline.
        var ids = new[] { running.Id, done.Id };
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State == RunState.InProgress)).Single().Id,
            Is.EqualTo(running.Id));
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.Previous == RunState.InProgress)).Single().Id,
            Is.EqualTo(done.Id));
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.Channel != Channel.Sms)).Single().Id,
            Is.EqualTo(done.Id));
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && (int)x.State == 1)).Single().Id,
            Is.EqualTo(running.Id), "the compiler's own shape of a comparison with a member compares labels");

        loaded.State = RunState.Completed;
        await repo.ModifyAsync(loaded);
        await Uow(db).CommitAsync();
        Assert.That((await repo.GetAsync(running.Id))!.State, Is.EqualTo(RunState.Completed), "an update writes the label");
        Assert.That((await Raw(db, "RunRecord", running.Id))["State"], Is.EqualTo(new BsonString("Completed")));

        // The filter translation of a set-based write: its filter and its $set both compare and write labels.
        var updated = await repo.UpdateManyAsync(x => x.Id == done.Id && x.Previous == RunState.InProgress,
            x => new RunRecord { State = RunState.Queued });
        Assert.That(updated, Is.EqualTo(1L));
        Assert.That((await Raw(db, "RunRecord", done.Id))["State"], Is.EqualTo(new BsonString("Queued")),
            "a set-based update writes the label too");

        var removed = await repo.DeleteManyAsync(x => ids.Contains(x.Id) && x.State == RunState.Queued);
        Assert.That(removed, Is.EqualTo(1L), "a set-based delete filters by the label");
        Assert.That(await repo.GetAsync(done.Id), Is.Null);
    }

    [Test]
    public async Task A_label_a_newer_version_added_reads_as_the_unknown_label_member()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        var record = new RunRecord { State = RunState.Queued, Previous = RunState.Queued, Channel = Channel.Email };
        var other = new RunRecord { State = RunState.Completed, Channel = Channel.Sms };
        await repo.AddAsync(record);
        await repo.AddAsync(other);
        await Uow(db).CommitAsync();

        // What a newer version writes, for this one to read during a rolling update or after a rollback.
        await db.Database.GetCollection<BsonDocument>("RunRecord").UpdateOneAsync(new BsonDocument("_id", record.Id),
            new BsonDocument("$set", new BsonDocument { { "State", "paused" }, { "Previous", "paused" } }));

        var loaded = (await repo.GetAsync(record.Id))!;
        Assert.That(loaded.State, Is.EqualTo(RunState.Unrecognized));
        Assert.That(loaded.Previous, Is.EqualTo(RunState.Unrecognized), "a nullable member too");
        var ids = new[] { record.Id, other.Id };
        Assert.That(await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State == RunState.Queued), Is.Empty,
            "the document matches none of the labels this version declares");
        Assert.That((await repo.GetFilteredAsync(x => ids.Contains(x.Id) && x.State >= RunState.Queued)).Select(x => x.Id),
            Is.EqualTo(new[] { other.Id }), "nor any ordered comparison");

        var both = new QueryOptions<RunRecord>().Where(x => ids.Contains(x.Id));
        Assert.That((await repo.GetAllAsync(both.OrderBy(x => x.State))).Select(x => x.Id), Is.EqualTo(new[] { record.Id, other.Id }),
            "a label with no rank sorts where null sorts");
        var aggregates = (IAggregateReadRepository<RunRecord>)repo;
        Assert.That(await aggregates.MaxAsync(x => x.State, new QueryOptions<RunRecord>().Where(x => ids.Contains(x.Id))),
            Is.EqualTo(RunState.Completed), "and takes no part in a maximum, though its number is the largest");

        Assert.That(await repo.UpdateManyAsync(x => x.Id == record.Id, x => new RunRecord { Day = Weekday.Tuesday }), Is.EqualTo(1L));
        Assert.That((await Raw(db, "RunRecord", record.Id))["State"], Is.EqualTo(new BsonString("paused")),
            "a write of other members keeps the label");

        loaded.Day = Weekday.Monday;
        var replace = Assert.CatchAsync(async () =>
        {
            await repo.ModifyAsync(loaded);
            await Uow(db).CommitAsync();
        });
        Assert.That(Messages(replace!), Does.Contain("'RunState.Unrecognized' stands for a label"),
            "a whole-document write would replace the label with one this version cannot name");
        Assert.That(Messages(Assert.CatchAsync(() => repo.GetFilteredAsync(x => x.State == RunState.Unrecognized))!),
            Does.Contain("no label to write or to compare with"));
        Assert.That((await Raw(db, "RunRecord", record.Id))["State"], Is.EqualTo(new BsonString("paused")));
    }

    [Test]
    public async Task Without_an_unknown_label_member_a_label_the_enum_does_not_declare_fails_the_read_in_its_own_words()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        var record = new RunRecord { Channel = Channel.Email };
        await repo.AddAsync(record);
        await Uow(db).CommitAsync();
        await db.Database.GetCollection<BsonDocument>("RunRecord").UpdateOneAsync(new BsonDocument("_id", record.Id),
            new BsonDocument("$set", new BsonDocument("Channel", "push")));

        Assert.That(Messages(Assert.CatchAsync(() => repo.GetAsync(record.Id))!), Does.Contain("'push' is not a label of 'Channel'"));
    }

    /// <summary>An exception's message and its inner exceptions' (the driver wraps what a serializer throws).</summary>
    private static string Messages(Exception exception) =>
        exception.InnerException is { } inner ? exception.Message + " | " + Messages(inner) : exception.Message;

    [Test]
    public async Task A_json_member_reads_a_decimal_another_client_stored_past_the_range_of_a_dotnet_decimal()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        using var payload = JsonDocument.Parse("""{"name":"build"}""");
        var record = new RunRecord { Payload = payload };
        await repo.AddAsync(record);
        await Uow(db).CommitAsync();

        // Another client writes numbers JSON holds and a .NET decimal does not (out of its range, or of its precision).
        await db.Database.GetCollection<BsonDocument>("RunRecord").UpdateOneAsync(new BsonDocument("_id", record.Id),
            new BsonDocument("$set", new BsonDocument
            {
                { "Payload.huge", new BsonDecimal128(Decimal128.Parse("1E+40")) },
                { "Payload.precise", new BsonDecimal128(Decimal128.Parse("0.1234567890123456789012345678901234")) },
            }));

        var loaded = (await repo.GetAsync(record.Id))!;
        Assert.That(loaded.Payload!.RootElement.GetProperty("huge").GetDouble(), Is.EqualTo(1E+40));
        Assert.That(loaded.Payload.RootElement.GetProperty("precise").GetRawText(), Is.EqualTo("0.1234567890123456789012345678901234"),
            "every digit the store holds");

        await db.Database.GetCollection<BsonDocument>("RunRecord").UpdateOneAsync(new BsonDocument("_id", record.Id),
            new BsonDocument("$set", new BsonDocument("Payload.nan", new BsonDecimal128(Decimal128.QNaN))));
        Assert.That(async () => await repo.GetAsync(record.Id), Throws.InstanceOf<FormatException>().With.Message.Contains("NaN"),
            "JSON has no NaN: refused by name");
    }

    [Test]
    public async Task Json_members_round_trip_as_embedded_bson()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        using var payload = JsonDocument.Parse("""{"name":"build","matrix":{"os":["linux","macos"]},"retries":2}""");
        var record = new RunRecord
        {
            Payload = payload,
            Steps = JsonNode.Parse("""[1,"two",{"three":3},null,true,2.5]"""),
            Meta = JsonDocument.Parse("\"just a string\"").RootElement.Clone(),
        };
        var empty = new RunRecord();
        await repo.AddAsync(record);
        await repo.AddAsync(empty);
        await Uow(db).CommitAsync();

        var raw = await Raw(db, "RunRecord", record.Id);
        Assert.That(raw["Payload"].IsBsonDocument, Is.True, "an object is an embedded document");
        Assert.That(raw["Payload"]["matrix"]["os"][1], Is.EqualTo(new BsonString("macos")));
        Assert.That(raw["Payload"]["retries"], Is.EqualTo(new BsonInt32(2)));
        Assert.That(raw["Steps"].IsBsonArray, Is.True, "an array is a BSON array");
        Assert.That(raw["Steps"][2]["three"], Is.EqualTo(new BsonInt32(3)));
        Assert.That(raw["Meta"], Is.EqualTo(new BsonString("just a string")), "a scalar is the BSON scalar");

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
        await Uow(db).CommitAsync();
        Assert.That((await repo.GetAsync(record.Id))!.Steps!.ToJsonString(), Is.EqualTo("""["rewritten"]"""));
    }

    [Test]
    public async Task Store_generated_members_are_the_stores()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        var before = DateTime.UtcNow.AddMinutes(-1);
        var first = new RunRecord();
        var second = new RunRecord();
        await repo.AddAsync(first);
        await repo.AddAsync(second);
        await Uow(db).CommitAsync();

        Assert.That(first.Sequence, Is.GreaterThan(0L), "the sequence was read back onto the entity");
        Assert.That(second.Sequence, Is.Not.EqualTo(first.Sequence), "each document took its own number");
        Assert.That(first.RecordedAt, Is.GreaterThan(before), "the clock was read back onto the entity");
        Assert.That(second.RecordedAt, Is.EqualTo(first.RecordedAt), "one commit, one instant of the server's clock");

        var raw = await Raw(db, "RunRecord", first.Id);
        Assert.That(raw["Sequence"].ToInt64(), Is.EqualTo(first.Sequence));
        var counter = await Raw(db, MongoSequences.CollectionName, "RunRecord.Sequence");
        Assert.That(counter["value"].ToInt64(), Is.EqualTo(Math.Max(first.Sequence, second.Sequence)),
            "the counter document holds the last number it handed out");

        var stored = (await repo.GetAsync(first.Id))!;
        Assert.That(stored.RecordedAt, Is.EqualTo(first.RecordedAt).Within(TimeSpan.FromMilliseconds(1)));

        stored.Sequence = 999_999;
        stored.RecordedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        stored.Channel = Channel.Sms;
        await repo.ModifyAsync(stored);
        await Uow(db).CommitAsync();

        var after = (await repo.GetAsync(first.Id))!;
        Assert.That(after.Channel, Is.EqualTo(Channel.Sms), "the update ran");
        Assert.That(after.Sequence, Is.EqualTo(first.Sequence), "the update left the sequence alone");
        Assert.That(after.RecordedAt, Is.EqualTo(first.RecordedAt).Within(TimeSpan.FromMilliseconds(1)));

        var updated = await repo.UpdateManyAsync(x => x.Id == first.Id, x => new RunRecord { Channel = Channel.Email });
        Assert.That(updated, Is.EqualTo(1L));
        var afterSetBased = (await repo.GetAsync(first.Id))!;
        Assert.That(afterSetBased.Sequence, Is.EqualTo(first.Sequence), "a set-based update writes only what it names");
        Assert.That(afterSetBased.RecordedAt, Is.EqualTo(first.RecordedAt).Within(TimeSpan.FromMilliseconds(1)));

        var third = new RunRecord();
        await repo.AddAsync(third);
        await Uow(db).CommitAsync();
        Assert.That(third.Sequence, Is.GreaterThan(Math.Max(first.Sequence, second.Sequence)), "the counter keeps counting");
    }

    [Test]
    public async Task A_sequence_is_taken_outside_the_open_transaction_and_a_rollback_leaves_a_gap()
    {
        using var db = NewDatabase();
        var repo = Runs(db);
        var uow = Uow(db);

        var before = new RunRecord();
        await repo.AddAsync(before);
        await uow.CommitAsync();

        await uow.BeginTransactionAsync();
        var inside = new RunRecord();
        await repo.AddAsync(inside);
        await uow.CommitAsync();
        await uow.RollbackTransactionAsync();

        var counter = await Raw(db, MongoSequences.CollectionName, "RunRecord.Sequence");
        Assert.That(inside.Sequence, Is.EqualTo(before.Sequence + 1));
        Assert.That(counter["value"].ToInt64(), Is.EqualTo(inside.Sequence),
            "the counter's $inc ran outside the transaction, as a PostgreSQL sequence's nextval does, and stays");
        Assert.That(await repo.GetAsync(inside.Id), Is.Null, "the insert rolled back");

        var after = new RunRecord();
        await repo.AddAsync(after);
        await uow.CommitAsync();
        Assert.That(after.Sequence, Is.EqualTo(inside.Sequence + 1), "the rolled-back number is a gap, never handed out again");
    }

    [Test]
    public async Task Fluent_declarations_generate_a_sequence_and_the_clock()
    {
        using var db = NewDatabase();
        var repo = db.Resolve<IAsyncRepository<Receipt, string>>();
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var receipt = new Receipt { Note = "first", Number = 42, IssuedAt = DateTimeOffset.MinValue };
        await repo.AddAsync(receipt);
        await Uow(db).CommitAsync();

        Assert.That(receipt.Number, Is.EqualTo(1), "the store's number replaced the client's");
        Assert.That(receipt.IssuedAt, Is.GreaterThan(before));
        var loaded = (await repo.GetAsync(receipt.Id))!;
        Assert.That(loaded.Number, Is.EqualTo(1));
        Assert.That(loaded.IssuedAt, Is.EqualTo(receipt.IssuedAt));
    }

    [Test]
    public void Explain_names_labels_json_and_store_generated_members()
    {
        var explained = Model.Explain();

        Assert.That(explained, Does.Contain("Channel -> stored as labels, a BSON string (Email, Sms)"));
        Assert.That(explained, Does.Contain("RunState -> stored as labels, a BSON string (Queued, InProgress 'in_progress', Completed)"));
        Assert.That(explained, Does.Not.Contain("Weekday -> stored as labels"), "a plain enum keeps its number");
        Assert.That(explained, Does.Contain("member: State \"State\" (labels: Queued, in_progress, Completed)"));
        Assert.That(explained, Does.Contain("member: Previous \"Previous\" (labels: Queued, in_progress, Completed)"));
        Assert.That(explained, Does.Contain("member: Payload \"Payload\" (embedded JSON)"));
        Assert.That(explained, Does.Contain("member: Sequence \"Sequence\" store-generated (sequence: $inc on \"_sequences\" document \"RunRecord.Sequence\")"));
        Assert.That(explained, Does.Contain("member: RecordedAt \"RecordedAt\" store-generated (clock: the server's time, read once per commit)"));
        Assert.That(explained, Does.Contain("member: Number \"Number\" store-generated (sequence"));
        Assert.That(explained, Does.Contain("member: Day \"Day\"\n").Or.Contain("member: Day \"Day\"\r\n"), "a plain enum is not described as labels");
    }

    [Test]
    public void A_store_generated_id_or_wrong_type_is_refused_at_model_build()
    {
        Assert.That(() => new MongoModelBuilder().Entity<GeneratedId>(entity => entity.Generated(x => x.Id)),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("_id"));
        Assert.That(() => new MongoModelBuilder().Entity<GeneratedText>(entity => entity.Generated(x => x.Text)),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("neither"));
        Assert.That(() => new MongoModelBuilder().Entity<Audited>(entity => entity.Generated(x => x.Audit.Serial)),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("is a member of a member"), "read by its last segment, it would declare the entity's own Serial");
    }

    [Test]
    public void An_enum_already_stored_as_its_number_cannot_be_declared_labels_afterwards()
    {
        _ = BsonSerializer.LookupSerializer<LateDeclared>();

        Assert.That(() => new MongoModelBuilder().Enum<LateDeclared>(),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("already serialized as its number"));
    }

    /// <summary>An entity whose key someone tries to declare store-generated.</summary>
    public sealed class GeneratedId : IEntity<long>
    {
        public long Id { get; set; }

        public long GetKey() => Id;

        public void SetKey(long key) => Id = key;
    }

    /// <summary>An entity whose text someone tries to declare store-generated.</summary>
    public sealed class GeneratedText : IEntity<string>
    {
        public string Id { get; set; } = "";

        public string Text { get; set; } = "";

        public string GetKey() => Id;

        public void SetKey(string key) => Id = key;
    }

    /// <summary>An entity with a member of its own and an embedded one of the same name.</summary>
    public sealed class Audited : IEntity<long>
    {
        public long Id { get; set; }

        public string Category { get; set; } = "";

        public long Serial { get; set; }

        public AuditTrail Audit { get; set; } = new();

        public long GetKey() => Id;

        public void SetKey(long key) => Id = key;
    }

    /// <summary>An embedded document whose member shares a name with one of its owner's.</summary>
    public sealed class AuditTrail
    {
        public long Serial { get; set; }
    }
}
