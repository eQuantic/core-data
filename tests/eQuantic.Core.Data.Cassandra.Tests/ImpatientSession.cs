using System.Collections.Concurrent;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Tests;

/// <summary>
///     A session of its own cluster over a test's keyspace, which gives an answer up sooner than the driver does by
///     default, and notes every statement it sends to a node.
/// </summary>
internal sealed class ImpatientSession : IDisposable
{
    /// <summary>Connects to the test server.</summary>
    /// <param name="keyspace">The keyspace, which exists.</param>
    /// <param name="patience">How long it waits for an answer.</param>
    /// <param name="heartbeat">How often a connection is asked whether it is alive (the driver's default when <c>null</c>).</param>
    /// <param name="visits">
    ///     How many times a statement's plan visits the server. The driver sends a statement whose answer was lost to the
    ///     next node of its plan; visited twice, the test server is that node too, as the other coordinators of a cluster are.
    /// </param>
    /// <param name="retries">What the driver does after a failure (its default when <c>null</c>).</param>
    public ImpatientSession(string keyspace, TimeSpan patience, TimeSpan? heartbeat = null, int visits = 1, IRetryPolicy? retries = null) =>
        Session = Cluster.Builder()
            .AddContactPoint(CassandraTestServer.Host).WithPort(CassandraTestServer.Port)
            .WithSocketOptions(new SocketOptions().SetReadTimeoutMillis((int)patience.TotalMilliseconds))
            .WithPoolingOptions(new PoolingOptions().SetHeartBeatInterval(
                (int)(heartbeat?.TotalMilliseconds ?? PoolingOptions.DefaultHeartBeatInterval)))
            .WithLoadBalancingPolicy(new RepeatedPlan(visits))
            .WithRetryPolicy(retries ?? new DefaultRetryPolicy())
            .WithRequestTracker(Sent)
            .Build()
            .Connect(keyspace);

    public ISession Session { get; }

    /// <summary>The statements the session sent.</summary>
    public SentStatements Sent { get; } = new();

    public void Dispose() => Session.Cluster.Dispose();

    private sealed class RepeatedPlan(int visits) : ILoadBalancingPolicy
    {
        private ICluster _cluster = null!;

        public void Initialize(ICluster cluster) => _cluster = cluster;

        public HostDistance Distance(Host host) => HostDistance.Local;

        public IEnumerable<Host> NewQueryPlan(string keyspace, IStatement query) =>
            Enumerable.Repeat(_cluster.AllHosts(), visits).SelectMany(hosts => hosts);
    }
}

/// <summary>The bound statements a session sent to a node, each as often as it was sent (preparing one is not sending it).</summary>
internal sealed class SentStatements : IRequestTracker
{
    private readonly ConcurrentQueue<string> _sent = new();
    private readonly ConcurrentQueue<(string Cql, Exception Failure)> _failed = new();

    /// <summary>Called with a bound statement that was answered, before the session hands its answer over.</summary>
    public Func<string, Task>? Answered { get; set; }

    /// <summary>How many times a statement that starts so was sent to a node.</summary>
    public int Count(string start) => _sent.Count(cql => cql.StartsWith(start, StringComparison.Ordinal));

    /// <summary>What a statement that starts so got from the nodes in place of an answer.</summary>
    public IReadOnlyList<Exception> Failures(string start) =>
        [.. _failed.Where(failed => failed.Cql.StartsWith(start, StringComparison.Ordinal)).Select(failed => failed.Failure)];

    public Task OnNodeStartAsync(SessionRequestInfo request, NodeRequestInfo node)
    {
        if (Bound(request) is { } cql)
        {
            _sent.Enqueue(cql);
        }

        return Task.CompletedTask;
    }

    public Task OnSuccessAsync(SessionRequestInfo request) =>
        Bound(request) is { } cql && Answered is { } answered ? answered(cql) : Task.CompletedTask;

    public Task OnStartAsync(SessionRequestInfo request) => Task.CompletedTask;

    public Task OnErrorAsync(SessionRequestInfo request, Exception exception) => Task.CompletedTask;

    public Task OnNodeSuccessAsync(SessionRequestInfo request, NodeRequestInfo node) => Task.CompletedTask;

    public Task OnNodeErrorAsync(SessionRequestInfo request, NodeRequestInfo node, Exception exception)
    {
        if (Bound(request) is { } cql)
        {
            _failed.Enqueue((cql, exception));
        }

        return Task.CompletedTask;
    }

    public Task OnNodeAborted(SessionRequestInfo request, NodeRequestInfo node) => Task.CompletedTask;

    public Task OnShutdownAsync() => Task.CompletedTask;

    private static string? Bound(SessionRequestInfo request) =>
        request.PrepareRequest is null && request.Statement is BoundStatement bound ? bound.PreparedStatement.QueryString : null;
}
