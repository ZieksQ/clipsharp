namespace ClipSharp.Clipboard;

/// <summary>
/// Snapshot of the current system clipboard contents and advertised MIME types.
/// </summary>
public sealed record ClipboardPayload(
    string Mime,
    byte[] Content,
    IReadOnlyList<string> AvailableMimes);

/// <summary>
/// Abstraction for reading from and writing to the Linux system clipboard.
/// </summary>
public interface IClipboardBackend
{
    string Name { get; }
    Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default);
    Task WriteAsync(string mime, byte[] content, CancellationToken ct = default);
}

/// <summary>
/// Optional event-driven watcher for backends that can block until clipboard ownership changes.
/// </summary>
public interface IClipboardWatcher
{
    Task WatchAsync(Func<Task> onChanged, CancellationToken ct = default);
}

/// <summary>
/// Fallback clipboard backend for headless environments or when no clipboard tool is available.
/// </summary>
public sealed class NoopClipboardBackend : IClipboardBackend
{
    public string Name => "noop";

    public Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default) =>
        Task.FromResult<ClipboardPayload?>(null);

    public Task WriteAsync(string mime, byte[] content, CancellationToken ct = default) =>
        Task.CompletedTask;
}
