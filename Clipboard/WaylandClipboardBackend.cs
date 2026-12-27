using ClipSharp.Classification;

namespace ClipSharp.Clipboard;

/// <summary>
/// Wayland clipboard backend powered by <c>wl-paste</c> and <c>wl-copy</c>.
/// </summary>
public sealed class WaylandClipboardBackend : IClipboardBackend, IClipboardWatcher
{
    public string Name => "wayland-cli";

    public static bool IsAvailable() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
        ClipboardToolHelper.HasCommand("wl-paste") &&
        ClipboardToolHelper.HasCommand("wl-copy");

    public async Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default)
    {
        var mimes = await ClipboardToolHelper.ParseLinesAsync("wl-paste", ["--list-types"], ct);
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
            "wl-paste",
            ["--no-newline", "--type", selected.Value.Target],
            ct);

        if (content is null || content.Length == 0)
        {
            return null;
        }

        return new ClipboardPayload(selected.Value.NormalizedMime, content, mimes);
    }

    public Task WriteAsync(string mime, byte[] content, CancellationToken ct = default) =>
        ClipboardToolHelper.RunWriteBytesAsync("wl-copy", ["--type", mime], content, ct);

    public async Task WatchAsync(Func<Task> onChanged, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            using var process = ClipboardToolHelper.CreateProcess(
                "wl-paste",
                ["--watch", "echo", "1"],
                redirectOutput: true,
                redirectInput: false);

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start wl-paste --watch.");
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

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var line = await process.StandardOutput.ReadLineAsync(ct);
                    if (line is null)
                    {
                        break;
                    }

                    await onChanged();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }

            await process.WaitForExitAsync(ct);
            if (!ct.IsCancellationRequested)
            {
                // Brief backoff if wl-paste --watch exited unexpectedly (e.g. compositor hiccup).
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
    }
}
