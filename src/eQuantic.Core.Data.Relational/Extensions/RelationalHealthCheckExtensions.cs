using System.Data.Common;
using eQuantic.Core.Data.Relational.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace eQuantic.Core.Data.Relational.Extensions;

/// <summary>The relational database's health check.</summary>
public static class RelationalHealthCheckExtensions
{
    /// <summary>
    ///     Adds a health check over the relational database the service collection registered (PostgreSQL, SQL Server,
    ///     MySQL or MariaDB): a connection from its data source, with no connection string given twice, and the dialect's
    ///     trivial query. Healthy when the database answers; <paramref name="failureStatus" /> (unhealthy by default),
    ///     carrying the failure, when it cannot be reached or does not answer within <paramref name="timeout" />.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The check's name in the health report.</param>
    /// <param name="failureStatus">The status reported when the database cannot be reached; unhealthy when unset.</param>
    /// <param name="tags">Tags to filter the check by (a readiness probe's, say).</param>
    /// <param name="timeout">How long the check may take; the health check service's own when unset.</param>
    /// <returns>The same builder for chaining.</returns>
    public static IHealthChecksBuilder AddRelationalDatabase(this IHealthChecksBuilder builder, string name = "database",
        HealthStatus? failureStatus = null, IEnumerable<string>? tags = null, TimeSpan? timeout = null) =>
        builder.Add(new HealthCheckRegistration(
            name,
            provider => new RelationalDatabaseHealthCheck(
                provider.GetRequiredService<DbDataSource>(), provider.GetRequiredService<SqlDialect>()),
            failureStatus,
            tags,
            timeout));
}
