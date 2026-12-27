using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.CosmosDb.Migration;
using eQuantic.Core.Data.CosmosDb.Repository;
using eQuantic.Core.Data.Migration;
using eQuantic.Core.Data.Modeling;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using eQuantic.Core.Data.Repository.Write;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>A visit whose members each have a converter of their own, for either library.</summary>
public sealed class Visit : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    [JsonConverter(typeof(JsonStringEnumConverter)), Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public DayOfWeek Day { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter)), Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public DayOfWeek? Until { get; set; }

    /// <summary>Whole seconds.</summary>
    [JsonConverter(typeof(EpochConverter)), Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.UnixDateTimeConverter))]
    public DateTime At { get; set; }

    /// <summary>A day alone.</summary>
    [JsonConverter(typeof(DayConverter)), Newtonsoft.Json.JsonConverter(typeof(NewtonsoftDayConverter))]
    public DateTime? On { get; set; }

    [JsonConverter(typeof(CentsConverter)), Newtonsoft.Json.JsonConverter(typeof(NewtonsoftCentsConverter))]
    public decimal Price { get; set; }

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public int Seats { get; set; }

    [JsonConverter(typeof(YesConverter)), Newtonsoft.Json.JsonConverter(typeof(NewtonsoftYesConverter))]
    public bool Paid { get; set; }

    /// <summary>Of the type of <see cref="Price" />, written as the type is.</summary>
    public decimal Fee { get; set; }

    /// <summary>A text with the zeros it was given.</summary>
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public decimal? Total { get; set; }

    /// <summary>A null is a text too.</summary>
    [JsonConverter(typeof(NoneConverter))]
    public string? Note { get; set; }

    /// <summary>With its offset, and every digit.</summary>
    [JsonConverter(typeof(RoundTripConverter))]
    public DateTimeOffset SeenAt { get; set; }

    [DateStorage(Precision = 0)]
    public DateTime KeptAt { get; set; }

    [JsonConverter(typeof(InitialsListConverter))]
    public List<DayOfWeek> Closed { get; set; } = [];

    public List<VisitStop> Stops { get; set; } = [];

    [Unmapped, Newtonsoft.Json.JsonIgnore]
    public List<VisitNote>? Notes { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

public sealed class VisitStop
{
    [JsonConverter(typeof(JsonStringEnumConverter)), Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public DayOfWeek Day { get; set; }

    public DayOfWeek Plain { get; set; }
}

/// <summary>A note whose key to its visit is written its own way.</summary>
public sealed class VisitNote : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    [JsonConverter(typeof(ReversedConverter))]
    public string VisitId { get; set; } = "";

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A visit that predates its members, in a container of its own.</summary>
public sealed class OldVisit : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    [DefaultValue(DayOfWeek.Friday), JsonConverter(typeof(JsonStringEnumConverter))]
    public DayOfWeek Day { get; set; }

    [DefaultValue(3), JsonConverter(typeof(CentsConverter))]
    public decimal Price { get; set; }

    [DefaultValue(GadgetGrade.Premium)]
    public GadgetGrade Grade { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

public sealed class ReversedConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new([.. reader.GetString()!.Reverse()]);

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(new string([.. value.Reverse()]));
}

public sealed class NoneConverter : JsonConverter<string?>
{
    public override bool HandleNull => true;

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() is var text && text == "none" ? null : text;

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value ?? "none");
}

public sealed class RoundTripConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("O", CultureInfo.InvariantCulture));
}

public sealed class InitialsListConverter : JsonConverter<List<DayOfWeek>>
{
    public override List<DayOfWeek> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        [.. JsonSerializer.Deserialize<string[]>(ref reader, options)!.Select(text => Enum.GetValues<DayOfWeek>().Single(day => day.ToString().StartsWith(text, StringComparison.Ordinal)))];

    public override void Write(Utf8JsonWriter writer, List<DayOfWeek> value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value.Select(day => day.ToString()[..3]), options);
}

public sealed class EpochConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => DateTime.UnixEpoch.AddSeconds(reader.GetInt64());

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteNumberValue((long)(value.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds);
}

public sealed class DayConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTime.ParseExact(reader.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
}

public sealed class NewtonsoftDayConverter : Newtonsoft.Json.JsonConverter<DateTime?>
{
    public override DateTime? ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, DateTime? existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer) =>
        reader.Value switch { null => null, DateTime date => date, var text => DateTime.ParseExact((string)text, "yyyy-MM-dd", CultureInfo.InvariantCulture) };

    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, DateTime? value, Newtonsoft.Json.JsonSerializer serializer) =>
        writer.WriteValue(value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
}

public sealed class CentsConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetInt64() / 100m;

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) => writer.WriteNumberValue((long)(value * 100));
}

public sealed class NewtonsoftCentsConverter : Newtonsoft.Json.JsonConverter<decimal>
{
    public override decimal ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, decimal existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer) =>
        Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture) / 100m;

    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, decimal value, Newtonsoft.Json.JsonSerializer serializer) => writer.WriteValue((long)(value * 100));
}

public sealed class YesConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() == "Y";

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteStringValue(value ? "Y" : "N");
}

public sealed class NewtonsoftYesConverter : Newtonsoft.Json.JsonConverter<bool>
{
    public override bool ReadJson(Newtonsoft.Json.JsonReader reader, Type objectType, bool existingValue, bool hasExistingValue, Newtonsoft.Json.JsonSerializer serializer) =>
        (string)reader.Value! == "Y";

    public override void WriteJson(Newtonsoft.Json.JsonWriter writer, bool value, Newtonsoft.Json.JsonSerializer serializer) => writer.WriteValue(value ? "Y" : "N");
}

/// <summary>
///     A member that alone is given a converter: the SDK writes the value beside it, and the one an update gives it, as the value's
///     type is written, so that a filter found nothing and an update left a document the member could not read.
/// </summary>
[TestFixture]
public sealed class CosmosMemberConverterTests
{
    private static readonly DateTime Noon = new(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The services of one unit of work over a client of its own.</summary>
    private sealed class Scope(ServiceProvider provider) : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope = provider.CreateAsyncScope();

        public T Resolve<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

        public Container Container => Resolve<CosmosClient>().GetContainer(CosmosTestServer.DatabaseName, CosmosTestServer.ContainerName);

        public async Task<JsonObject> DocumentAsync(string id, string partition)
        {
            using var raw = await Container.ReadItemStreamAsync(id, new PartitionKey(partition));
            return (await JsonNode.ParseAsync(raw.Content))!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private static async Task<(IAsyncRepository<Visit, string> Visits, string Partition, List<Visit> Rows, Scope Scope)> VisitingAsync(bool newtonsoft, Action<CosmosModelBuilder>? converts = null)
    {
        CosmosTestServer.EnsureAvailable();
        void Model(CosmosModelBuilder builder)
        {
            converts?.Invoke(builder);
            builder.Entity<Visit>(entity => entity.Container(CosmosTestServer.ContainerName).PartitionKey(x => x.Category));
            builder.Entity<VisitNote>(entity => entity.Container(CosmosTestServer.ContainerName).PartitionKey(x => x.Category));
        }

        var model = new CosmosModelBuilder();
        Model(model);
        var options = new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, RequestTimeout = TimeSpan.FromMinutes(2) };
        if (newtonsoft)
        {
            options.SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase };
        }
        else
        {
            options.Serializer = new CosmosEntitySerializer(CosmosEntitySerializer.BuildOptions(model.Build()));
        }

        var services = new ServiceCollection();
        services.AddSingleton(_ => new CosmosClient(CosmosTestServer.Provider.GetRequiredService<CosmosClient>().Endpoint.ToString(), CosmosTestServer.EmulatorKey, options));
        services.AddCosmosDatabase("emulator", CosmosTestServer.DatabaseName, Model);
        services.AddCosmosRepositories();
        var scope = new Scope(services.BuildServiceProvider());

        var partition = "p" + Guid.NewGuid().ToString("N");
        var rows = Enumerable.Range(0, 12).Select(index => new Visit
        {
            Id = $"{partition}-{index:D2}",
            Category = partition,
            Day = (DayOfWeek)(index % 7),
            Until = index % 3 == 0 ? null : (DayOfWeek)(index % 5),
            At = Noon.AddSeconds(index - 6),
            On = index % 4 == 0 ? null : Noon.Date.AddDays(index % 5 - 2),
            Price = 9m + index * 0.25m,
            Seats = index,
            Paid = index % 2 == 0,
            Fee = 9m + index * 0.25m,
            Total = (index % 4) switch { 0 => null, 1 => 10.5m, 2 => 10.50m, _ => 9m },
            Note = index % 3 == 0 ? null : "n" + index % 3,
            SeenAt = new DateTimeOffset(Noon.AddHours(index)).ToOffset(TimeSpan.FromHours(index % 3)),
            KeptAt = Noon.AddSeconds(index),
            Closed = [DayOfWeek.Sunday],
            Stops = [new VisitStop { Day = (DayOfWeek)(index % 3), Plain = (DayOfWeek)(index % 2) }],
        }).ToList();
        var visits = scope.Resolve<IAsyncRepository<Visit, string>>();
        foreach (var row in rows)
        {
            await visits.AddAsync(row);
        }

        await scope.Resolve<CosmosDefaultUnitOfWork>().CommitAsync();
        return (visits, partition, rows, scope);
    }

    private static async Task AnswersAsync(IAsyncRepository<Visit, string> visits, string partition, List<Visit> rows, params Expression<Func<Visit, bool>>[] filters) =>
        await Task.WhenAll(filters.Select(async filter =>
        {
            var expected = rows.Where(filter.Compile()).Select(row => row.Id).Order().ToList();
            var found = await visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition));
            Assert.That(found.Select(row => row.Id).Order(), Is.EqualTo(expected).And.Not.Empty, filter.ToString());
            Assert.That(expected, Has.Count.LessThan(rows.Count), $"{filter} tells nothing apart");
        }));

    [Test]
    public async Task A_value_is_compared_as_the_member_s_own_converter_writes_it([Values] bool newtonsoft)
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft);
        await using var _ = scope;
        DayOfWeek[] days = [DayOfWeek.Monday, DayOfWeek.Friday];
        DayOfWeek?[] some = [DayOfWeek.Monday, null];
        DateTime[] moments = [Noon, Noon.AddSeconds(2)];
        decimal[] prices = [10m, 10.25m];
        var today = Noon.Date;

        await AnswersAsync(visits, partition, rows,
            x => x.Day == DayOfWeek.Monday, x => x.Day != DayOfWeek.Monday, x => !(x.Day == DayOfWeek.Monday), x => days.Contains(x.Day), x => !days.Contains(x.Day),
            x => x.Until == DayOfWeek.Monday, x => x.Until != DayOfWeek.Monday, x => x.Until == null, x => x.Until != null, x => some.Contains(x.Until), x => !some.Contains(x.Until),
            x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday, x => (x.Until ?? x.Day) == x.Day, x => (x.Fee > 10m ? x.Day : DayOfWeek.Monday) == DayOfWeek.Monday,
            x => x.At == Noon, x => x.At != Noon, x => moments.Contains(x.At), x => x.On == today, x => x.On != today, x => x.On == null,
            x => x.Price == 10m, x => x.Price != 10m, x => prices.Contains(x.Price), x => x.Seats == 10, x => x.Seats != 10,
            x => x.Paid, x => !x.Paid, x => x.Paid == true, x => x.Paid && x.Day == DayOfWeek.Monday,
            x => x.Stops.Any(stop => stop.Day == DayOfWeek.Monday), x => x.Stops.Any(stop => stop.Day == x.Day), x => !x.Stops.Any(stop => stop.Day == x.Day));
    }

    /// <summary>An enum orders as its members do, and any other value by what is written of it where that sorts as the values do.</summary>
    [Test]
    public async Task An_order_is_the_one_of_the_values_a_converter_writes([Values] bool newtonsoft)
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft);
        await using var _ = scope;
        var half = Noon.AddMilliseconds(500);
        var local = half.ToLocalTime();
        var today = Noon.Date;

        await AnswersAsync(visits, partition, rows,
            x => x.Day > DayOfWeek.Monday, x => x.Day <= DayOfWeek.Monday, x => x.Until >= DayOfWeek.Monday, x => !(x.Until > DayOfWeek.Monday),
            x => x.At > Noon, x => x.At <= Noon, x => x.At.AddDays(1) > Noon.AddDays(1), x => x.On > today, x => x.On <= today, x => !(x.On > today),
            // What the converter drops of the value, the member has not: it is before it, and never the same.
            x => x.At >= half, x => x.At > half, x => x.At < half, x => x.At <= half, x => !(x.At < half), x => x.On < Noon, x => x.On >= Noon, x => !(x.On >= Noon),
            x => x.Price > 10m, x => x.Price >= 10.005m, x => x.Price < 10.005m);
        Assert.That((await visits.GetFilteredAsync(x => x.At >= local, new QueryOptions<Visit>().Where(x => x.Category == partition))).Count(), Is.EqualTo(5), "the same moment by another clock");
    }

    /// <summary>A decimal written as a text keeps the zeros it was given, and a converter may write a null as well.</summary>
    [Test]
    public async Task A_value_is_found_by_every_text_a_converter_writes_of_it([Values] bool newtonsoft)
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft);
        await using var _ = scope;
        decimal?[] some = [10.500m, null];
        string?[] notes = ["n1", null];

        await AnswersAsync(visits, partition, rows,
            x => x.Total == 10.5m, x => x.Total == 10.50m, x => x.Total != 10.5m, x => some.Contains(x.Total), x => !some.Contains(x.Total), x => (x.Total ?? 9.0m) == 9m,
            x => x.Note == null, x => x.Note != null, x => x.Note == "n1", x => x.Note != "n1", x => notes.Contains(x.Note), x => !notes.Contains(x.Note), x => x.Note != null && x.Note.StartsWith("n1"));
    }

    [Test]
    public async Task What_a_converter_writes_says_no_more_than_it_does()
    {
        var (visits, partition, _, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        DateTimeOffset[] some = [Noon];

        foreach (var (filter, named) in new (Expression<Func<Visit, bool>>, string)[]
                 {
                     // Two moments that are one have two texts, and "9" is after "10".
                     (x => x.SeenAt == Noon, nameof(Visit.SeenAt)), (x => some.Contains(x.SeenAt), nameof(Visit.SeenAt)), (x => x.SeenAt > Noon, nameof(Visit.SeenAt)),
                     (x => x.Seats > 9, nameof(Visit.Seats)), (x => x.Seats + 1 > 9, nameof(Visit.Seats)), (x => x.Total > 9m, nameof(Visit.Total)), (x => x.Price * 2 > 20m, nameof(Visit.Price)),
                     (x => x.Fee == x.Price, nameof(Visit.Price)), (x => x.Stops.Any(stop => stop.Plain == x.Day), nameof(Visit.Day)), (x => x.Stops.Any(stop => stop.Day == stop.Plain), nameof(VisitStop.Day)),
                 })
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition)), filter.ToString());
            Assert.That(refusal!.Message, Does.Contain(named).And.Contain("Cosmos DB has no exact expression"), filter.ToString());
        }
    }

    /// <summary>The SDK writes a number as it is, whatever the client's serializer would make of it.</summary>
    [Test]
    public async Task A_number_the_model_converts_is_compared_as_the_document_holds_it()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false, model => model.Converts<decimal, long>(fee => (long)(fee * 100), cents => cents / 100m));
        await using var _ = scope;
        decimal[] some = [10m, 10.25m];

        Assert.That((await scope.DocumentAsync(rows[4].Id, partition))["fee"]!.GetValue<long>(), Is.EqualTo(1000));
        await AnswersAsync(visits, partition, rows, x => x.Fee == 10m, x => x.Fee != 10m, x => some.Contains(x.Fee), x => x.Fee > 10m, x => x.Fee >= 10.005m, x => !(x.Fee < 10.005m));
    }

    [Test]
    public async Task An_update_writes_a_member_as_its_own_converter_does([Values] bool newtonsoft)
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft);
        await using var _ = scope;
        var id = rows[1].Id;

        Assert.That(await visits.UpdateManyAsync(x => x.Category == partition && x.Id == id && x.Day == DayOfWeek.Monday && x.At < Noon,
            x => new Visit { Day = DayOfWeek.Friday, Until = null, At = Noon, On = Noon, Price = 3.5m, Seats = 7, Paid = true, Fee = 2.5m }), Is.EqualTo(1));

        var document = await scope.DocumentAsync(id, partition);
        Assert.That(document["day"]!.GetValue<string>(), Is.EqualTo("Friday"));
        Assert.That(document["until"], Is.Null);
        Assert.That(document["at"]!.GetValue<long>(), Is.EqualTo(new DateTimeOffset(Noon).ToUnixTimeSeconds()));
        Assert.That(document["on"]!.GetValue<string>(), Is.EqualTo("2026-07-06"));
        Assert.That(document["price"]!.GetValue<long>(), Is.EqualTo(350));
        Assert.That(document["seats"]!.ToString(), Is.EqualTo("7"));
        Assert.That(document["seats"]!.GetValueKind(), Is.EqualTo(newtonsoft ? JsonValueKind.Number : JsonValueKind.String));
        Assert.That(document["paid"]!.GetValue<string>(), Is.EqualTo("Y"));
        Assert.That(document["fee"]!.GetValue<decimal>(), Is.EqualTo(2.5m));

        var read = (await visits.GetFilteredAsync(x => x.Id == id, new QueryOptions<Visit>().Where(x => x.Category == partition))).Single();
        Assert.That((read.Day, read.Until, read.At, read.On, read.Price, read.Seats, read.Paid, read.Fee),
            Is.EqualTo((DayOfWeek.Friday, (DayOfWeek?)null, Noon, (DateTime?)Noon.Date, 3.5m, 7, true, 2.5m)));

        Assert.That(await visits.DeleteManyAsync(x => x.Category == partition && x.Day == DayOfWeek.Friday && x.Price == 3.5m), Is.EqualTo(1));
    }

    [Test]
    public async Task A_few_members_an_upsert_and_a_migration_write_as_the_converters_do()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var row = rows[2];
        (row.Day, row.Price, row.Note, row.KeptAt) = (DayOfWeek.Saturday, 7.25m, null, Noon.AddMilliseconds(400).ToLocalTime());
        await scope.Resolve<IPartialModifyRepository<Visit, string>>().ModifyAsync(row, x => new { x.Day, x.Price, x.Note, x.KeptAt });
        await scope.Resolve<CosmosDefaultUnitOfWork>().CommitAsync();

        var document = await scope.DocumentAsync(row.Id, partition);
        Assert.That((document["day"]!.GetValue<string>(), document["price"]!.GetValue<long>(), document["note"]!.GetValue<string>(), document["keptAt"]!.GetValue<string>()),
            Is.EqualTo(("Saturday", 725L, "none", "2026-07-06T12:00:00Z")));

        // The target is found by the converter's text, or it would be inserted twice.
        var again = new Visit { Id = Guid.NewGuid().ToString("N"), Category = partition, Day = DayOfWeek.Saturday, Price = 7.25m, SeenAt = Noon, KeptAt = Noon };
        var kept = Noon.AddHours(1).ToLocalTime();
        var stored = await scope.Resolve<IUpsertRepository<Visit, string>>().UpsertAsync(again, x => new { x.Day, x.Price }, x => new Visit { Until = DayOfWeek.Sunday, KeptAt = kept });
        Assert.That((stored.Id, stored.Until, stored.KeptAt), Is.EqualTo((row.Id, (DayOfWeek?)DayOfWeek.Sunday, Noon.AddHours(1))));
        Assert.That((await scope.DocumentAsync(row.Id, partition))["keptAt"]!.GetValue<string>(), Is.EqualTo("2026-07-06T13:00:00Z"));

        var builder = new MigrationBuilder();
        builder.For<Visit>(visit => visit.Update(x => x.Category == partition && x.Day == DayOfWeek.Saturday, sets => sets.Set(x => x.Day, DayOfWeek.Tuesday).Set(x => x.Price, 1.5m)));
        await new CosmosMigrationExecutor(scope.Resolve<Database>(), scope.Resolve<CosmosModel>()).ApplyAsync(builder.Operations);
        document = await scope.DocumentAsync(row.Id, partition);
        Assert.That((document["day"]!.GetValue<string>(), document["price"]!.GetValue<long>()), Is.EqualTo(("Tuesday", 150L)));
    }

    /// <summary>A default an attribute declares reaches the documents that predate its member in the form the member reads.</summary>
    [Test]
    public async Task A_new_field_s_default_is_written_as_the_member_is()
    {
        CosmosTestServer.EnsureAvailable();
        const string name = "old_visits";
        var model = new CosmosModelBuilder().Enum<GadgetGrade>().Entity<OldVisit>(entity => entity.Container(name).PartitionKey(x => x.Category)).Build();
        using var client = new CosmosClient(CosmosTestServer.Provider.GetRequiredService<CosmosClient>().Endpoint.ToString(), CosmosTestServer.EmulatorKey, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, RequestTimeout = TimeSpan.FromMinutes(2),
            Serializer = new CosmosEntitySerializer(CosmosEntitySerializer.BuildOptions(model)),
        });
        var database = client.GetDatabase(CosmosTestServer.DatabaseName);
        var container = (await database.CreateContainerIfNotExistsAsync(new ContainerProperties(name, "/category"))).Container;
        await container.CreateItemAsync(new JsonObject { ["id"] = "a", ["category"] = "old" }, new PartitionKey("old"));

        var builder = new MigrationBuilder();
        builder.For<OldVisit>(visit => visit.AddField(x => x.Day).AddField(x => x.Price).AddField(x => x.Grade));
        await new CosmosMigrationExecutor(database, model).ApplyAsync(builder.Operations);

        var read = (await container.ReadItemAsync<OldVisit>("a", new PartitionKey("old"))).Resource;
        var document = (await container.ReadItemAsync<JsonObject>("a", new PartitionKey("old"))).Resource;
        await container.DeleteContainerAsync();
        Assert.That((read.Day, read.Price, read.Grade), Is.EqualTo((DayOfWeek.Friday, 3m, GadgetGrade.Premium)));
        Assert.That((document["day"]!.GetValue<string>(), document["price"]!.GetValue<long>(), document["grade"]!.GetValue<string>()), Is.EqualTo(("Friday", 300L, "Premium")));
    }

    [Test]
    public async Task What_a_patch_would_add_to_the_wrong_form_is_refused()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var id = rows[1].Id;

        foreach (var (update, named) in new (Expression<Func<Visit, Visit>>, string)[]
                 {
                     (x => new Visit { Price = x.Price + 1 }, nameof(Visit.Price)), (x => new Visit { Seats = x.Seats + 1 }, nameof(Visit.Seats)),
                     (x => new Visit { Closed = x.Closed.Append(DayOfWeek.Monday).ToList() }, nameof(Visit.Closed)),
                 })
        {
            var refusal = Assert.ThrowsAsync<NotSupportedException>(() => visits.UpdateManyAsync(x => x.Id == id && x.Category == partition, update));
            Assert.That(refusal!.Message, Does.Contain($"'{named}'").And.Contain("a converter writes").And.Contain("Modify them instead"));
        }
    }

    /// <summary>A query the application runs itself is translated by the SDK, which asks no member's converter.</summary>
    [Test]
    public async Task A_filter_put_on_a_query_of_the_application_s_is_refused_where_a_converter_writes_the_member()
    {
        var (_, _, _, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var own = scope.Container.GetItemLinqQueryable<Visit>();

        foreach (var filter in new Expression<Func<Visit, bool>>[] { x => x.Day == DayOfWeek.Monday, x => x.Fee > 1m && x.Paid, x => x.Price == 1m })
        {
            Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Visit>().Where(filter)), Throws.TypeOf<NotSupportedException>().With.Message.Contains("Read through the repository"), filter.ToString());
        }

        Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Visit>().Where(x => x.Fee > 1m && x.Until == null)), Throws.Nothing);
    }

    [Test]
    public async Task Related_documents_are_found_by_a_key_a_converter_writes()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var notes = scope.Resolve<IAsyncRepository<VisitNote, string>>();
        await notes.AddAsync(new VisitNote { Id = partition + "-n", Category = partition, VisitId = rows[3].Id });
        await scope.Resolve<CosmosDefaultUnitOfWork>().CommitAsync();
        var id = rows[3].Id;

        var read = (await visits.GetFilteredAsync(x => x.Id == id, new QueryOptions<Visit>().Where(x => x.Category == partition).Include(x => x.Notes!))).Single();

        Assert.That(read.Notes!.Select(note => note.Id), Is.EqualTo(new[] { partition + "-n" }));
    }
}
