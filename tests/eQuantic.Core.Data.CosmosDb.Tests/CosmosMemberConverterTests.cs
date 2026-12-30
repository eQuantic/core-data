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

    /// <summary>An empty one alone is written as a null, and any other as it is.</summary>
    [JsonConverter(typeof(EmptyAsNullConverter))]
    public string Nickname { get; set; } = "";

    /// <summary>So is a zero.</summary>
    [JsonConverter(typeof(ZeroAsNullConverter))]
    public int Extras { get; set; }

    /// <summary>No date is a zero, which sorts before every date.</summary>
    [JsonConverter(typeof(EndConverter))]
    public DateTime? EndsAt { get; set; }

    /// <summary>The converter refuses the one that no document should hold.</summary>
    [JsonConverter(typeof(VisitStateConverter))]
    public VisitState State { get; set; } = VisitState.Open;

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public short Stars { get; set; }

    [JsonConverter(typeof(TenfoldConverter))]
    public short Rank { get; set; }

    /// <summary>A null is written as a zero, and a zero is read as one.</summary>
    [JsonConverter(typeof(CountConverter))]
    public int? Count { get; set; }

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public long Ticket { get; set; }

    /// <summary>No ratio is less than any other.</summary>
    [JsonConverter(typeof(RatioConverter))]
    public float? Ratio { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public VisitGrade Grade { get; set; }

    [JsonConverter(typeof(EndConverter))]
    public DateTime? StartsAt { get; set; }

    /// <summary>JSON has no infinity as a number, and has one as a text.</summary>
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public double Score { get; set; }

    /// <summary>Written as <see cref="Total" /> is, with the zeros it was given.</summary>
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public decimal? Deposit { get; set; }

    public List<VisitStop> Stops { get; set; } = [];

    [Unmapped, Newtonsoft.Json.JsonIgnore]
    public List<VisitNote>? Notes { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

public enum VisitGrade : byte
{
    Low = 1,
    High = 100,
}

public sealed class CountConverter : JsonConverter<int?>
{
    public override bool HandleNull => true;

    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetInt32();

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options) => writer.WriteNumberValue(value ?? 0);
}

public sealed class RatioConverter : JsonConverter<float?>
{
    public override bool HandleNull => true;

    public override float? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetSingle() is var ratio && ratio < 0 ? null : ratio;

    public override void Write(Utf8JsonWriter writer, float? value, JsonSerializerOptions options) => writer.WriteNumberValue(value ?? -1);
}

public enum VisitState
{
    Unknown,
    Open,
    Closed,
    Lost,
}

public sealed class VisitStateConverter : JsonConverter<VisitState>
{
    public override VisitState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() switch
    {
        "O" => VisitState.Open,
        "C" => VisitState.Closed,
        "L" => VisitState.Lost,
        var other => throw new JsonException($"No state is written '{other}'."),
    };

    public override void Write(Utf8JsonWriter writer, VisitState value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value == VisitState.Unknown ? throw new JsonException("An unknown state is not written.") : value.ToString()[..1]);
}

public sealed class EmptyAsNullConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() ?? "";

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value.Length == 0 ? null : value);
}

public sealed class ZeroAsNullConverter : JsonConverter<int>
{
    public override bool HandleNull => true;

    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType == JsonTokenType.Null ? 0 : reader.GetInt32();

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        if (value == 0)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteNumberValue(value);
        }
    }
}

public sealed class TenfoldConverter : JsonConverter<short>
{
    public override short Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => (short)(reader.GetInt32() / 10);

    public override void Write(Utf8JsonWriter writer, short value, JsonSerializerOptions options) => writer.WriteNumberValue(value * 10);
}

public sealed class EndConverter : JsonConverter<DateTime?>
{
    public override bool HandleNull => true;

    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetInt64() is var seconds && seconds == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value is { } date ? new DateTimeOffset(date).ToUnixTimeSeconds() : 0);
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

    /// <summary>A name.</summary>
    [DefaultValue(nameof(DayOfWeek.Sunday)), JsonConverter(typeof(JsonStringEnumConverter))]
    public DayOfWeek Named { get; set; }

    /// <summary>What the document holds.</summary>
    [DefaultValue("C"), JsonConverter(typeof(VisitStateConverter))]
    public VisitState State { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>A visit whose default is a mistake.</summary>
public sealed class MistypedVisit : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    [DefaultValue("Fridey"), JsonConverter(typeof(JsonStringEnumConverter))]
    public DayOfWeek Weekday { get; set; }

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
            Nickname = index % 3 == 0 ? "" : "k" + index % 3,
            Extras = index % 4,
            EndsAt = index % 3 == 0 ? null : Noon.AddHours(index - 5),
            State = (VisitState)(1 + index % 3),
            Stars = (short)(index % 5),
            Rank = (short)(index % 5),
            Count = index % 4,
            Ticket = index,
            Ratio = index % 4 == 0 ? null : index % 4 * 0.1f,
            Grade = index % 2 == 0 ? VisitGrade.Low : VisitGrade.High,
            StartsAt = index % 4 == 0 ? null : Noon.AddHours(5 - index),
            Score = index % 3 == 0 ? double.PositiveInfinity : index,
            Deposit = index % 2 == 0 ? 10.5m : 9.0m,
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

    /// <summary>A converter may change a few values of its type alone: a document holds those otherwise all the same.</summary>
    [Test]
    public async Task A_value_that_alone_is_written_another_way_is_found_as_it_is_written()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        string[] names = ["", "k1"];
        int[] counts = [0, 2];

        await AnswersAsync(visits, partition, rows,
            x => x.Nickname == "", x => x.Nickname != "", x => names.Contains(x.Nickname), x => !names.Contains(x.Nickname), x => x.Nickname == "k1", x => x.Nickname != "k1",
            x => x.Extras == 0, x => x.Extras != 0, x => counts.Contains(x.Extras), x => !counts.Contains(x.Extras), x => (x.Fee > 10m ? x.Extras : 0) == 0);

        foreach (var filter in new Expression<Func<Visit, bool>>[] { x => x.Extras * 2 < 5, x => x.Extras < 2, x => x.Nickname.StartsWith("k") })
        {
            Assert.That(() => visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition)),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains("Cosmos DB has no exact expression"), filter.ToString());
        }
    }

    /// <summary>A null that a converter writes as a value is a null still: before nothing, after nothing, and what a <c>??</c> replaces.</summary>
    [Test]
    public async Task A_null_written_as_a_value_has_no_order()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var later = Noon.AddDays(1);
        DateTime?[] some = [Noon, null];

        await AnswersAsync(visits, partition, rows,
            x => x.EndsAt < Noon, x => x.EndsAt <= Noon, x => x.EndsAt > Noon, x => x.EndsAt >= Noon.AddMilliseconds(500), x => !(x.EndsAt < Noon), x => !(x.EndsAt > Noon),
            x => (x.EndsAt ?? later) > Noon, x => (x.EndsAt ?? later) <= Noon, x => x.EndsAt == null, x => x.EndsAt != null, x => x.EndsAt == Noon, x => x.EndsAt != Noon,
            x => some.Contains(x.EndsAt), x => !some.Contains(x.EndsAt), x => x.EndsAt.HasValue && x.Day == DayOfWeek.Monday, x => x.Stops.Any(stop => x.EndsAt < Noon));
    }

    [Test]
    public async Task A_choice_is_compared_by_each_of_its_sides()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var today = Noon.Date;

        await AnswersAsync(visits, partition, rows,
            // 00:00 is before noon, whether the document has the day or the choice gives it.
            x => (x.On ?? today) >= Noon, x => (x.On ?? today) < Noon, x => !((x.On ?? today) >= Noon), x => (x.Fee > 10m ? x.On : today) > Noon,
            x => (x.Until ?? DayOfWeek.Friday) > DayOfWeek.Monday, x => (x.Total ?? 9.0m) == 10.5m, x => (x.Total ?? 9.0m) != 9m);
    }

    /// <summary>C# compares a short as an int, and with any number: one past every short, or between two of them, has an answer too.</summary>
    [Test]
    public async Task A_small_number_is_compared_with_a_wider_one()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var (past, two) = (70_000, 2L);
        int[] some = [1, 70_000];

        await AnswersAsync(visits, partition, rows,
            x => x.Stars == 2, x => x.Stars != 2, x => x.Stars == two, x => some.Contains(x.Stars), x => !some.Contains(x.Stars), x => x.Rank == 2, x => x.Rank > 2, x => x.Rank <= two,
            x => x.Rank > 2.5, x => x.Rank >= 2.5, x => x.Rank < 2.5, x => x.Rank <= 2.5, x => !(x.Rank < 2.5), x => some.Contains(x.Rank));
        foreach (var (filter, all) in new (Expression<Func<Visit, bool>>, bool)[]
                 {
                     (x => x.Stars == past, false), (x => x.Stars != past, true), (x => x.Rank < past, true), (x => x.Rank <= past, true), (x => x.Rank > past, false), (x => x.Rank >= -past, true),
                     (x => x.Rank == 2.5, false), (x => x.Rank != 2.5, true),
                 })
        {
            Assert.That((await visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition))).Count(), Is.EqualTo(all ? rows.Count : 0), filter.ToString());
        }
    }

    [Test]
    public async Task An_order_asks_nothing_of_a_member_the_converter_refuses()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;

        await AnswersAsync(visits, partition, rows, x => x.State < VisitState.Closed, x => x.State <= VisitState.Closed, x => x.State > VisitState.Open, x => !(x.State < VisitState.Closed));
        Assert.That(await visits.GetFilteredAsync(x => x.State < VisitState.Open, new QueryOptions<Visit>().Where(x => x.Category == partition)), Is.Empty);
    }

    /// <summary>What a converter writes of a null is a value where it reads it as one: C# over what was read finds the zero.</summary>
    [Test]
    public async Task A_null_that_is_read_as_a_value_is_that_value()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        int?[] some = [0, 3];

        await AnswersAsync(visits, partition, rows, x => x.Count < 2, x => !(x.Count < 2), x => x.Count == 0, x => (x.Count ?? 5) == 0, x => some.Contains(x.Count), x => x.Count != null && x.Fee > 10m);
        Assert.That(await visits.GetFilteredAsync(x => x.Count == null, new QueryOptions<Visit>().Where(x => x.Category == partition)), Is.Empty);
    }

    /// <summary>A long list of floats is one of what the store rounds, which is the null's text no more than a short one's.</summary>
    [Test]
    public async Task A_float_is_one_of_many_beside_a_null_that_is_a_number()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        float?[] many = [.. Enumerable.Range(0, 300).Select(index => (float?)(index * 0.1f))];
        float?[] few = [0.1f, null];

        await AnswersAsync(visits, partition, rows, x => many.Contains(x.Ratio), x => !many.Contains(x.Ratio), x => few.Contains(x.Ratio), x => !few.Contains(x.Ratio), x => x.Ratio < 0.15f, x => x.Ratio == 0.1f);
    }

    /// <summary>A number no member of an enum is, one no whole number is, and none at all have the answer C# gives, or none is given.</summary>
    [Test]
    public async Task A_number_past_what_the_member_can_be_is_still_on_a_side_of_it()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;
        var (limit, none, large, five) = (300, double.NaN, 9007199254740992d, 5d);
        double[] some = [1, double.NaN, 2.5, double.PositiveInfinity];
        double[] scores = [4, double.PositiveInfinity];

        await AnswersAsync(visits, partition, rows, x => (int)x.Grade < limit && x.Fee > 10m, x => (int)x.Grade != limit && x.Fee > 10m, x => (int)x.Grade < 100, x => x.Rank != none && x.Fee > 10m, x => some.Contains(x.Rank),
            x => x.Score == double.PositiveInfinity, x => x.Score != double.PositiveInfinity, x => scores.Contains(x.Score), x => x.Score == 4,
            x => x.Ticket == five, x => x.Rank < double.PositiveInfinity && x.Fee > 10m, x => x.Rank > double.NegativeInfinity && x.Fee > 10m);
        foreach (var filter in new Expression<Func<Visit, bool>>[] { x => (int)x.Grade > limit, x => (int)x.Grade == limit, x => x.Rank == none, x => x.Rank > double.PositiveInfinity })
        {
            Assert.That(await visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition)), Is.Empty, filter.ToString());
        }

        foreach (var filter in new Expression<Func<Visit, bool>>[] { x => x.Rank > none, x => x.Ticket == large })
        {
            Assert.That(() => visits.GetFilteredAsync(filter, new QueryOptions<Visit>().Where(x => x.Category == partition)), Throws.TypeOf<NotSupportedException>(), filter.ToString());
        }
    }

    [Test]
    public async Task Two_members_whose_nulls_are_values_are_in_no_order()
    {
        var (visits, partition, rows, scope) = await VisitingAsync(newtonsoft: false);
        await using var _ = scope;

        await AnswersAsync(visits, partition, rows, x => x.StartsAt < x.EndsAt, x => !(x.StartsAt < x.EndsAt), x => x.Stops.Any(stop => x.StartsAt < x.EndsAt), x => x.StartsAt == x.EndsAt, x => x.StartsAt != x.EndsAt);
    }

    /// <summary>
    ///     What a converter drops of a date, by converters that move it, that read it with no kind, and that round it, over what each is
    ///     known to do. In Casablanca the clock was UTC's all through 2001, and is an hour off now.
    /// </summary>
    [Test]
    public void What_a_converter_rounds_of_a_date_is_told_in_every_zone([Values("Asia/Singapore", "America/New_York", "Asia/Kolkata", "Africa/Casablanca", "Pacific/Auckland", "UTC")] string zone,
        [Values] DateTimeKind kind)
    {
        Assume.That(!OperatingSystem.IsWindows(), "the zone of a process is a variable of its environment elsewhere alone");
        var forms = CosmosStoredForms.Of(new CosmosEntitySerializer(CosmosEntitySerializer.BuildOptions(null)));
        var before = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
            foreach (var ticks in new[] { 0, 1, TimeSpan.TicksPerSecond / 2, TimeSpan.TicksPerSecond * 29, TimeSpan.TicksPerSecond * 31, TimeSpan.TicksPerMinute * 30, TimeSpan.TicksPerHour * 4, TimeSpan.TicksPerHour * 20 - 1 })
            {
                var date = new DateTime(2026, 7, 6, 0, 0, 0, kind).AddTicks(ticks);
                var moment = date.ToUniversalTime();
                Assert.Multiple(() =>
                {
                    Assert.That(Kept(nameof(Kinds.Clock), date), Is.EqualTo(date.Ticks % TimeSpan.TicksPerSecond == 0 ? 0 : -1), $"the local clock of {date:O}");
                    Assert.That(Kept(nameof(Kinds.Day), date), Is.EqualTo(moment.TimeOfDay == TimeSpan.Zero ? 0 : -1), $"the day in UTC of {date:O}");
                    Assert.That(Kept(nameof(Kinds.Minute), date), Is.EqualTo(Math.Sign(NearestMinuteConverter.Of(moment).Ticks - moment.Ticks)), $"the nearest minute of {date:O}");
                    Assert.That(Kept(nameof(Kinds.Nearest), date), Is.EqualTo(Math.Sign(NearestDayConverter.Of(moment).Ticks - moment.Ticks)), $"the nearest day in UTC of {date:O}");
                    Assert.That(Kept(nameof(Kinds.Hour), date), Is.EqualTo(moment.Ticks % TimeSpan.TicksPerHour == 0 ? 0 : 1), $"the hour that ends after {date:O}");
                });
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", before);
            TimeZoneInfo.ClearCachedData();
        }

        int Kept(string member, DateTime date) => forms.Kept(typeof(Kinds).GetProperty(member)!, date);
    }

    private sealed class Kinds
    {
        [JsonConverter(typeof(LocalClockConverter))]
        public DateTime Clock { get; set; }

        [JsonConverter(typeof(MomentDayConverter))]
        public DateTime Day { get; set; }

        [JsonConverter(typeof(NearestMinuteConverter))]
        public DateTime Minute { get; set; }

        [JsonConverter(typeof(NearestDayConverter))]
        public DateTime Nearest { get; set; }

        [JsonConverter(typeof(NextHourConverter))]
        public DateTime Hour { get; set; }
    }

    private abstract class TextOfDateConverter(string format, Func<DateTime, DateTime> kept) : JsonConverter<DateTime>
    {
        // Read as it is written, with no kind.
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            DateTime.ParseExact(reader.GetString()!, format, System.Globalization.CultureInfo.InvariantCulture);

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(kept(value).ToString(format, System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class LocalClockConverter() : TextOfDateConverter("yyyy-MM-dd HH:mm:ss", date => date.ToLocalTime());

    private sealed class MomentDayConverter() : TextOfDateConverter("yyyy-MM-dd", date => date.ToUniversalTime());

    private sealed class NearestMinuteConverter() : TextOfDateConverter("yyyy-MM-dd HH:mm", date => Of(date.ToUniversalTime()))
    {
        public static DateTime Of(DateTime date) => new((date.Ticks + TimeSpan.TicksPerMinute / 2) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, date.Kind);
    }

    private sealed class NearestDayConverter() : TextOfDateConverter("yyyy-MM-dd", date => Of(date.ToUniversalTime()))
    {
        public static DateTime Of(DateTime date) => date.AddHours(12).Date;
    }

    private sealed class NextHourConverter() : TextOfDateConverter("yyyy-MM-dd HH", date => new DateTime((date.ToUniversalTime().Ticks + TimeSpan.TicksPerHour - 1) / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour));

    /// <summary>
    ///     Which side of a date the converter leaves it on is told by the clock where it writes the clock, and by the moment where it
    ///     writes that, wherever the machine is: a guess is wrong for a part of the day, east of UTC or west.
    /// </summary>
    [Test]
    public void What_a_converter_drops_of_a_date_is_told_in_every_zone([Values("Asia/Singapore", "America/New_York", "Europe/London", "UTC")] string zone,
        [Values] DateTimeKind kind, [Values(0, 1, 6, 12, 20, 23)] int hour)
    {
        Assume.That(!OperatingSystem.IsWindows(), "the zone of a process is a variable of its environment elsewhere alone");
        var forms = CosmosStoredForms.Of(new CosmosEntitySerializer(CosmosEntitySerializer.BuildOptions(null)));
        var (day, second) = (typeof(Visit).GetProperty(nameof(Visit.On))!, typeof(Visit).GetProperty(nameof(Visit.At))!);
        var before = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
            var date = new DateTime(2026, 7, 6, hour, 0, 0, kind);

            Assert.That(forms.Kept(day, date), Is.EqualTo(hour == 0 ? 0 : -1), "the day");
            Assert.That(forms.Kept(second, date), Is.Zero, "the second");
            Assert.That(forms.Kept(second, date.AddMilliseconds(500)), Is.EqualTo(-1), "half a second after it");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", before);
            TimeZoneInfo.ClearCachedData();
        }
    }

    private sealed class Logged
    {
        [Newtonsoft.Json.JsonConverter(typeof(NewtonsoftDayConverter))]
        public DateTime At { get; set; }
    }

    [Test]
    public void An_attribute_of_the_other_library_says_nothing([Values] bool closed)
    {
        // A context made for the application's types alone writes none of ours, and is of System.Text.Json as well.
        var resolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
        var forms = CosmosStoredForms.Of(new CosmosEntitySerializer(closed ? new JsonSerializerOptions { TypeInfoResolver = new OfSystemAlone(resolver) } : new JsonSerializerOptions()));
        var at = typeof(Logged).GetProperty(nameof(Logged.At))!;

        Assert.That(forms.Of(at), Is.EqualTo(CosmosStoredForm.Date));
        Assert.That(forms.Json(at, Noon), Is.EqualTo("\"2026-07-06T12:00:00Z\""));
    }

    private sealed class OfSystemAlone(System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver inner) : System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver
    {
        public System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true ? inner.GetTypeInfo(type, options) : null;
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
        builder.For<Visit>(visit => visit.Update(x => x.Category == partition && x.Day == DayOfWeek.Saturday, sets => sets.Set(x => x.Day, DayOfWeek.Tuesday).Set(x => x.Price, 1.5m)
            // C# widens the member to the value's type.
            .Set(x => x.Rank, 4).Set(x => (DateTimeOffset)x.KeptAt, new DateTimeOffset(Noon).ToOffset(TimeSpan.FromHours(3)))));
        await new CosmosMigrationExecutor(scope.Resolve<Database>(), scope.Resolve<CosmosModel>()).ApplyAsync(builder.Operations);
        document = await scope.DocumentAsync(row.Id, partition);
        Assert.That((document["day"]!.GetValue<string>(), document["price"]!.GetValue<long>(), document["rank"]!.GetValue<int>(), document["keptAt"]!.GetValue<string>()),
            Is.EqualTo(("Tuesday", 150L, 40, "2026-07-06T12:00:00Z")));

        // A half that is written to a whole number would be another number, and no one would know.
        var halved = new MigrationBuilder();
        halved.For<Visit>(visit => visit.Update(x => x.Category == partition, sets => sets.Set(x => x.Stars, 2.5)));
        Assert.That(() => new CosmosMigrationExecutor(scope.Resolve<Database>(), scope.Resolve<CosmosModel>()).ApplyAsync(halved.Operations),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("gives 'Stars' 2.5"));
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
        builder.For<OldVisit>(visit => visit.AddField(x => x.Day).AddField(x => x.Price).AddField(x => x.Grade).AddField(x => x.Named).AddField(x => x.State));
        await new CosmosMigrationExecutor(database, model).ApplyAsync(builder.Operations);

        var read = (await container.ReadItemAsync<OldVisit>("a", new PartitionKey("old"))).Resource;
        var document = (await container.ReadItemAsync<JsonObject>("a", new PartitionKey("old"))).Resource;
        await container.DeleteContainerAsync();
        Assert.That((read.Day, read.Price, read.Grade, read.Named, read.State), Is.EqualTo((DayOfWeek.Friday, 3m, GadgetGrade.Premium, DayOfWeek.Sunday, VisitState.Closed)));
        Assert.That((document["day"]!.GetValue<string>(), document["price"]!.GetValue<long>(), document["grade"]!.GetValue<string>()), Is.EqualTo(("Friday", 300L, "Premium")));
    }

    /// <summary>A default no member would read is not written to every document there is.</summary>
    [Test]
    public void A_default_the_converter_does_not_read_is_refused()
    {
        CosmosTestServer.EnsureAvailable();
        var model = new CosmosModelBuilder().Entity<MistypedVisit>(entity => entity.Container(CosmosTestServer.ContainerName).PartitionKey(x => x.Category)).Build();
        var builder = new MigrationBuilder();
        builder.For<MistypedVisit>(visit => visit.AddField(x => x.Weekday));

        Assert.That(() => new CosmosMigrationExecutor(CosmosTestServer.Provider.GetRequiredService<Database>(), model).ApplyAsync(builder.Operations),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("gives 'Weekday' 'Fridey', which the converter of the member does not read"));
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
        var local = Noon.ToLocalTime();
        DateTime[] some = [Noon, DateTime.SpecifyKind(Noon, DateTimeKind.Unspecified)];

        foreach (var filter in new Expression<Func<Visit, bool>>[]
                 {
                     x => x.Day == DayOfWeek.Monday, x => x.Fee > 1m && x.Paid, x => x.Price == 1m, x => x.Price * 2 > 20m, x => x.Fee == x.Price, x => !(x.Fee > x.Price),
                     x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday, x => x.Day > x.Until, x => x.Note == null, x => x.Nickname.Trim() == "a", x => x.Stops.Any(stop => stop.Day == DayOfWeek.Monday),
                     // The SDK gives a local date its offset, and knows no null among the zeros nor a text among the numbers.
                     x => x.KeptAt >= local, x => some.Contains(x.KeptAt), x => x.StartsAt < x.EndsAt, x => x.Stops.Any(stop => x.StartsAt < x.EndsAt), x => x.Total == x.Deposit,
                 })
        {
            Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Visit>().Where(filter)), Throws.TypeOf<NotSupportedException>().With.Message.Contains("Read through the repository"), filter.ToString());
        }

        foreach (var filter in new Expression<Func<Visit, bool>>[] { x => x.Fee > 1m && x.Until == null, x => x.KeptAt >= Noon, x => x.KeptAt >= Noon.AddMilliseconds(500), x => x.Day == x.Until, x => x.Seats == x.Seats, x => x.StartsAt == x.EndsAt })
        {
            Assert.That(() => own.ApplyQueryOptions(new QueryOptions<Visit>().Where(filter)), Throws.Nothing, filter.ToString());
        }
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
