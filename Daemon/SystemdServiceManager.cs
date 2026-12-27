using System.Diagnostics;
using System.Text;

namespace ClipSharp.Daemon;

/// <summary>
/// Manages the user-level systemd service unit (<c>clipsharp.service</c>).
/// </summary>
public sealed class SystemdServiceManager
{
    public const string ServiceName = "clipsharp.service";

    public string UnitFilePath { get; }

    public SystemdServiceManager(string? unitFilePath = null)
    {
        UnitFilePath = string.IsNullOrWhiteSpace(unitFilePath)
            ? GetDefaultUnitFilePath()
            : Path.GetFullPath(unitFilePath);
    }

    public static string GetDefaultUnitFilePath()
    {
        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var configBase = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config");

        return Path.Combine(configBase, "systemd", "user", ServiceName);
    }

    public static string BuildUnitContent(
        string executablePath,
        string? dbPath = null,
        string? socketPath = null,
        string? backend = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        var execArgs = new StringBuilder();
        execArgs.Append(QuoteSystemdArg(executablePath));
        execArgs.Append(" daemon");

        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            execArgs.Append(" --db ").Append(QuoteSystemdArg(Path.GetFullPath(dbPath)));
        }

        if (!string.IsNullOrWhiteSpace(socketPath))
        {
            execArgs.Append(" --socket ").Append(QuoteSystemdArg(Path.GetFullPath(socketPath)));
        }

        if (!string.IsNullOrWhiteSpace(backend) &&
            !string.Equals(backend, "auto", StringComparison.OrdinalIgnoreCase))
        {
            execArgs.Append(" --backend ").Append(QuoteSystemdArg(backend));
        }

        return $"""
            [Unit]
            Description=ClipSharp clipboard daemon
            After=graphical-session.target

            [Service]
            ExecStart={execArgs}
            Restart=on-failure
            RestartSec=2

            [Install]
            WantedBy=graphical-session.target
            """;
    }

    public async Task InstallAsync(
        string executablePath,
        string? dbPath = null,
        string? socketPath = null,
        string? backend = null,
        bool enableNow = true,
        bool runSystemctl = true,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(UnitFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var content = BuildUnitContent(executablePath, dbPath, socketPath, backend);
        await File.WriteAllTextAsync(UnitFilePath, content + Environment.NewLine, ct);

        if (!runSystemctl)
        {
            return;
        }

        await RunSystemctlOrThrowAsync(["--user", "daemon-reload"], ct);
        if (enableNow)
        {
            await RunSystemctlOrThrowAsync(["--user", "enable", "--now", ServiceName], ct);
        }
    }

    public async Task<bool> UninstallAsync(bool runSystemctl = true, CancellationToken ct = default)
    {
        if (runSystemctl)
        {
            // Ignore non-zero exit if the service was not enabled or active.
            await RunSystemctlAsync(["--user", "disable", "--now", ServiceName], ct);
        }

        var existed = File.Exists(UnitFilePath);
        if (existed)
        {
            File.Delete(UnitFilePath);
        }

        if (runSystemctl)
        {
            await RunSystemctlAsync(["--user", "daemon-reload"], ct);
        }

        return existed;
    }

    public async Task<(bool UnitExists, int ExitCode, string Output)> StatusAsync(CancellationToken ct = default)
    {
        var exists = File.Exists(UnitFilePath);
        var (exitCode, output) = await RunSystemctlAsync(
            ["--user", "status", ServiceName, "--no-pager"],
            ct);

        return (exists, exitCode, output);
    }

    private static async Task RunSystemctlOrThrowAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var (exitCode, output) = await RunSystemctlAsync(args, ct);
        if (exitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(output) ? $"exit code {exitCode}" : output.Trim();
            throw new InvalidOperationException($"systemctl {string.Join(' ', args)} failed: {detail}");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunSystemctlAsync(
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "systemctl",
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
            throw new InvalidOperationException("Failed to start systemctl.");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct));

        var combined = string.Concat(stdoutTask.Result, stderrTask.Result).Trim();
        return (process.ExitCode, combined);
    }

    private static string QuoteSystemdArg(string value) =>
        value.Contains(' ') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : value;
}
