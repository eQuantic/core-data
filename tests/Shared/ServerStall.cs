using DotNet.Testcontainers.Containers;

namespace eQuantic.Core.Data.TestInfrastructure;

/// <summary>
///     Stops a suite's server answering for a while, as a node too loaded to answer in time does: its processes are frozen
///     where they are, the connections stay open, and what is sent meanwhile is received and run once they resume.
/// </summary>
internal static class ServerStall
{
    /// <summary>
    ///     Pauses the server's container and lets it go on after <paramref name="length" />. The server has stopped when this
    ///     returns; disposing the stall waits for it to resume.
    /// </summary>
    /// <param name="container">The server's container.</param>
    /// <param name="length">How long it answers nothing.</param>
    public static async Task<IAsyncDisposable> BeginAsync(IContainer container, TimeSpan length)
    {
        await container.PauseAsync();
        return new Stall(ResumeAsync());

        async Task ResumeAsync()
        {
            try
            {
                await Task.Delay(length);
            }
            finally
            {
                await container.UnpauseAsync();
            }
        }
    }

    private sealed class Stall(Task resumed) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await resumed;
    }
}
