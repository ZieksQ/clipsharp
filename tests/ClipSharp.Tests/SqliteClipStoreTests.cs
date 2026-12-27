using System.Text;
using ClipSharp.Models;
using ClipSharp.Storage;

namespace ClipSharp.Tests;

public sealed class SqliteClipStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public SqliteClipStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"clipsharp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "clips.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private SqliteClipStore CreateStore(int maxItemBytes = 1024, int maxHistoryItems = 50) =>
        new(new ClipOptions
        {
            DatabasePath = _dbPath,
            SocketPath = Path.Combine(_tempDir, "unused.sock"),
            MaxItemBytes = maxItemBytes,
            MaxHistoryItems = maxHistoryItems,
        });

    [Fact]
    public async Task AddAndDedupe_ReusesExistingIdAndSets0600Permissions()
    {
        var store = CreateStore();
        var bytes = Encoding.UTF8.GetBytes("hello world");

        var first = await store.AddAsync("text/plain", bytes, ClipKind.Text);
        await Task.Delay(5);
        var second = await store.AddAsync("text/plain", bytes, ClipKind.Text);

        Assert.Equal(first.Id, second.Id);
        Assert.True(second.UpdatedAt >= first.UpdatedAt);

        if (OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(_dbPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Fact]
    public async Task Add_RejectsEmptyAndOversizedContent()
    {
        var store = CreateStore(maxItemBytes: 8);

        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("text/plain", []));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("text/plain", new byte[9]));
    }

    [Fact]
    public async Task HistoryLimit_EvictsOldestUnpinnedItems()
    {
        var store = CreateStore(maxHistoryItems: 2);

        var c1 = await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("one"));
        await Task.Delay(5);
        var c2 = await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("two"));
        await Task.Delay(5);
        var c3 = await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("three"));

        var items = await store.ListAsync();
        Assert.Equal(2, items.Count);
        Assert.DoesNotContain(items, x => x.Id == c1.Id);
        Assert.Contains(items, x => x.Id == c2.Id);
        Assert.Contains(items, x => x.Id == c3.Id);
    }

    [Fact]
    public async Task ListSearchDeleteClear_WorkAsExpected()
    {
        var store = CreateStore();

        var textClip = await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("plain note"), ClipKind.Text);
        var linkClip = await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("https://example.com/100%"), ClipKind.Link);
        await store.AddAsync("text/plain", Encoding.UTF8.GetBytes("git status"), ClipKind.Command);

        var links = await store.ListAsync(ClipKind.Link);
        Assert.Single(links);
        Assert.Equal(linkClip.Id, links[0].Id);

        var search = await store.SearchAsync("100%");
        Assert.Single(search);
        Assert.Equal(linkClip.Id, search[0].Id);

        Assert.True(await store.DeleteAsync(textClip.Id));
        Assert.Null(await store.GetByIdAsync(textClip.Id));

        var cleared = await store.ClearAsync();
        Assert.Equal(2, cleared);
        Assert.Empty(await store.ListAsync());
    }
}
