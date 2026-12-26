using System.Net;
using System.Net.Sockets;

namespace eQuantic.Core.Data.MySql.Tests;

/// <summary>
///     A way to the server that keeps a client's absence from it: when the client closes its connection, the server finds out
///     only once it answers, as with one that is busy, or that a network cut off. Asked directly, MariaDB looks every second
///     whether the client of a statement that waits is still there, and gives the statement up when it is not.
/// </summary>
internal sealed class AbsenceRelay : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new();
    private readonly string _host;
    private readonly int _port;

    /// <summary>Starts relaying to a server.</summary>
    /// <param name="host">The server's host.</param>
    /// <param name="port">The server's port.</param>
    public AbsenceRelay(string host, int port)
    {
        _host = host;
        _port = port;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>Ends a session once its next answer was passed on, as a server that shuts down does.</summary>
    public volatile bool EndsWithNextAnswer;

    /// <summary>The loopback port clients connect to.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = RelayAsync(await _listener.AcceptTcpClientAsync(_closed.Token));
            }
        }
        catch (Exception over) when (over is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        {
            try
            {
                await server.ConnectAsync(_host, _port, _closed.Token);
                client.NoDelay = server.NoDelay = true;
                var asking = PumpAsync(client.GetStream(), server.GetStream());

                // Until the server ends the session, or answers a client that is no longer there.
                await PumpAsync(server.GetStream(), client.GetStream(), () => !asking.IsCompleted, () => EndsWithNextAnswer);
            }
            catch (Exception over) when (over is IOException or SocketException or OperationCanceledException)
            {
            }
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, Func<bool>? listening = null, Func<bool>? last = null)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (await from.ReadAsync(buffer, _closed.Token) is var read and > 0 && listening?.Invoke() != false)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), _closed.Token);
                if (last?.Invoke() == true)
                {
                    return;
                }
            }
        }
        catch (Exception over) when (over is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        _listener.Stop();
    }
}
