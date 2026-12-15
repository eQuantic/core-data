using eQuantic.Core.Data.SqlServer.Extensions;
using eQuantic.Core.Data.Relational.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace eQuantic.Core.Data.SqlServer.Tests;

/// <summary>The relational health check over the database the collection registered, up and unreachable.</summary>
[TestFixture]
public sealed class SqlServerHealthCheckTests : SqlServerIntegrationTest
{
    [Test]
    public async Task A_database_that_answers_is_healthy()
    {
        using var db = await NewSchemaAsync(services => services.AddLogging().AddHealthChecks().AddRelationalDatabase());

        var report = await db.Resolve<HealthCheckService>().CheckHealthAsync();

        Assert.That(report.Entries["database"].Status, Is.EqualTo(HealthStatus.Healthy), report.Entries["database"].Description);
    }

    [Test]
    public async Task A_database_that_cannot_be_reached_is_unhealthy_and_says_why()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSqlServerDatabase("Server=127.0.0.1,1;Connect Timeout=2;TrustServerCertificate=true", model => model.Entity<Appointment>(_ => { }));
        services.AddHealthChecks().AddRelationalDatabase(timeout: TimeSpan.FromSeconds(20));
        await using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        var entry = report.Entries["database"];
        Assert.That(entry.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(entry.Exception, Is.Not.Null, "the failure travels with the result");
    }
}
