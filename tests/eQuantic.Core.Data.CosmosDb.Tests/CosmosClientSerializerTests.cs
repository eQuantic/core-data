using System.Linq.Expressions;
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
            model => model.Converts<DateTimeOffset, long>(at => at.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero)));
        await using var _ = scope;
        DateTimeOffset[] some = [Noon, Noon.AddHours(1)];

        await AnswersAsync(signals, partition, rows,
            (x => x.SentAt >= Noon, x => x.SentAt >= Noon), (x => x.SentAt == Noon, x => x.SentAt == Noon), (x => some.Contains(x.SentAt), x => some.Contains(x.SentAt)),
            (x => x.SentAt >= Noon && x.Weight * 2 > 2, x => x.SentAt >= Noon && x.Weight * 2 > 2),
            (x => (x.SeenAt ?? x.SentAt) == Noon, x => (x.SeenAt ?? x.SentAt) == Noon), (x => some.Contains(x.SeenAt ?? x.SentAt), x => some.Contains(x.SeenAt ?? x.SentAt)),
            (x => (x.Until ?? x.Day) == x.Day, x => (x.Until ?? x.Day) == x.Day),
            (x => (x.Weight > 1 ? x.SentAt == Noon : x.Weight * 2 == 2), x => x.Weight > 1 ? x.SentAt == Noon : x.Weight * 2 == 2));

        foreach (var (filter, member) in new (Expression<Func<Signal, bool>>, string)[]
                 {
                     (x => x.SentAt.AddDays(1) > Noon, nameof(Signal.SentAt)), (x => (x.Until ?? DayOfWeek.Monday) == DayOfWeek.Monday, nameof(Signal.Until)),
                     (x => (x.Weight > 1 ? x.Day : DayOfWeek.Monday) == DayOfWeek.Monday, nameof(Signal.Day)), (x => (x.Until ?? x.Day) > x.Day, nameof(Signal.Until)),
                 })
        {
            var refusal = Assert.CatchAsync<NotSupportedException>(() => signals.GetFilteredAsync(filter, new QueryOptions<Signal>().Where(x => x.Category == partition)), filter.ToString());
            Assert.That(refusal!.Message, Does.Contain($"'{member}'"), filter.ToString());
        }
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
            (x => x.SentAt.AddHours(1) > Noon, x => x.SentAt.AddHours(1) > Noon), (x => x.SentAt >= Noon, x => x.SentAt >= Noon), (x => x.Weight * 2 > 2, x => x.Weight * 2 > 2));
    }
}
