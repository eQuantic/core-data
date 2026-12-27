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
///     A real replica set of two <c>mongod</c>, in one container, whose secondary has stopped applying the primary's writes
///     and still answers reads: the secondary that lags, for as long as a test takes. The server's own fail point stops it
///     (<c>rsSyncApplyStop</c>, which its test commands enable), since a member delayed by configuration is one a driver
///     never reads from. The nodes listen on the ports they are published on, so the names the set gives its members reach
///     them from the test as from each other.
/// </summary>
/// <param name="voting">
///     Whether the secondary votes. When it does not, the primary is the majority. When it does, no write is ever
///     acknowledged by one, as while every secondary of a larger set lags.
/// </param>
internal sealed class MongoLaggingReplicaSet(bool voting) : IAsyncDisposable
{
    private readonly List<MongoClient> _clients = [];
    private IContainer? _container;
    private Exception? _startupError;
    private int _primary;
    private int _secondary;

    /// <summary>Starts the set; a failure is kept for <see cref="EnsureAvailable" />, as the shared server's is.</summary>
    public async Task StartAsync()
    {
        try
        {
            (_primary, _secondary) = FreePorts();
            // Two nodes with little in them; flow control would slow the primary down to a voter that lags.
            const string options = "--replSet rs0 --bind_ip_all --oplogSize 50 --wiredTigerCacheSizeGB 0.25 " +
                                   "--setParameter enableFlowControl=false --setParameter enableTestCommands=1";
            _container = new ContainerBuilder()
                .WithImage("mongo:7.0")
                .WithPortBinding(_primary, _primary)
                .WithPortBinding(_secondary, _secondary)
                .WithEntrypoint("bash", "-c")
                .WithCommand($"mkdir -p /data/one /data/two; mongod --dbpath /data/one --port {_primary} {options} & " +
                             $"mongod --dbpath /data/two --port {_secondary} {options} & wait -n")
                .Build();
            await _container.StartAsync();

            var deadline = DateTime.UtcNow.AddSeconds(60);
            await UntilAsync(_primary, _ => true, deadline);
            await UntilAsync(_secondary, _ => true, deadline);
            await Direct(_primary).GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("replSetInitiate", new BsonDocument
            {
                { "_id", "rs0" },
                {
                    "members", new BsonArray
                    {
                        new BsonDocument { { "_id", 0 }, { "host", $"127.0.0.1:{_primary}" } },
                        new BsonDocument { { "_id", 1 }, { "host", $"127.0.0.1:{_secondary}" }, { "priority", 0 }, { "votes", voting ? 1 : 0 } },
                    }
                },
            }));
            await UntilAsync(_primary, hello => hello.GetValue("isWritablePrimary", false).ToBoolean(), deadline);
            await UntilAsync(_secondary, hello => hello.GetValue("secondary", false).ToBoolean(), deadline);
            await StopApplyingAsync();
        }
        catch (Exception exception)
        {
            _startupError = await TestDatabase.DescribeAsync(_container, exception);
        }
    }

    /// <summary>Skips the calling test, or fails it where databases are required, when the set did not start.</summary>
    public void EnsureAvailable() => TestDatabase.EnsureStarted("The MongoDB replica set", _startupError);

    /// <summary>A client that knows both nodes, as an application's does.</summary>
    /// <param name="options">The connection string's options, such as <c>readPreference=secondary</c>, or none.</param>
    /// <param name="sent">
    ///     Told of every command the client sends, and whether the primary got it; or <c>null</c>. The <c>isMaster</c> the
    ///     driver opens a connection with is not one of them.
    /// </param>
    public MongoClient Client(string options, Action<BsonDocument, bool>? sent = null)
    {
        var settings = MongoClientSettings.FromConnectionString(
            $"mongodb://127.0.0.1:{_primary},127.0.0.1:{_secondary}/?replicaSet=rs0&serverSelectionTimeoutMS=10000{(options.Length == 0 ? "" : "&" + options)}");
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

    /// <summary>The database as the primary has it, asked directly.</summary>
    public IMongoDatabase OnPrimaryNode(string database) => Direct(_primary).GetDatabase(database);

    /// <summary>Lets the secondary apply what the primary has so far, the given document included, and stops it again.</summary>
    /// <param name="database">The database.</param>
    /// <param name="collection">The document's collection.</param>
    /// <param name="id">The document's <c>_id</c>.</param>
    public async Task CatchUpAsync(string database, string collection, BsonValue id)
    {
        await Direct(_secondary).GetDatabase("admin").RunCommandAsync<BsonDocument>(
            new BsonDocument { { "configureFailPoint", "rsSyncApplyStop" }, { "mode", "off" } });
        var stored = Direct(_secondary).GetDatabase(database).GetCollection<BsonDocument>(collection);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await stored.Find(new BsonDocument("_id", id)).AnyAsync())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the secondary caught up within 30 seconds");
            await Task.Delay(100);
        }

        await StopApplyingAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _clients.ForEach(client => client.Dispose());
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>
    ///     Stops the secondary, and waits until it has stopped: a batch it was already waiting for is applied after the fail
    ///     point is set, and a test's first write would be in it.
    /// </summary>
    private async Task StopApplyingAsync()
    {
        var admin = Direct(_secondary).GetDatabase("admin");
        var armed = await admin.RunCommandAsync<BsonDocument>(
            new BsonDocument { { "configureFailPoint", "rsSyncApplyStop" }, { "mode", "alwaysOn" } });
        await admin.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "waitForFailPoint", "rsSyncApplyStop" }, { "timesEntered", armed["count"].ToInt64() + 1 }, { "maxTimeMS", 30_000 },
        });
    }

    private MongoClient Direct(int port) => Keep(new MongoClient($"mongodb://127.0.0.1:{port}/?directConnection=true&w=1&readPreference=primaryPreferred"));

    private MongoClient Keep(MongoClient client)
    {
        _clients.Add(client);
        return client;
    }

    private async Task UntilAsync(int port, Func<BsonDocument, bool> reached, DateTime deadline)
    {
        var admin = Direct(port).GetDatabase("admin");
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
                throw new TimeoutException($"The node on port {port} did not reach its state within a minute.");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>Two ports nothing listens on: the set's members are named by port, so it is chosen before they start.</summary>
    private static (int First, int Second) FreePorts()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }
}
