using DotNet.Testcontainers.Containers;

namespace eQuantic.Core.Data.TestInfrastructure;

/// <summary>
///     A server that answers nothing for a while, as one too loaded to answer in time does: its container's processes are
///     frozen where they are, the connections stay open, and what is sent meanwhile is received and run once they resume.
/// </summary>
internal static class ServerStall
{
    /// <summary>
    ///     Freezes the server, and lets it go on after <paramref name="length" />. It has stopped when this returns;
    ///     disposing the stall waits for it to resume.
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
