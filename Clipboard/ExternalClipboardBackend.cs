using System.Diagnostics;
using ClipSharp.Classification;

namespace ClipSharp.Clipboard;

/// <summary>
/// Clipboard backend that delegates to Wayland (wl-paste/wl-copy) or X11 (xclip) CLI tools.
/// </summary>
public sealed class ExternalClipboardBackend : IClipboardBackend
{
    private enum DisplayBackend
    {
        Wayland,
        X11,
    }

    private readonly DisplayBackend _backend;

    private ExternalClipboardBackend(DisplayBackend backend)
    {
        _backend = backend;
    }

    public string Name => _backend == DisplayBackend.Wayland ? "wayland-cli" : "x11-cli";

    /// <summary>
    /// Detects the active display server and available CLI clipboard tools, falling back to <see cref="NoopClipboardBackend"/>.
    /// </summary>
    public static IClipboardBackend Detect()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
            HasCommand("wl-paste") && HasCommand("wl-copy"))
        {
            return new ExternalClipboardBackend(DisplayBackend.Wayland);
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
            HasCommand("xclip"))
        {
            return new ExternalClipboardBackend(DisplayBackend.X11);
        }

        return new NoopClipboardBackend();
    }

    public async Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default)
    {
        var mimes = await ListMimesAsync(ct);
        if (mimes.Count == 0)
        {
            return null;
        }

        foreach (var mime in mimes)
        {
            if (string.Equals(mime, ClipFilter.KdePasswordManagerHintMime, StringComparison.OrdinalIgnoreCase))
            {
                return new ClipboardPayload(mime, [], mimes);
            }
        }

        var selectedMime = SelectPreferredMime(mimes);
        if (selectedMime is null)
        {
            return null;
        }

        var content = _backend == DisplayBackend.Wayland
            ? await RunReadBytesAsync("wl-paste", ["--no-newline", "--type", selectedMime], ct)
            : await RunReadBytesAsync("xclip", ["-o", "-selection", "clipboard", "-t", selectedMime], ct);

        if (content is null || content.Length == 0)
        {
            return null;
        }

        return new ClipboardPayload(selectedMime, content, mimes);
    }

    public async Task WriteAsync(string mime, byte[] content, CancellationToken ct = default)
    {
        var (fileName, args) = _backend == DisplayBackend.Wayland
            ? ("wl-copy", new[] { "--type", mime })
            : ("xclip", new[] { "-i", "-selection", "clipboard", "-t", mime });

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };

        foreach (var arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start {fileName}.");
        }

        await process.StandardInput.BaseStream.WriteAsync(content, ct);
        await process.StandardInput.BaseStream.FlushAsync(ct);
        process.StandardInput.Close();

        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            var err = await process.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException($"{fileName} exited with code {process.ExitCode}: {err.Trim()}");
        }
    }

    private async Task<IReadOnlyList<string>> ListMimesAsync(CancellationToken ct)
    {
        var bytes = _backend == DisplayBackend.Wayland
            ? await RunReadBytesAsync("wl-paste", ["--list-types"], ct)
            : await RunReadBytesAsync("xclip", ["-o", "-selection", "clipboard", "-t", "TARGETS"], ct);

        if (bytes is null || bytes.Length == 0)
        {
            return [];
        }

        var output = System.Text.Encoding.UTF8.GetString(bytes);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines;
    }

    private static string? SelectPreferredMime(IReadOnlyList<string> mimes)
    {
        string[] preferred =
        [
            "text/plain;charset=utf-8",
            "UTF8_STRING",
            "text/plain",
            "STRING",
            "TEXT",
        ];

        foreach (var candidate in preferred)
        {
            foreach (var mime in mimes)
            {
                if (string.Equals(mime, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate.Contains("STRING", StringComparison.Ordinal) ? "text/plain" : mime;
                }
            }
        }

        foreach (var mime in mimes)
        {
            if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                return mime;
            }
        }

        return null;
    }

    private static async Task<byte[]?> RunReadBytesAsync(
        string fileName,
        string[] args,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };

        foreach (var arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        if (!process.Start())
        {
            return null;
        }

        using var ms = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await process.WaitForExitAsync(ct);

        return process.ExitCode == 0 ? ms.ToArray() : null;
    }

    private static bool HasCommand(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var fullPath = Path.Combine(dir, command);
            if (File.Exists(fullPath))
            {
                return true;
            }
        }

        return false;
    }
}
