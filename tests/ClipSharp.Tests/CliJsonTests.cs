using System.Text.Json;
using ClipSharp.Cli;
using ClipSharp.Ipc;

namespace ClipSharp.Tests;

public sealed class CliJsonTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _socketPath;

    public CliJsonTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"clipsharp-cli-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "clips.db");
        _socketPath = Path.Combine(_tempDir, "unused.sock");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CliCommands_WithJsonFlag_EmitValidIpcResponseJson()
    {
        var (addCode, addOut) = await InvokeCliAsync("add", "hello json", "--kind", "text");
        Assert.Equal(0, addCode);
        var addResp = JsonSerializer.Deserialize(addOut, IpcJsonContext.Default.IpcResponse);
        Assert.NotNull(addResp);
        Assert.True(addResp.Ok);
        Assert.NotNull(addResp.Clip);
        Assert.Equal("hello json", addResp.Clip.Preview);

        var (listCode, listOut) = await InvokeCliAsync("list");
        Assert.Equal(0, listCode);
        var listResp = JsonSerializer.Deserialize(listOut, IpcJsonContext.Default.IpcResponse);
        Assert.NotNull(listResp);
        Assert.True(listResp.Ok);
        Assert.Single(listResp.Clips!);

        var (searchCode, searchOut) = await InvokeCliAsync("search", "json");
        Assert.Equal(0, searchCode);
        var searchResp = JsonSerializer.Deserialize(searchOut, IpcJsonContext.Default.IpcResponse);
        Assert.NotNull(searchResp);
        Assert.True(searchResp.Ok);
        Assert.Single(searchResp.Clips!);

        var (missingCode, missingOut) = await InvokeCliAsync("delete", "9999");
        Assert.Equal(1, missingCode);
        var missingResp = JsonSerializer.Deserialize(missingOut, IpcJsonContext.Default.IpcResponse);
        Assert.NotNull(missingResp);
        Assert.False(missingResp.Ok);
        Assert.Contains("not found", missingResp.Error);
    }

    private async Task<(int ExitCode, string StdOut)> InvokeCliAsync(params string[] args)
    {
        string[] fullArgs = ["--db", _dbPath, "--socket", _socketPath, "--json", .. args];
        var root = ClipCommands.BuildRootCommand();

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            var exitCode = await root.Parse(fullArgs).InvokeAsync();
            return (exitCode, sw.ToString().Trim());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }
}
