using System.Data.Common;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace eQuantic.Core.Data.Relational.Diagnostics;

/// <summary>
///     Whether the relational database answers: a connection from the data source the engine registered, and the
///     dialect's trivial query. Healthy when it answers; the registration's failure status, carrying why, when it cannot.
/// </summary>
internal sealed class RelationalDatabaseHealthCheck(DbDataSource dataSource, SqlDialect dialect) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand(dialect.HealthCheckSql);
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy($"The {dialect.System} database answers.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus,
                $"The {dialect.System} database could not be reached.", exception);
        }
    }
}
