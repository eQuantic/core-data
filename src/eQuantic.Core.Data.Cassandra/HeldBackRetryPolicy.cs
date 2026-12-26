using global::Cassandra;

namespace eQuantic.Core.Data.Cassandra;

/// <summary>
///     The session's retry policy for a statement that must not always be sent again. The driver sends a statement whose
///     answer was lost to the next node by itself, because the answer did not come in time
///     (<see cref="QueryOptions.RetryOnTimeout" />) or because the connection closed while it waited; the first node may have
///     run it, or run it later. Whenever the session's policy would be asked whether to send the statement again,
///     <paramref name="sendAgain" /> is asked first, and the statement fails with the error it met when the answer is no.
/// </summary>
/// <param name="policy">The session's policy.</param>
/// <param name="sendAgain">
///     Whether the statement may be sent again after an error of the driver's own (the answer was lost, or the node was not
///     reached), or after a failure a node answered (<c>null</c>).
/// </param>
internal sealed class HeldBackRetryPolicy(IRetryPolicy policy, Func<Exception?, bool> sendAgain) : IExtendedRetryPolicy
{
    public RetryDecision OnReadTimeout(IStatement query, ConsistencyLevel cl, int requiredResponses, int receivedResponses,
        bool dataRetrieved, int nbRetry) =>
        sendAgain(null)
            ? policy.OnReadTimeout(query, cl, requiredResponses, receivedResponses, dataRetrieved, nbRetry)
            : RetryDecision.Rethrow();

    public RetryDecision OnWriteTimeout(IStatement query, ConsistencyLevel cl, string writeType, int requiredAcks,
        int receivedAcks, int nbRetry) =>
        sendAgain(null) ? policy.OnWriteTimeout(query, cl, writeType, requiredAcks, receivedAcks, nbRetry) : RetryDecision.Rethrow();

    public RetryDecision OnUnavailable(IStatement query, ConsistencyLevel cl, int requiredReplica, int aliveReplica, int nbRetry) =>
        sendAgain(null) ? policy.OnUnavailable(query, cl, requiredReplica, aliveReplica, nbRetry) : RetryDecision.Rethrow();

    public RetryDecision OnRequestError(IStatement statement, Configuration config, Exception ex, int nbRetry) =>
        !sendAgain(ex) ? RetryDecision.Rethrow()
        : policy is IExtendedRetryPolicy extended ? extended.OnRequestError(statement, config, ex, nbRetry)
        : RetryDecision.Retry(null, false); // What the driver does for a policy that does not say.
}
