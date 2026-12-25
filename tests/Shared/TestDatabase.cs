using DotNet.Testcontainers.Containers;

namespace eQuantic.Core.Data.TestInfrastructure;

/// <summary>
///     What a suite does when its database did not start. On a developer's machine without Docker its tests are
///     skipped. Where the run exists to prove the providers (the Linux CI jobs set <see cref="RequiredVariable" />),
///     they fail and say why: a skipped suite reads as green, and that is how ten releases went out without one
///     test having reached a real SQL Server.
/// </summary>
internal static class TestDatabase
{
    /// <summary>The environment variable that makes a missing database a failure: <c>true</c> or <c>1</c>.</summary>
    public const string RequiredVariable = "EQUANTIC_TESTS_REQUIRE_DATABASES";

    /// <summary>Whether this run has to reach every database.</summary>
    public static bool Required =>
        Environment.GetEnvironmentVariable(RequiredVariable) is { } value
        && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Skips the calling test, or fails it where the run requires the database.</summary>
    /// <param name="engine">The database's name, for the message.</param>
    /// <param name="startupError">What stopped it from starting, or null when it started.</param>
    public static void EnsureStarted(string engine, Exception? startupError)
    {
        if (startupError is null)
        {
            return;
        }

        if (Required)
        {
            Assert.Fail($"{engine} did not start, and {RequiredVariable} makes that a failure: {startupError}");
        }

        Assert.Ignore($"{engine} test container is unavailable (Docker required): {startupError.Message}");
    }

    /// <summary>
    ///     The startup failure with the container's own last words, which the exception alone never carries: a server
    ///     that exits at boot says why in its log, and the log goes away with the container.
    /// </summary>
    /// <param name="container">The container, or null when it was never built.</param>
    /// <param name="failure">What starting it threw.</param>
    public static async Task<Exception> DescribeAsync(IContainer? container, Exception failure)
    {
        if (container is null)
        {
            return failure;
        }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var (stdout, stderr) = await container.GetLogsAsync(ct: limit.Token);
            return new InvalidOperationException(
                $"{failure.Message}\n--- container state: {container.State}\n--- container log (tail)\n{Tail(stdout)}\n{Tail(stderr)}", failure);
        }
        catch (Exception)
        {
            // No log to read (the container was never created): the failure itself is all there is.
            return failure;
        }
    }

    private static string Tail(string text) => text.Length <= 3000 ? text : "…" + text[^3000..];
}
