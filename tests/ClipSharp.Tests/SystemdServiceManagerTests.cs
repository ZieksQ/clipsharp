using ClipSharp.Daemon;

namespace ClipSharp.Tests;

public sealed class SystemdServiceManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _unitPath;

    public SystemdServiceManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"clipsharp-svc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _unitPath = Path.Combine(_tempDir, "systemd", "user", SystemdServiceManager.ServiceName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildUnitContent_IncludesOptionalFlagsAndQuotesSpaces()
    {
        var content = SystemdServiceManager.BuildUnitContent(
            "/opt/my apps/clipsharp",
            dbPath: "/tmp/my db.db",
            socketPath: "/tmp/clip.sock",
            backend: "wayland");

        Assert.Contains("ExecStart=\"/opt/my apps/clipsharp\" daemon --db \"/tmp/my db.db\" --socket /tmp/clip.sock --backend wayland", content);
        Assert.Contains("WantedBy=graphical-session.target", content);
    }

    [Fact]
    public async Task InstallAndUninstall_WritesAndRemovesUnitFile()
    {
        var manager = new SystemdServiceManager(_unitPath);

        await manager.InstallAsync("/usr/local/bin/clipsharp", enableNow: false, runSystemctl: false);
        Assert.True(File.Exists(_unitPath));

        var text = await File.ReadAllTextAsync(_unitPath);
        Assert.Contains("ExecStart=/usr/local/bin/clipsharp daemon", text);

        var removed = await manager.UninstallAsync(runSystemctl: false);
        Assert.True(removed);
        Assert.False(File.Exists(_unitPath));

        var removedAgain = await manager.UninstallAsync(runSystemctl: false);
        Assert.False(removedAgain);
    }
}
