using System.Diagnostics;
using System.Net.Sockets;
using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra.Migration;

/// <summary>
///     The rules every statement of a migration follows, and every other schema change the provider makes.
///     <list type="bullet">
///         <item>
///             <b>A timeout of its own</b> (<see cref="CassandraMigrationOptions.StatementTimeout" />) in place of the
///             session's, which is meant for queries.
///         </item>
///         <item>
///             <b>It is sent once.</b> By default the driver sends a statement whose answer was lost to the next node,
///             because it did not come in time (<see cref="QueryOptions.RetryOnTimeout" />) or because the connection closed
///             while it waited. The first node may still be at work on it, so the same schema change would run from two
///             nodes at once: two nodes that create the same table so each give it an id of its own, and the cluster
///             keeps one of them. A statement here fails instead, and the next run of the migration finds what it left.
///             Nor does it run speculatively, which would ask a second node before the first one answers. A failure a node
///             answers is retried as the session's policy says.
///         </item>
///     </list>
/// </summary>
internal static class CassandraMigrationStatements
{
    /// <summary>
    ///     How much sooner than asked the driver may give a statement up: its timer counts in ticks of a tenth of a second.
    /// </summary>
    private static readonly TimeSpan Early = TimeSpan.FromMilliseconds(250);

    private static readonly CassandraMigrationOptions Defaults = new();

    /// <summary>Executes a statement under those rules.</summary>
    /// <param name="session">The session.</param>
    /// <param name="options">The application's options, or <c>null</c> for the defaults.</param>
    /// <param name="cql">The statement's text.</param>
    /// <param name="values">Its values.</param>
    public static async Task<RowSet> ExecuteAsync(ISession session, CassandraMigrationOptions? options, string cql, params object?[] values)
    {
        var timeout = (options ?? Defaults).StatementTimeout;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var asked = waited.Elapsed;
            try
            {
                return await session.ExecuteAsync(Create(session, timeout, cql, values)).ConfigureAwait(false);
            }
            catch (OperationTimedOutException) when (waited.Elapsed < timeout && waited.Elapsed - asked < timeout - Early)
            {
                // Sooner than the statement's own time is up, it is not the statement that timed out. A connection that is
                // used for the first time is told the session's keyspace first (USE), and that waits as long as the session
                // does for a query. The statement was not sent, so it is asked again for as long as it may wait.
            }
        }
    }

    private static SimpleStatement Create(ISession session, TimeSpan timeout, string cql, object?[] values)
    {
        var statement = new SimpleStatement(cql, values);
        statement.SetReadTimeoutMillis((int)timeout.TotalMilliseconds);
        statement.SetIdempotence(false); // Only an idempotent statement runs speculatively.
        statement.SetRetryPolicy(new SentOnceRetryPolicy(session.Cluster.Configuration.Policies.RetryPolicy));
        return statement;
    }

    /// <summary>The session's retry policy, except that a statement whose answer was lost is not sent again.</summary>
    private sealed class SentOnceRetryPolicy(IRetryPolicy policy) : IExtendedRetryPolicy
    {
        public RetryDecision OnReadTimeout(IStatement query, ConsistencyLevel cl, int requiredResponses, int receivedResponses,
            bool dataRetrieved, int nbRetry) =>
            policy.OnReadTimeout(query, cl, requiredResponses, receivedResponses, dataRetrieved, nbRetry);

        public RetryDecision OnWriteTimeout(IStatement query, ConsistencyLevel cl, string writeType, int requiredAcks,
            int receivedAcks, int nbRetry) =>
            policy.OnWriteTimeout(query, cl, writeType, requiredAcks, receivedAcks, nbRetry);

        public RetryDecision OnUnavailable(IStatement query, ConsistencyLevel cl, int requiredReplica, int aliveReplica, int nbRetry) =>
            policy.OnUnavailable(query, cl, requiredReplica, aliveReplica, nbRetry);

        public RetryDecision OnRequestError(IStatement statement, Configuration config, Exception ex, int nbRetry) =>
            ex is OperationTimedOutException or SocketException ? RetryDecision.Rethrow()
            : policy is IExtendedRetryPolicy extended ? extended.OnRequestError(statement, config, ex, nbRetry)
            : RetryDecision.Retry(null, false); // What the driver does for a policy that does not say.
    }
}
