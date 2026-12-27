using System.Net.Sockets;
using System.Security.Cryptography;
using ClipSharp.Classification;
using ClipSharp.Clipboard;
using ClipSharp.Ipc;
using ClipSharp.Models;
using ClipSharp.Storage;

namespace ClipSharp.Daemon;

/// <summary>
/// Background daemon that exposes clip operations over a Unix domain socket and watches the system clipboard.
/// </summary>
public sealed class DaemonServer
{
    private readonly ClipOptions _options;
    private readonly IClipStore _store;
    private readonly IClipboardBackend _clipboard;
    private string? _lastObservedHash;

    public DaemonServer(ClipOptions options, IClipStore store, IClipboardBackend clipboard)
    {
        _options = options;
        _store = store;
        _clipboard = clipboard;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        PrepareSocketDirectory(_options.SocketPath);
        DeleteStaleSocket(_options.SocketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_options.SocketPath));
        RestrictSocketPermissions(_options.SocketPath);
        listener.Listen(16);

        try
        {
            var acceptTask = AcceptLoopAsync(listener, ct);
            var watchTask = _clipboard switch
            {
                NoopClipboardBackend => Task.CompletedTask,
                IClipboardWatcher watcher => WatchWithBackendAsync(watcher, ct),
                _ => WatchClipboardLoopAsync(ct),
            };

            await Task.WhenAll(acceptTask, watchTask);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
        finally
        {
            DeleteStaleSocket(_options.SocketPath);
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptAsync(ct);
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        await using var stream = new NetworkStream(client, ownsSocket: true);
        try
        {
            var request = await IpcFraming.ReadAsync(stream, IpcJsonContext.Default.IpcRequest, ct);
            if (request is null)
            {
                return;
            }

            var response = await DispatchAsync(request, ct);
            await IpcFraming.WriteAsync(stream, response, IpcJsonContext.Default.IpcResponse, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await IpcFraming.WriteAsync(
                    stream,
                    IpcResponse.Failure(ex.Message),
                    IpcJsonContext.Default.IpcResponse,
                    ct);
            }
            catch
            {
                // Ignore broken pipe when client disconnects early.
            }
        }
    }

    private async Task<IpcResponse> DispatchAsync(IpcRequest request, CancellationToken ct)
    {
        switch (request.Action)
        {
            case "ping":
                return IpcResponse.Success(message: $"pong ({_clipboard.Name})");

            case "add":
                return await HandleAddAsync(request, ct);

            case "list":
            {
                ClipKind? filter = ClipKindExtensions.TryParse(request.Kind, out var k) ? k : null;
                var items = await _store.ListAsync(filter, request.Limit ?? 50, ct);
                return IpcResponse.Success(clips: items.Select(ClipSummaryDto.FromClip).ToList());
            }

            case "search":
            {
                if (string.IsNullOrWhiteSpace(request.Query))
                {
                    return IpcResponse.Failure("Search query is required.");
                }

                ClipKind? filter = ClipKindExtensions.TryParse(request.Kind, out var k) ? k : null;
                var items = await _store.SearchAsync(request.Query, filter, request.Limit ?? 50, ct);
                return IpcResponse.Success(clips: items.Select(ClipSummaryDto.FromClip).ToList());
            }

            case "copy":
                return await HandleCopyAsync(request, ct);

            case "delete":
            {
                if (request.Id is not long id)
                {
                    return IpcResponse.Failure("Clip id is required.");
                }

                var deleted = await _store.DeleteAsync(id, ct);
                return deleted
                    ? IpcResponse.Success(affected: 1)
                    : IpcResponse.Failure($"Clip {id} not found.");
            }

            case "clear":
            {
                var count = await _store.ClearAsync(request.IncludePinned, ct);
                return IpcResponse.Success(affected: count);
            }

            default:
                return IpcResponse.Failure($"Unknown IPC action '{request.Action}'.");
        }
    }

    private async Task<IpcResponse> HandleAddAsync(IpcRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ContentBase64))
        {
            return IpcResponse.Failure("Clip content is required.");
        }

        byte[] content;
        try
        {
            content = Convert.FromBase64String(request.ContentBase64);
        }
        catch (FormatException)
        {
            return IpcResponse.Failure("Invalid base64 content.");
        }

        var mime = string.IsNullOrWhiteSpace(request.Mime) ? "text/plain" : request.Mime;
        if (ClipFilter.ShouldIgnore([mime], content, _options.MaxItemBytes))
        {
            return IpcResponse.Failure($"Clip ignored (empty, sensitive, or exceeds {_options.MaxItemBytes} bytes).");
        }

        var kind = ClipKindExtensions.ParseOrDefault(request.Kind);
        var clip = await _store.AddAsync(mime, content, kind, ct);
        return IpcResponse.Success(clip: ClipSummaryDto.FromClip(clip));
    }

    private async Task<IpcResponse> HandleCopyAsync(IpcRequest request, CancellationToken ct)
    {
        if (request.Id is not long id)
        {
            return IpcResponse.Failure("Clip id is required.");
        }

        var clip = await _store.GetByIdAsync(id, ct);
        if (clip is null)
        {
            return IpcResponse.Failure($"Clip {id} not found.");
        }

        // Prevent watch loop from immediately re-capturing the restored item.
        _lastObservedHash = ComputePayloadHash(clip.Mime, clip.Content);
        await _clipboard.WriteAsync(clip.Mime, clip.Content, ct);
        return IpcResponse.Success(clip: ClipSummaryDto.FromClip(clip));
    }

    private async Task WatchWithBackendAsync(IClipboardWatcher watcher, CancellationToken ct)
    {
        try
        {
            await watcher.WatchAsync(() => CaptureOnceAsync(ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    private async Task WatchClipboardLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.PollInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await CaptureOnceAsync(ct);
        }
    }

    private async Task CaptureOnceAsync(CancellationToken ct)
    {
        try
        {
            var payload = await _clipboard.ReadAsync(ct);
            if (payload is null)
            {
                return;
            }

            if (ClipFilter.ShouldIgnore(payload.AvailableMimes, payload.Content, _options.MaxItemBytes))
            {
                return;
            }

            var hash = ComputePayloadHash(payload.Mime, payload.Content);
            if (string.Equals(hash, _lastObservedHash, StringComparison.Ordinal))
            {
                return;
            }

            _lastObservedHash = hash;
            await _store.AddAsync(payload.Mime, payload.Content, ClipKind.Text, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep daemon alive if a transient clipboard read fails.
        }
    }

    private static string ComputePayloadHash(string mime, byte[] content) =>
        $"{mime}:{Convert.ToHexStringLower(SHA256.HashData(content))}";

    private static void PrepareSocketDirectory(string socketPath)
    {
        var dir = Path.GetDirectoryName(socketPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static void DeleteStaleSocket(string socketPath)
    {
        if (File.Exists(socketPath))
        {
            File.Delete(socketPath);
        }
    }

    private static void RestrictSocketPermissions(string socketPath)
    {
        if (OperatingSystem.IsLinux() && File.Exists(socketPath))
        {
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
