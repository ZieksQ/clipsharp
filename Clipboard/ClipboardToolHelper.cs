using System.Diagnostics;
using System.Text;
using ClipSharp.Classification;

namespace ClipSharp.Clipboard;

/// <summary>
/// Shared helpers for external CLI clipboard tools (PATH lookup, process I/O, MIME selection).
/// </summary>
internal static class ClipboardToolHelper
{
    private static readonly string[] PreferredTextMimes =
    [
        "text/plain;charset=utf-8",
        "UTF8_STRING",
        "text/plain",
        "STRING",
        "TEXT",
    ];

    public static bool HasCommand(string command)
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

    public static bool ContainsSensitiveHint(IReadOnlyList<string> mimes)
    {
        foreach (var mime in mimes)
        {
            if (string.Equals(mime, ClipFilter.KdePasswordManagerHintMime, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Picks the best supported MIME type from the advertised targets, returning both
    /// the raw target name to request and the normalized MIME type to store.
    /// </summary>
    public static (string Target, string NormalizedMime)? SelectPreferredMime(IReadOnlyList<string> mimes)
    {
        foreach (var candidate in PreferredTextMimes)
        {
            foreach (var mime in mimes)
            {
                if (string.Equals(mime, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = candidate.Contains("STRING", StringComparison.Ordinal) ||
                                     string.Equals(candidate, "TEXT", StringComparison.Ordinal)
                        ? "text/plain"
                        : mime;
                    return (mime, normalized);
                }
            }
        }

        foreach (var mime in mimes)
        {
            if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                return (mime, mime);
            }
        }

        return null;
    }

    public static async Task<IReadOnlyList<string>> ParseLinesAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var bytes = await RunReadBytesAsync(fileName, args, ct);
        if (bytes is null || bytes.Length == 0)
        {
            return [];
        }

        var output = Encoding.UTF8.GetString(bytes);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static async Task<byte[]?> RunReadBytesAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        using var process = CreateProcess(fileName, args, redirectOutput: true, redirectInput: false);
        if (!process.Start())
        {
            return null;
        }

        using var ms = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await process.WaitForExitAsync(ct);

        return process.ExitCode == 0 ? ms.ToArray() : null;
    }

    public static async Task RunWriteBytesAsync(
        string fileName,
        IReadOnlyList<string> args,
        byte[] content,
        CancellationToken ct)
    {
        // Do not redirect stdout/stderr here: wl-copy and xclip fork a background
        // selection-owner child that can inherit open pipes and cause ReadToEnd to hang.
        using var process = CreateProcess(fileName, args, redirectOutput: false, redirectInput: true);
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
            throw new InvalidOperationException($"{fileName} exited with code {process.ExitCode}.");
        }
    }

    public static Process CreateProcess(
        string fileName,
        IReadOnlyList<string> args,
        bool redirectOutput,
        bool redirectInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardInput = redirectInput,
            RedirectStandardError = false,
            UseShellExecute = false,
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return new Process { StartInfo = startInfo };
    }
}
