using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using eQuantic.Core.Data.TestInfrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace eQuantic.Core.Data.MongoDb.Tests;

/// <summary>
///     A real replica set of <c>mongod</c>, in one container, whose secondaries have stopped copying the primary's writes
///     and still answer reads: secondaries that lag, for as long as a test takes. The server's own fail point stops them
///     (<c>stopReplProducer</c>, which its test commands enable), since a member delayed by configuration is one a driver
///     never reads from. What the primary writes meanwhile is on the primary alone, and is gone when it is lost
///     (<see cref="FailOverAsync" />). The nodes listen on the ports they are published on, so the names the set gives its
///     members reach them from the test as from each other.
/// </summary>
/// <param name="voting">
///     Whether the secondaries vote. When they do not, the primary is the majority. When they do, no write is acknowledged
///     by one while they lag.
/// </param>
/// <param name="secondaries">How many secondaries it has. With two or more that vote, one is elected when the primary is lost.</param>
internal sealed class MongoLaggingReplicaSet(bool voting, int secondaries = 1) : IAsyncDisposable
{
    private readonly List<MongoClient> _clients = [];
    private IContainer? _container;
    private Exception? _startupError;
    private int _primary;
    private int[] _secondaries = [];
    private Dictionary<int, MongoClient> _nodes = []; // Made once: a test asks one node while its migration asks others.

    /// <summary>Starts the set; a failure is kept for <see cref="EnsureAvailable" />, as the shared server's is.</summary>
    public async Task StartAsync()
    {
        try
        {
            var ports = FreePorts(1 + secondaries);
            (_primary, _secondaries) = (ports[0], ports[1..]);
            _nodes = ports.ToDictionary(port => port, port =>
                Keep(new MongoClient($"mongodb://127.0.0.1:{port}/?directConnection=true&w=1&readPreference=primaryPreferred")));
            // Nodes with little in them; flow control would slow the primary down to a voter that lags.
            const string options = "--replSet rs0 --bind_ip_all --oplogSize 50 --wiredTigerCacheSizeGB 0.25 " +
                                   "--setParameter enableFlowControl=false --setParameter enableTestCommands=1";
            var nodes = ports.Select(port =>
                $"mkdir -p /data/{port}; mongod --dbpath /data/{port} --port {port} {options} & echo $! > /data/{port}.pid; ");
            _container = ports.Aggregate(new ContainerBuilder().WithImage("mongo:7.0"), (builder, port) => builder.WithPortBinding(port, port))
                .WithEntrypoint("bash", "-c")
                .WithCommand(string.Concat(nodes) + "wait")
                .Build();
            await _container.StartAsync();

            var deadline = DateTime.UtcNow.AddSeconds(60);
            foreach (var port in ports)
            {
                await UntilAsync(port, _ => true, deadline);
            }

            var electable = voting && secondaries > 1;
            await Direct(_primary).GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("replSetInitiate", new BsonDocument
            {
                { "_id", "rs0" },
                {
                    "members", new BsonArray(ports.Select((port, index) => new BsonDocument
                    {
                        { "_id", index }, { "host", $"127.0.0.1:{port}" },
                        { "priority", index == 0 || electable ? 1 : 0 }, { "votes", index == 0 || voting ? 1 : 0 },
                    }))
                },
            }));
            await StepUpAsync(_primary, deadline);
            foreach (var port in _secondaries)
            {
                await UntilAsync(port, hello => hello.GetValue("secondary", false).ToBoolean(), deadline);
            }

            await LagAsync();
        }
        catch (Exception exception)
        {
            _startupError = await TestDatabase.DescribeAsync(_container, exception);
        }
    }

    /// <summary>Skips the calling test, or fails it where databases are required, when the set did not start.</summary>
    public void EnsureAvailable() => TestDatabase.EnsureStarted("The MongoDB replica set", _startupError);

    /// <summary>A client that knows every node, as an application's does.</summary>
    /// <param name="options">The connection string's options, such as <c>readPreference=secondary</c>, or none.</param>
    /// <param name="sent">
    ///     Told of every command the client sends, and whether the primary got it; or <c>null</c>. The <c>isMaster</c> the
    ///     driver opens a connection with is not one of them.
    /// </param>
    public MongoClient Client(string options, Action<BsonDocument, bool>? sent = null)
    {
        var settings = MongoClientSettings.FromConnectionString(
            $"mongodb://{string.Join(',', _secondaries.Prepend(_primary).Select(port => $"127.0.0.1:{port}"))}" +
            $"/?replicaSet=rs0&serverSelectionTimeoutMS=10000{(options.Length == 0 ? "" : "&" + options)}");
        if (sent is not null)
        {
            settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(started =>
            {
                if (started.CommandName != "isMaster")
                {
                    sent(started.Command.DeepClone().AsBsonDocument, started.ConnectionId.ServerId.EndPoint is IPEndPoint endpoint && endpoint.Port == _primary);
                }
            });
        }

        return Keep(new MongoClient(settings));
    }

    /// <summary>The database as the primary has it, asked directly: after a failover, the one that was elected.</summary>
    public IMongoDatabase OnPrimaryNode(string database) => Direct(_primary).GetDatabase(database);

    /// <summary>Lets the secondaries copy the primary's writes again, and waits until they have every one so far.</summary>
    public async Task CatchUpAsync()
    {
        await StopCopyingAsync("off");
        await BeatAsync(new WriteConcern(1 + _secondaries.Length, wTimeout: TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    ///     Stops the secondaries once they have what the primary has so far, and waits until they have stopped: one that is
    ///     already waiting for the primary's next write still copies it, and a test's first write would be it.
    /// </summary>
    public async Task LagAsync()
    {
        await CatchUpAsync();
        var armed = await StopCopyingAsync("alwaysOn");
        await BeatAsync(WriteConcern.W1); // The write they are waiting for, so that they get to the fail point now.
        await Task.WhenAll(_secondaries.Zip(armed, (port, entered) => Admin(port).RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "waitForFailPoint", FailPoint }, { "timesEntered", entered + 1 }, { "maxTimeMS", 30_000 },
        })));
    }

    /// <summary>
    ///     Kills the primary, with what it alone has, and has a secondary elected. The secondaries copy again, from the
    ///     elected one.
    /// </summary>
    public async Task FailOverAsync()
    {
        var killed = await _container!.ExecAsync(["bash", "-c", $"kill -9 $(cat /data/{_primary}.pid)"]);
        Assert.That(killed.ExitCode, Is.Zero, $"the primary was killed: {killed.Stderr}");
        (_primary, _secondaries) = (_secondaries[0], _secondaries[1..]);
        await StopCopyingAsync("off", _secondaries.Prepend(_primary));
        await StepUpAsync(_primary, DateTime.UtcNow.AddSeconds(30));
    }

    public async ValueTask DisposeAsync()
    {
        _clients.ForEach(client => client.Dispose());
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private const string FailPoint = "stopReplProducer";

    /// <summary>Sets the fail point on the secondaries, or the given nodes, and says how often each has entered it.</summary>
    private Task<long[]> StopCopyingAsync(string mode, IEnumerable<int>? ports = null) =>
        Task.WhenAll((ports ?? _secondaries).Select(async port => (await Admin(port).RunCommandAsync<BsonDocument>(
            new BsonDocument { { "configureFailPoint", FailPoint }, { "mode", mode } }))["count"].ToInt64()));

    /// <summary>A write of the fixture's own.</summary>
    private Task BeatAsync(WriteConcern acknowledged) =>
        Direct(_primary).GetDatabase("fixture").GetCollection<BsonDocument>("beats").WithWriteConcern(acknowledged).InsertOneAsync([]);

    private async Task StepUpAsync(int port, DateTime deadline)
    {
        await UntilAsync(port, hello =>
        {
            var elected = hello.GetValue("isWritablePrimary", false).ToBoolean();
            if (!elected)
            {
                // Refused until the others know the set, or notice the primary is gone: asked again with the next look.
                try { Admin(port).RunCommand<BsonDocument>(new BsonDocument("replSetStepUp", 1)); } catch (MongoCommandException) { }
            }

            return elected;
        }, deadline);
    }

    private IMongoDatabase Admin(int port) => Direct(port).GetDatabase("admin");

    private MongoClient Direct(int port) => _nodes[port];

    private MongoClient Keep(MongoClient client)
    {
        _clients.Add(client);
        return client;
    }

    private async Task UntilAsync(int port, Func<BsonDocument, bool> reached, DateTime deadline)
    {
        var admin = Admin(port);
        while (true)
        {
            try
            {
                if (reached(await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1))))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is MongoException or TimeoutException && DateTime.UtcNow < deadline)
            {
                // Not answering yet: asked again below.
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"The node on port {port} did not reach its state in time.");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>Ports nothing listens on: the set's members are named by port, so they are chosen before they start.</summary>
    private static int[] FreePorts(int count)
    {
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        listeners.ForEach(listener => listener.Start());
        var ports = listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
        listeners.ForEach(listener => listener.Dispose());
        return ports;
    }
}
