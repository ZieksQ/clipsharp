namespace ClipSharp.Models;

/// <summary>
/// Runtime configuration for storage, daemon IPC, and retention limits.
/// </summary>
public sealed class ClipOptions
{
    public const int DefaultMaxItemBytes = 1024 * 1024; // 1 MiB
    public const int DefaultMaxHistoryItems = 500;

    public required string DatabasePath { get; init; }
    public required string SocketPath { get; init; }
    public int MaxItemBytes { get; init; } = DefaultMaxItemBytes;
    public int MaxHistoryItems { get; init; } = DefaultMaxHistoryItems;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public static ClipOptions CreateDefault(string? databasePath = null, string? socketPath = null)
    {
        var db = !string.IsNullOrWhiteSpace(databasePath)
            ? Path.GetFullPath(databasePath)
            : GetDefaultDatabasePath();

        var sock = !string.IsNullOrWhiteSpace(socketPath)
            ? Path.GetFullPath(socketPath)
            : GetDefaultSocketPath();

        return new ClipOptions
        {
            DatabasePath = db,
            SocketPath = sock,
        };
    }

    private static string GetDefaultDatabasePath()
    {
        var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdgData)
            ? xdgData
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "share");

        return Path.Combine(baseDir, "clipsharp", "clips.db");
    }

    private static string GetDefaultSocketPath()
    {
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdgRuntime))
        {
            return Path.Combine(xdgRuntime, "clipsharp.sock");
        }

        var user = Environment.UserName;
        var safeUser = string.IsNullOrWhiteSpace(user) ? "user" : user;
        return Path.Combine(Path.GetTempPath(), $"clipsharp-{safeUser}.sock");
    }
}
