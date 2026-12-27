using System.Text;
using ClipSharp.Cli;
using ClipSharp.Clipboard;
using ClipSharp.Daemon;
using ClipSharp.Ipc;
using ClipSharp.Models;
using ClipSharp.Storage;

namespace ClipSharp.Tests;

public sealed class DaemonIpcTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _socketPath;

    public DaemonIpcTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"clipsharp-ipc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "clips.db");
        _socketPath = Path.Combine(_tempDir, "clipsharp.sock");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task UnixSocketIpc_SupportsFullCrudAndCopyRestore()
    {
        var options = new ClipOptions
        {
            DatabasePath = _dbPath,
            SocketPath = _socketPath,
            PollInterval = TimeSpan.FromMilliseconds(50),
        };
        var store = new SqliteClipStore(options);
        var clipboard = new FakeClipboardBackend();
        var server = new DaemonServer(options, store, clipboard);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForSocketAsync(_socketPath, cts.Token);

        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(_socketPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        var client = new IpcClient(_socketPath);

        var ping = await client.TrySendAsync(new IpcRequest { Action = "ping" }, cts.Token);
        Assert.NotNull(ping);
        Assert.True(ping.Ok);
        Assert.Contains("fake", ping.Message);

        var add = await client.TrySendAsync(new IpcRequest
        {
            Action = "add",
            Mime = "text/plain",
            ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://dotnet.microsoft.com")),
            Kind = "link",
        }, cts.Token);
        Assert.NotNull(add);
        Assert.True(add.Ok);
        Assert.NotNull(add.Clip);

        var list = await client.TrySendAsync(new IpcRequest { Action = "list", Kind = "link" }, cts.Token);
        Assert.NotNull(list);
        Assert.True(list.Ok);
        Assert.Single(list.Clips!);

        var search = await client.TrySendAsync(new IpcRequest { Action = "search", Query = "dotnet" }, cts.Token);
        Assert.NotNull(search);
        Assert.True(search.Ok);
        Assert.Single(search.Clips!);

        var copy = await client.TrySendAsync(new IpcRequest { Action = "copy", Id = add.Clip.Id }, cts.Token);
        Assert.NotNull(copy);
        Assert.True(copy.Ok);
        Assert.Equal("text/plain", clipboard.LastWrittenMime);
        Assert.Equal("https://dotnet.microsoft.com", Encoding.UTF8.GetString(clipboard.LastWrittenContent!));

        var delete = await client.TrySendAsync(new IpcRequest { Action = "delete", Id = add.Clip.Id }, cts.Token);
        Assert.NotNull(delete);
        Assert.True(delete.Ok);
        Assert.Equal(1, delete.Affected);

        var clear = await client.TrySendAsync(new IpcRequest { Action = "clear" }, cts.Token);
        Assert.NotNull(clear);
        Assert.True(clear.Ok);

        await cts.CancelAsync();
        await serverTask;
        Assert.False(File.Exists(_socketPath));
    }

    [Fact]
    public async Task WatcherDrivenCapture_PersistsNewClipsAndSkipsSensitiveItems()
    {
        var options = new ClipOptions
        {
            DatabasePath = _dbPath,
            SocketPath = _socketPath,
        };
        var store = new SqliteClipStore(options);
        var clipboard = new WatchingFakeClipboardBackend();
        var server = new DaemonServer(options, store, clipboard);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForSocketAsync(_socketPath, cts.Token);

        // 1. Sensitive item should be ignored
        await clipboard.TriggerChangeAsync(new ClipboardPayload(
            ClipSharp.Classification.ClipFilter.KdePasswordManagerHintMime,
            [],
            ["text/plain", ClipSharp.Classification.ClipFilter.KdePasswordManagerHintMime]));

        // 2. Normal item should be captured
        await clipboard.TriggerChangeAsync(new ClipboardPayload(
            "text/plain",
            Encoding.UTF8.GetBytes("captured via watcher"),
            ["text/plain"]));

        // 3. Duplicate item should not create a second entry
        await clipboard.TriggerChangeAsync(new ClipboardPayload(
            "text/plain",
            Encoding.UTF8.GetBytes("captured via watcher"),
            ["text/plain"]));

        var stored = await store.ListAsync(ct: cts.Token);
        Assert.Single(stored);
        Assert.Equal("captured via watcher", Encoding.UTF8.GetString(stored[0].Content));

        await cts.CancelAsync();
        await serverTask;
    }

    private static async Task WaitForSocketAsync(string socketPath, CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            if (File.Exists(socketPath))
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        throw new TimeoutException($"Timed out waiting for Unix socket at {socketPath}.");
    }

    private sealed class FakeClipboardBackend : IClipboardBackend
    {
        public string Name => "fake";
        public string? LastWrittenMime { get; private set; }
        public byte[]? LastWrittenContent { get; private set; }

        public Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult<ClipboardPayload?>(null);

        public Task WriteAsync(string mime, byte[] content, CancellationToken ct = default)
        {
            LastWrittenMime = mime;
            LastWrittenContent = content;
            return Task.CompletedTask;
        }
    }

    private sealed class WatchingFakeClipboardBackend : IClipboardBackend, IClipboardWatcher
    {
        private ClipboardPayload? _current;
        private Func<Task>? _onChanged;

        public string Name => "watching-fake";

        public Task<ClipboardPayload?> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(_current);

        public Task WriteAsync(string mime, byte[] content, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task WatchAsync(Func<Task> onChanged, CancellationToken ct = default)
        {
            _onChanged = onChanged;
            await Task.Delay(Timeout.Infinite, ct);
        }

        public async Task TriggerChangeAsync(ClipboardPayload payload)
        {
            _current = payload;
            for (var i = 0; i < 50 && _onChanged is null; i++)
            {
                await Task.Delay(10);
            }

            if (_onChanged is null)
            {
                throw new InvalidOperationException("Watcher did not register in time.");
            }

            await _onChanged();
        }
    }
}
