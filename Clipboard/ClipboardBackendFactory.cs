namespace ClipSharp.Clipboard;

/// <summary>
/// Selects an <see cref="IClipboardBackend"/> based on explicit preference or active display environment.
/// </summary>
public static class ClipboardBackendFactory
{
    public static IClipboardBackend Detect(string? preferred = null, TimeSpan? pollInterval = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred) &&
            !string.Equals(preferred, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return preferred.Trim().ToLowerInvariant() switch
            {
                "wayland" => WaylandClipboardBackend.IsAvailable()
                    ? new WaylandClipboardBackend()
                    : throw new InvalidOperationException("Wayland backend requested, but WAYLAND_DISPLAY or wl-paste/wl-copy is unavailable."),
                "x11" => X11ClipboardBackend.IsAvailable()
                    ? new X11ClipboardBackend(pollInterval)
                    : throw new InvalidOperationException("X11 backend requested, but DISPLAY or xclip is unavailable."),
                "noop" => new NoopClipboardBackend(),
                _ => throw new ArgumentException($"Unknown clipboard backend '{preferred}'. Expected: auto, wayland, x11, noop."),
            };
        }

        if (WaylandClipboardBackend.IsAvailable())
        {
            return new WaylandClipboardBackend();
        }

        if (X11ClipboardBackend.IsAvailable())
        {
            return new X11ClipboardBackend(pollInterval);
        }

        return new NoopClipboardBackend();
    }
}
