using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.CosmosDb.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using eQuantic.Core.Data.Repository.Read;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Converters;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>A signal whose dates the model keeps as ticks.</summary>
public sealed class Signal : IEntity<string>
{
    public string Id { get; set; } = "";

    public string Category { get; set; } = "";

    public int Weight { get; set; }

    public DateTimeOffset SentAt { get; set; }

    public DateTimeOffset? SeenAt { get; set; }

    public Urgency Urgency { get; set; }

    public Urgency? Raised { get; set; }

    /// <summary>As its label, where the type's other members are numbers.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DayOfWeek Day { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DayOfWeek? Until { get; set; }

    /// <summary>As a text, and not the one of <see cref="Day" />.</summary>
    [JsonConverter(typeof(InitialsConverter))]
    public DayOfWeek Short { get; set; }

    public DateTime NotedAt { get; set; }

    /// <summary>With an attribute that the serializer of another library reads.</summary>
    [Newtonsoft.Json.JsonConverter(typeof(IsoDateTimeConverter))]
    public DateTime LoggedAt { get; set; }

    /// <summary>A field, which the SDK's own serializer writes.</summary>
    public int Level;

    public DateTime? KeptAt { get; set; }

    /// <summary>The model keeps a set of codes as one text.</summary>
    public HashSet<string>? Codes { get; set; }

    public string GetKey() => Id;

    public void SetKey(string key) => Id = key;
}

/// <summary>An enum that the serializer the SDK brings writes as its label, and System.Text.Json as its number.</summary>
[Newtonsoft.Json.JsonConverter(typeof(StringEnumConverter))]
public enum Urgency
{
    Low,
    High,
}

[JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
public sealed class Tally
{
    public string Name { get; set; } = "";

    public decimal? Total { get; set; }
}

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class ReadTally
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal Total { get; set; }
}

/// <summary>The three first letters of a day.</summary>
public sealed class InitialsConverter : JsonConverter<DayOfWeek>
{
    public override DayOfWeek Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var initials = reader.GetString()!;
        return Enum.GetValues<DayOfWeek>().Single(day => day.ToString().StartsWith(initials, StringComparison.Ordinal));
    }

    public override void Write(Utf8JsonWriter writer, DayOfWeek value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString()[..3]);
}

/// <summary>Every date in UTC, one that says no zone being of an office that is not where the machine is.</summary>
public sealed class OfficeDateConverter : JsonConverter<DateTime>
{
    private static readonly TimeZoneInfo Office = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteStringValue(
        value == DateTime.MinValue ? throw new ArgumentOutOfRangeException(nameof(value), "No office was open then.") :
        value.Kind == DateTimeKind.Utc ? value : TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), Office));
}

/// <summary>A filter that computes over documents another serializer writes than the provider's own over the suite's model.</summary>
[TestFixture]
public sealed class CosmosClientSerializerTests
{
    private static readonly DateTimeOffset Noon = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(IAsyncRepository<Signal, string> Signals, string Partition, List<Signal> Rows, IAsyncDisposable Scope)> ReadingAsync(Action<CosmosClientOptions, CosmosModel> serializer, Action<CosmosModelBuilder> converts)
    {
        CosmosTestServer.EnsureAvailable();
        void Model(CosmosModelBuilder builder)
        {
            converts(builder);
            builder.Entity<Signal>(entity => entity.Container(CosmosTestServer.ContainerName).PartitionKey(x => x.Category));
        }

        var model = new CosmosModelBuilder();
        Model(model);
        var options = new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, RequestTimeout = TimeSpan.FromMinutes(2) };
        serializer(options, model.Build());
        var services = new ServiceCollection();
        services.AddSingleton(_ => new CosmosClient(CosmosTestServer.Provider.GetRequiredService<CosmosClient>().Endpoint.ToString(), CosmosTestServer.EmulatorKey, options));
        services.AddCosmosDatabase("emulator", CosmosTestServer.DatabaseName, Model);
        services.AddCosmosRepositories();
        var provider = services.BuildServiceProvider();
        var scope = provider.CreateAsyncScope();

        var partition = "p" + Guid.NewGuid().ToString("N");
        var rows = Enumerable.Range(0, 12).Select(index => new Signal
        {
            Id = $"{partition}-{index:D2}",
            Category = partition,
            Weight = index % 4,
            SentAt = Noon.AddHours(index % 5 - 2),
            SeenAt = index % 3 == 0 ? null : Noon.AddHours(index % 4 - 1),
            Urgency = (Urgency)(index % 2),
            Day = (DayOfWeek)(index % 4),
            Short = (DayOfWeek)(index % 3),
            LoggedAt = Noon.UtcDateTime.AddHours(index % 3).AddMilliseconds(index % 2 * 500),
            Level = index % 3,
            NotedAt = Noon.UtcDateTime.AddHours(index - 8),
            KeptAt = index % 3 == 0 ? null : Noon.UtcDateTime.AddHours(index % 3 == 1 ? 0 : -5.5).AddMinutes(index / 3 * 30),
            Until = index % 3 == 0 ? null : (DayOfWeek)(index % 5),
            Raised = (index % 3) switch { 0 => null, 1 => Urgency.Low, _ => Urgency.High },
        }).ToList();
        var signals = scope.ServiceProvider.GetRequiredService<IAsyncRepository<Signal, string>>();
        foreach (var row in rows)
        {
            await signals.AddAsync(row);
        }

        await scope.ServiceProvider.GetRequiredService<CosmosDefaultUnitOfWork>().CommitAsync();
        return (signals, partition, rows, provider);
    }

    private static async Task AnswersAsync(IAsyncRepository<Signal, string> signals, string partition, List<Signal> rows, params (Expression<Func<Signal, bool>> Filter, Func<Signal, bool> InMemory)[] filters)
    {
        foreach (var (filter, expected) in filters)
        {
            var found = await signals.GetFilteredAsync(filter, new QueryOptions<Signal>().Where(x => x.Category == partition));
            Assert.That(found.Select(row => row.Id).Order(), Is.EqualTo(rows.Where(expected).Select(row => row.Id).Order()).And.Not.Empty, filter.ToString());
        }
    }

    /// <summary>What the model converts, the SDK compares as the document holds it: ticks order as their dates do.</summary>
    [Test]
    public async Task A_date_the_model_converts_is_compared_as_the_document_holds_it()
    {
        var (signals, partition, rows, scope) = await ReadingAsync(
            (options, model) => options.Serializer = new CosmosEntitySerializer(CosmosEntitySerializer.BuildOptions(model)),
            model => model.Converts<DateTimeOffset, long>(at => at.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero))
                .Converts<HashSet<string>, string>(codes => string.Join(',', codes), text => new HashSet<string>(text.Split(','))));
        await using var _ = scope;
        DateTimeOffset[] some = [Noon, Noon.AddHours(1)];

        await AnswersAsync(signals, partition, rows,
            (x => x.SentAt >= Noon, x => x.SentAt >= Noon), (x => x.SentAt == Noon, x => x.SentAt == Noon), (x => some.Contains(x.SentAt), x => some.Contains(x.SentAt)),
            (x => x.LoggedAt.AddHours(1) > Noon.UtcDateTime.AddHours(2), x => x.LoggedAt.AddHours(1) > Noon.UtcDateTime.AddHours(2)), (x => x.LoggedAt > Noon.UtcDateTime, x => x.LoggedAt > Noon.UtcDateTime),
            (x => x.SentAt >= Noon && x.Weight * 2 > 2, x => x.SentAt >= Noon && x.Weight * 2 > 2),
            (x => (x.SeenAt ?? x.SentAt) == Noon, x => (x.SeenAt ?? x.SentAt) == Noon), (x => some.Contains(x.SeenAt ?? x.SentAt), x => some.Contains(x.SeenAt ?? x.SentAt)),
            (x => (x.Until ?? x.Day) == x.Day, x => (x.Until ?? x.Day) == x.Day), (x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday, x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday),
            (x => (x.Weight > 1 ? x.Day : DayOfWeek.Monday) == DayOfWeek.Monday, x => (x.Weight > 1 ? x.Day : DayOfWeek.Monday) == DayOfWeek.Monday),
            (x => x.SentAt.AddDays(1) > Noon.AddDays(1), x => x.SentAt.AddDays(1) > Noon.AddDays(1)), (x => (x.SeenAt ?? x.SentAt) > Noon, x => (x.SeenAt ?? x.SentAt) > Noon),
            (x => (x.Weight > 1 ? x.SentAt == Noon : x.Weight * 2 == 2), x => x.Weight > 1 ? x.SentAt == Noon : x.Weight * 2 == 2));

        foreach (var (filter, named) in new (Expression<Func<Signal, bool>>, string)[]
                 {
                     (x => x.SentAt.Year == x.Weight, nameof(Signal.SentAt)), (x => (x.Until ?? x.Day) > x.Day, nameof(Signal.Until)),
                     (x => x.Day == x.Short, nameof(Signal.Day)), (x => x.Day != x.Short, nameof(Signal.Day)), (x => (x.Until ?? x.Short) == x.Day, nameof(Signal.Short)),
                     (x => x.Codes!.Count > 1, nameof(Signal.Codes)), (x => !(x.Codes!.Count() * 2 > 3), nameof(Signal.Codes)),
                 })
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => signals.GetFilteredAsync(filter, new QueryOptions<Signal>().Where(x => x.Category == partition)), filter.ToString());
            Assert.That(refusal!.Message, Does.Contain(named).And.Contain("Cosmos DB has no exact expression"), filter.ToString());
        }
    }

    /// <summary>A number its class has written as a text is no number to a filter.</summary>
    [Test]
    public void A_number_its_class_writes_as_a_text_is_known_as_one()
    {
        CosmosTestServer.EnsureAvailable();
        var forms = CosmosStoredForms.Of(CosmosTestServer.Provider.GetRequiredService<CosmosClient>());

        Assert.That(forms.Of(typeof(Tally).GetProperty(nameof(Tally.Total))!), Is.EqualTo(CosmosStoredForm.Other));
        Assert.That(forms.Of(typeof(Tally).GetProperty(nameof(Tally.Name))!), Is.EqualTo(CosmosStoredForm.Value));
        Assert.That(forms.Of(typeof(ReadTally).GetProperty(nameof(ReadTally.Total))!), Is.EqualTo(CosmosStoredForm.Value), "it is read from a text, and written as a number");
    }

    /// <summary>A serializer that writes the application's types alone cannot be asked with one of ours: an attribute is taken as read.</summary>
    [Test]
    public void A_serializer_of_the_application_s_types_alone_reads_the_attributes_it_may()
    {
        var known = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
        var options = new JsonSerializerOptions { TypeInfoResolver = new Known(known) };
        using var client = new CosmosClient("https://localhost:8081", CosmosTestServer.EmulatorKey, new CosmosClientOptions { Serializer = new CosmosEntitySerializer(options) });
        var forms = CosmosStoredForms.Of(client);

        Assert.That(forms.Of(typeof(Signal).GetProperty(nameof(Signal.Day))!), Is.EqualTo(CosmosStoredForm.Label));
        Assert.That(forms.Of(typeof(Signal).GetProperty(nameof(Signal.Weight))!), Is.EqualTo(CosmosStoredForm.Value));
        Assert.That(() => forms.Of(typeof(Signal).GetField(nameof(Signal.Level))!), Throws.TypeOf<NotSupportedException>().With.Message.Contains("is a field"));
    }

    private sealed class Known(System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver inner) : System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver
    {
        public System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true ? inner.GetTypeInfo(type, options) : null;
    }

    /// <summary>A date of the application's is what the serializer would write of it, whether a filter computes from the member or not.</summary>
    [Test]
    public async Task A_date_is_the_one_a_serializer_that_moves_it_writes([Values] DateTimeKind kind)
    {
        var (signals, partition, rows, scope) = await ReadingAsync((options, model) =>
        {
            var json = CosmosEntitySerializer.BuildOptions(model);
            json.Converters.Add(new OfficeDateConverter());
            options.Serializer = new CosmosEntitySerializer(json);
        }, _ => { });
        await using var _ = scope;
        var value = DateTime.SpecifyKind(Noon.UtcDateTime, kind);
        var written = kind == DateTimeKind.Utc ? value : Noon.UtcDateTime.AddHours(-5.5);
        DateTime[] some = [value, value.AddMinutes(30)];
        DateTime[] same = [written, written.AddMinutes(30)];

        await AnswersAsync(signals, partition, rows,
            (x => x.NotedAt >= value, x => x.NotedAt >= written), (x => x.KeptAt == value.AddMinutes(30), x => x.KeptAt == written.AddMinutes(30)), (x => some.Contains(x.KeptAt!.Value), x => x.KeptAt is { } kept && same.Contains(kept)),
            (x => x.NotedAt.AddHours(1) >= value, x => x.NotedAt.AddHours(1) >= written), (x => x.NotedAt.AddHours(x.Weight) >= value, x => x.NotedAt.AddHours(x.Weight) >= written),
            (x => (x.KeptAt ?? x.NotedAt) < value, x => (x.KeptAt ?? x.NotedAt) < written), (x => (x.KeptAt ?? value) >= x.NotedAt, x => (x.KeptAt ?? written) >= x.NotedAt),
            (x => x.NotedAt > DateTime.MinValue, x => true), (x => x.NotedAt.AddHours(x.Weight) < DateTime.MaxValue, x => true),
            (x => x.NotedAt.Date == value.Date, x => x.NotedAt.Date == Noon.UtcDateTime.Date));
    }

    /// <summary>A client the application made without a serializer writes with the SDK's own, which is asked what it writes.</summary>
    [Test]
    public async Task What_the_SDK_s_own_serializer_writes_is_what_a_filter_computes_with()
    {
        var (signals, partition, rows, scope) = await ReadingAsync(
            (options, _) => options.SerializerOptions = new CosmosSerializationOptions { PropertyNamingPolicy = CosmosPropertyNamingPolicy.CamelCase }, _ => { });
        await using var _ = scope;

        await AnswersAsync(signals, partition, rows,
            (x => (x.Raised ?? x.Urgency) == Urgency.High, x => (x.Raised ?? x.Urgency) == Urgency.High), (x => (x.Raised ?? Urgency.Low) != Urgency.Low, x => (x.Raised ?? Urgency.Low) != Urgency.Low),
            (x => x.Level * 2 > 3, x => x.Level * 2 > 3), (x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday, x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday),
            (x => x.SentAt.AddHours(1) > Noon, x => x.SentAt.AddHours(1) > Noon), (x => x.SentAt >= Noon, x => x.SentAt >= Noon), (x => x.Weight * 2 > 2, x => x.Weight * 2 > 2));
    }
}
