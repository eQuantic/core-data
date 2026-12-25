using System.Collections.Concurrent;
using System.Text;
using eQuantic.Core.Data.CosmosDb.Extensions;
using eQuantic.Core.Data.CosmosDb.Repository;
using eQuantic.Core.Data.Repository;
using eQuantic.Core.Data.Repository.Options;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;

namespace eQuantic.Core.Data.CosmosDb.Tests;

/// <summary>
///     An include loads the related documents a read of their entity would return, against the Cosmos DB emulator: the
///     global filter runs in the include's own query. The fixture runs its own client, whose handler records every query
///     the SDK sends.
/// </summary>
[TestFixture]
public sealed class CosmosIncludeFilterTests
{
    // The well-known emulator account key (the same for every emulator).
    private const string EmulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SentQueries _sent = new();
    private CosmosClient? _client;
    private ServiceProvider? _provider;
    private IServiceScope? _scope;
    private string _partition = null!;

    // The runs of the test: they share their container with the steps, so a read names them by id.
    private List<string> _runs = [];

    [OneTimeSetUp]
    public void OpenClient()
    {
        CosmosTestServer.EnsureAvailable();
        var shared = CosmosTestServer.Provider.GetRequiredService<CosmosClient>();
        _client = new CosmosClient(shared.Endpoint.ToString(), EmulatorKey, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            Serializer = new CosmosEntitySerializer(
                CosmosEntitySerializer.BuildOptions(CosmosTestServer.Provider.GetRequiredService<CosmosModel>())),
            RequestTimeout = TimeSpan.FromMinutes(2),
            CustomHandlers = { _sent },
        });
    }

    [OneTimeTearDown]
    public void CloseClient() => _client?.Dispose();

    [SetUp]
    public void NewPartition()
    {
        CosmosTestServer.EnsureAvailable();
        _partition = "p" + Guid.NewGuid().ToString("N");
    }

    [TearDown]
    public void CloseScope()
    {
        _scope?.Dispose();
        _provider?.Dispose();
    }

    private void Open(QueryFilters filters)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_client!);
        services.AddSingleton(CosmosTestServer.Provider.GetRequiredService<CosmosModel>());
        services.AddCosmosDatabase("emulator", CosmosTestServer.DatabaseName, _ => { });
        services.AddCosmosRepositories();
        services.AddSingleton(filters);
        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
    }

    private async Task AddAsync<TEntity>(params TEntity[] entities) where TEntity : class, IEntity<string>
    {
        foreach (var entity in entities)
        {
            await _scope!.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, string>>().AddAsync(entity);
        }
    }

    /// <summary>Two runs: one of three shown steps and a secret one, the newest; one whose only step is secret.</summary>
    private async Task SeedAsync(QueryFilters filters)
    {
        Open(filters);
        var (ana, bia) = (new ShapeRunner { Category = _partition, Name = "ana" }, new ShapeRunner { Category = _partition, Name = "bia" });
        var (build, deploy) = (new ShapeRun { Category = _partition, Name = "build" }, new ShapeRun { Category = _partition, Name = "deploy" });
        _runs = [build.Id, deploy.Id];
        await AddAsync(ana, bia);
        await AddAsync(build, deploy);
        await AddAsync(Step(build, "old", 1, ana), Step(build, "middle", 2, bia), Step(build, "new", 3, ana), Step(build, "secret", 4, ana),
            Step(deploy, "secret", 5, bia));
        await _scope!.ServiceProvider.GetRequiredService<CosmosDefaultUnitOfWork>().CommitAsync();
        _sent.Clear();
    }

    private ShapeStep Step(ShapeRun run, string status, int minute, ShapeRunner runner) => new()
    {
        Category = _partition, ShapeRunId = run.Id, Status = status, StartedAt = T0.AddMinutes(minute), RunnerId = runner.Id,
    };

    private static QueryFilters HidingSecrets => new QueryFilters().For<ShapeStep>(step => step.Status != "secret");

    private QueryOptions<ShapeRun> Runs
    {
        get
        {
            var (partition, ids) = (_partition, _runs);
            return new QueryOptions<ShapeRun>().Where(run => run.Category == partition && ids.Contains(run.Id)).OrderBy(run => run.Name);
        }
    }

    private async Task<List<TEntity>> ReadAsync<TEntity>(QueryOptions<TEntity> options) where TEntity : class, IEntity<string> =>
        (await _scope!.ServiceProvider.GetRequiredService<IAsyncRepository<TEntity, string>>().GetAllAsync(options)).ToList();

    private static IEnumerable<string> Statuses(ShapeRun run) => run.Steps!.Select(step => step.Status);

    [Test]
    public async Task A_collection_leaves_out_what_the_global_filter_hides()
    {
        await SeedAsync(HidingSecrets);

        var runs = await ReadAsync(Runs.Include(run => run.Steps));
        Assert.That(_sent.Texts.Any(text => text.Contains("shapeRunId") && text.Contains("secret")), Is.True,
            "the filter runs in the include's own query:\n" + string.Join("\n", _sent.Texts));

        var all = await ReadAsync(Runs.Include(run => run.Steps).IgnoringQueryFilters());

        Assert.That(Statuses(runs[0]), Is.EquivalentTo(new[] { "old", "middle", "new" }));
        Assert.That(runs[1].Name, Is.EqualTo("deploy"), "a run whose every step is hidden is still read");
        Assert.That(runs[1].Steps, Is.Empty);
        Assert.That(all.Select(run => run.Steps!.Count), Is.EqualTo(new[] { 4, 1 }));
    }

    [Test]
    public async Task A_shape_counts_its_skip_and_limit_over_the_documents_the_filter_lets_through()
    {
        await SeedAsync(HidingSecrets);

        var newest = await ReadAsync(Runs.Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));
        var next = await ReadAsync(Runs.Include(run => run.Steps,
            steps => steps.Where(step => step.Status != "old").OrderByDescending(step => step.StartedAt).Skip(1).Take(2)));
        var all = await ReadAsync(Runs.IgnoringQueryFilters()
            .Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(2)));

        Assert.That(Statuses(newest[0]), Is.EqualTo(new[] { "new", "middle" }), "the hidden step takes no place in the limit");
        Assert.That(newest[1].Steps, Is.Empty);
        Assert.That(Statuses(next[0]), Is.EqualTo(new[] { "middle" }));
        Assert.That(Statuses(all[0]), Is.EqualTo(new[] { "secret", "new" }));
    }

    [Test]
    public async Task A_nested_path_is_filtered_at_every_level()
    {
        await SeedAsync(new QueryFilters()
            .For<ShapeStep>(step => step.Status != "secret")
            .For<ShapeRunner>(runner => runner.Name != "bia"));

        var runs = await ReadAsync(Runs.Include("Steps.Runner"));
        var all = await ReadAsync(Runs.Include("Steps.Runner").IgnoringQueryFilters());

        Assert.That(runs[0].Steps!.OrderBy(step => step.StartedAt).Select(step => step.Runner?.Name), Is.EqualTo(new[] { "ana", null, "ana" }),
            "a step whose runner is hidden is read with no runner");
        Assert.That(runs[1].Steps, Is.Empty);
        Assert.That(all[0].Steps!.OrderBy(step => step.StartedAt).Select(step => step.Runner?.Name),
            Is.EqualTo(new[] { "ana", "bia", "ana", "ana" }));
        Assert.That(all[1].Steps!.Select(step => step.Runner?.Name), Is.EqualTo(new[] { "bia" }));
    }

    [Test]
    public async Task A_soft_deleted_document_stays_out()
    {
        Open(new QueryFilters().For<ShapeVersion>(version => version.DeletedAt == null));
        var package = new ShapePackage { Category = _partition, Name = "core" };
        await AddAsync(package);
        await AddAsync(
            new ShapeVersion { Category = _partition, ShapePackageId = package.Id, Label = "live" },
            new ShapeVersion { Category = _partition, ShapePackageId = package.Id, Label = "deleted", DeletedAt = T0 });
        await _scope!.ServiceProvider.GetRequiredService<CosmosDefaultUnitOfWork>().CommitAsync();
        var (partition, id) = (_partition, package.Id);
        var packages = () => new QueryOptions<ShapePackage>().Where(x => x.Category == partition && x.Id == id).Include(x => x.Versions);

        var live = (await ReadAsync(packages())).Single();
        var all = (await ReadAsync(packages().IgnoringQueryFilters())).Single();

        Assert.That(live.Versions!.Select(version => version.Label), Is.EqualTo(new[] { "live" }));
        Assert.That(all.Versions!.Select(version => version.Label), Is.EquivalentTo(new[] { "live", "deleted" }));
    }

    [Test]
    public async Task A_global_filter_that_crosses_a_relation_filters_an_include()
    {
        await SeedAsync(new QueryFilters().For<ShapeStep>(step => step.Runner!.Name != "bia"));

        var plain = await ReadAsync(Runs.Include(run => run.Steps));
        var shaped = await ReadAsync(Runs.Include(run => run.Steps, steps => steps.OrderByDescending(step => step.StartedAt).Take(1)));

        Assert.That(Statuses(plain[0]), Is.EquivalentTo(new[] { "old", "new", "secret" }));
        Assert.That(plain[1].Steps, Is.Empty);
        Assert.That(Statuses(shaped[0]), Is.EqualTo(new[] { "secret" }));
    }

    /// <summary>
    ///     An id is unique within its partition only, and a reference names the id alone: the tenant's global filter is what
    ///     says which of two documents of one id a read may see.
    /// </summary>
    [Test]
    public async Task A_reference_ignores_another_tenants_document_of_the_same_id()
    {
        var partition = _partition;
        Open(new QueryFilters().For<ShapeRunner>(runner => runner.Category == partition));
        var mine = new ShapeRunner { Category = _partition, Name = "mine" };
        var theirs = new ShapeRunner { Id = mine.Id, Category = _partition + "-other", Name = "theirs" };
        var run = new ShapeRun { Category = _partition, Name = "build" };
        await AddAsync(mine, theirs);
        await AddAsync(run);
        var step = Step(run, "ok", 1, mine);
        await AddAsync(step);
        await _scope!.ServiceProvider.GetRequiredService<CosmosDefaultUnitOfWork>().CommitAsync();
        var id = step.Id;
        var steps = () => new QueryOptions<ShapeStep>().Where(x => x.Category == partition && x.Id == id).Include(nameof(ShapeStep.Runner));

        Assert.That((await ReadAsync(steps())).Single().Runner!.Name, Is.EqualTo("mine"));
        Assert.That(async () => await ReadAsync(steps().IgnoringQueryFilters()), Throws.InvalidOperationException);
    }

    /// <summary>Records the body of every query the client sends.</summary>
    private sealed class SentQueries : RequestHandler
    {
        private readonly ConcurrentQueue<string> _texts = new();

        public IReadOnlyList<string> Texts => _texts.ToArray();

        public void Clear() => _texts.Clear();

        public override async Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.Headers["x-ms-documentdb-isquery"] is not null
                && request.Content is { } content)
            {
                using var buffer = new MemoryStream();
                await content.CopyToAsync(buffer, cancellationToken);
                var bytes = buffer.ToArray();
                _texts.Enqueue(Encoding.UTF8.GetString(bytes));
                request.Content = new MemoryStream(bytes);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
