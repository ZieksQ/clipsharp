using ClipSharp.Classification;

namespace ClipSharp.Clipboard;

/// <summary>
/// X11 clipboard backend powered by <c>xclip</c> and optional <c>clipnotify</c> for event-driven capture.
/// </summary>
public sealed class X11ClipboardBackend : IClipboardBackend, IClipboardWatcher
{
    private readonly bool _hasClipnotify;
    private readonly TimeSpan _pollInterval;

    public X11ClipboardBackend(TimeSpan? pollInterval = null)
        : this(ClipboardToolHelper.HasCommand("clipnotify"), pollInterval)
    {
    }

    internal X11ClipboardBackend(bool hasClipnotify, TimeSpan? pollInterval = null)
    {
        _hasClipnotify = hasClipnotify;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
    }

    public string Name => _hasClipnotify ? "x11-clipnotify" : "x11-xclip";

    public static bool IsAvailable() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
        ClipboardToolHelper.HasCommand("xclip");

    public async Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default)
    {
        var mimes = await ClipboardToolHelper.ParseLinesAsync(
            "xclip",
            ["-o", "-selection", "clipboard", "-target", "TARGETS"],
            ct);

        if (mimes.Count == 0)
        {
            return null;
        }

        if (ClipboardToolHelper.ContainsSensitiveHint(mimes))
        {
            return new ClipboardPayload(ClipFilter.KdePasswordManagerHintMime, [], mimes);
        }

        var selected = ClipboardToolHelper.SelectPreferredMime(mimes);
        if (selected is null)
        {
            return null;
        }

        var content = await ClipboardToolHelper.RunReadBytesAsync(
            "xclip",
            ["-o", "-selection", "clipboard", "-target", selected.Value.Target],
            ct);

        if (content is null || content.Length == 0)
        {
            return null;
        }

        return new ClipboardPayload(selected.Value.NormalizedMime, content, mimes);
    }

    public Task WriteAsync(string mime, byte[] content, CancellationToken ct = default) =>
        ClipboardToolHelper.RunWriteBytesAsync(
            "xclip",
            ["-i", "-selection", "clipboard", "-target", mime],
            content,
            ct);

    public async Task WatchAsync(Func<Task> onChanged, CancellationToken ct = default)
    {
        if (!_hasClipnotify)
        {
            using var timer = new PeriodicTimer(_pollInterval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                await onChanged();
            }

            return;
        }

        while (!ct.IsCancellationRequested)
        {
            using var process = ClipboardToolHelper.CreateProcess(
                "clipnotify",
                [],
                redirectOutput: false,
                redirectInput: false);

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start clipnotify.");
            }

            using var registration = ct.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Ignore race if process already exited.
                }
            });

            await process.WaitForExitAsync(ct);
            if (process.ExitCode == 0)
            {
                await onChanged();
            }
            else if (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
    }
}
