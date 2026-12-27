using System.Net.Sockets;
using ClipSharp.Ipc;

namespace ClipSharp.Cli;

/// <summary>
/// Client for sending IPC requests to a running ClipSharp daemon over its Unix domain socket.
/// </summary>
public sealed class IpcClient
{
    private readonly string _socketPath;

    public IpcClient(string socketPath)
    {
        _socketPath = socketPath;
    }

    /// <summary>
    /// Sends a request to the daemon, or returns null if the daemon socket is unavailable.
    /// </summary>
    public async Task<IpcResponse?> TrySendAsync(IpcRequest request, CancellationToken ct = default)
    {
        if (!File.Exists(_socketPath))
        {
            return null;
        }

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), ct);
        }
        catch (SocketException)
        {
            return null;
        }

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await IpcFraming.WriteAsync(stream, request, IpcJsonContext.Default.IpcRequest, ct);
        return await IpcFraming.ReadAsync(stream, IpcJsonContext.Default.IpcResponse, ct);
    }
}
