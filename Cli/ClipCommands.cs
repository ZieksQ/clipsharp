using System.CommandLine;
using System.Text;
using System.Text.Json;
using ClipSharp.Classification;
using ClipSharp.Clipboard;
using ClipSharp.Daemon;
using ClipSharp.Ipc;
using ClipSharp.Models;
using ClipSharp.Storage;

namespace ClipSharp.Cli;

/// <summary>
/// Defines System.CommandLine commands and handlers for ClipSharp CLI and daemon modes.
/// </summary>
public static class ClipCommands
{
    private static readonly Option<string?> DbOption = new("--db")
    {
        Description = "Path to the SQLite database file",
        Recursive = true,
    };

    private static readonly Option<string?> SocketOption = new("--socket")
    {
        Description = "Path to the daemon Unix socket",
        Recursive = true,
    };

    private static readonly Option<bool> JsonOption = new("--json")
    {
        Description = "Output results as JSON",
        Recursive = true,
    };

    public static RootCommand BuildRootCommand()
    {
        var root = new RootCommand("ClipSharp — Linux clipboard manager");
        root.Options.Add(DbOption);
        root.Options.Add(SocketOption);
        root.Options.Add(JsonOption);

        root.Subcommands.Add(BuildDaemonCommand());
        root.Subcommands.Add(BuildPingCommand());
        root.Subcommands.Add(BuildAddCommand());
        root.Subcommands.Add(BuildListCommand());
        root.Subcommands.Add(BuildSearchCommand());
        root.Subcommands.Add(BuildCopyCommand());
        root.Subcommands.Add(BuildDeleteCommand());
        root.Subcommands.Add(BuildClearCommand());
        root.Subcommands.Add(BuildServiceCommand());

        return root;
    }

    private static Command BuildDaemonCommand()
    {
        var backendOpt = new Option<string>("--backend")
        {
            Description = "Clipboard backend to use (auto, wayland, x11, noop)",
            DefaultValueFactory = _ => "auto",
        };

        var cmd = new Command("daemon", "Run the background clipboard daemon");
        cmd.Options.Add(backendOpt);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var backendName = parseResult.GetValue(backendOpt);
            var store = new SqliteClipStore(options);

            IClipboardBackend clipboard;
            try
            {
                clipboard = ClipboardBackendFactory.Detect(backendName, options.PollInterval);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            var server = new DaemonServer(options, store, clipboard);

            Console.WriteLine($"clipsharp daemon listening on {options.SocketPath} (backend: {clipboard.Name})");
            await server.RunAsync(ct);
            return 0;
        });
        return cmd;
    }

    private static Command BuildPingCommand()
    {
        var cmd = new Command("ping", "Check if the daemon is running");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var response = await new IpcClient(options.SocketPath)
                .TrySendAsync(new IpcRequest { Action = "ping" }, ct)
                ?? IpcResponse.Failure($"Daemon is not running (socket: {options.SocketPath}).");

            return WriteResponse(
                parseResult,
                response,
                r => Console.WriteLine(r.Message ?? "pong"),
                "Unknown error.");
        });
        return cmd;
    }

    private static Command BuildAddCommand()
    {
        var textArg = new Argument<string?>("text")
        {
            Description = "Text to store (reads stdin when omitted)",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var mimeOpt = new Option<string>("--mime")
        {
            Description = "MIME type of the clip",
            DefaultValueFactory = _ => "text/plain",
        };
        var kindOpt = new Option<string>("--kind")
        {
            Description = "Clip kind (text, link, command)",
            DefaultValueFactory = _ => "text",
        };

        var cmd = new Command("add", "Store a new clip");
        cmd.Arguments.Add(textArg);
        cmd.Options.Add(mimeOpt);
        cmd.Options.Add(kindOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var text = parseResult.GetValue(textArg);
            var mime = parseResult.GetValue(mimeOpt) ?? "text/plain";
            var kindStr = parseResult.GetValue(kindOpt) ?? "text";

            if (!ClipKindExtensions.TryParse(kindStr, out var kind))
            {
                Console.Error.WriteLine($"Invalid kind '{kindStr}'. Expected: text, link, command.");
                return 1;
            }

            byte[] content;
            if (text is not null)
            {
                content = Encoding.UTF8.GetBytes(text);
            }
            else if (Console.IsInputRedirected)
            {
                using var ms = new MemoryStream();
                await Console.OpenStandardInput().CopyToAsync(ms, ct);
                content = ms.ToArray();
            }
            else
            {
                Console.Error.WriteLine("Provide text argument or pipe content via stdin.");
                return 1;
            }

            if (ClipFilter.ShouldIgnore([mime], content, options.MaxItemBytes))
            {
                Console.Error.WriteLine($"Clip ignored (empty or exceeds {options.MaxItemBytes} bytes).");
                return 1;
            }

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest
                {
                    Action = "add",
                    Mime = mime,
                    ContentBase64 = Convert.ToBase64String(content),
                    Kind = kind.ToDbValue(),
                },
                async store =>
                {
                    var clip = await store.AddAsync(mime, content, kind, ct);
                    return IpcResponse.Success(clip: ClipSummaryDto.FromClip(clip));
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                r => Console.WriteLine($"Stored clip #{r.Clip!.Id} ({r.Clip.Kind}, {r.Clip.SizeBytes} bytes)"),
                "Failed to add clip.");
        });

        return cmd;
    }

    private static Command BuildListCommand()
    {
        var kindOpt = new Option<string?>("--kind") { Description = "Filter by kind (text, link, command)" };
        var limitOpt = new Option<int>("--limit")
        {
            Description = "Maximum number of clips to display",
            DefaultValueFactory = _ => 20,
        };

        var cmd = new Command("list", "Show clipboard history");
        cmd.Options.Add(kindOpt);
        cmd.Options.Add(limitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var kindStr = parseResult.GetValue(kindOpt);
            var limit = parseResult.GetValue(limitOpt);

            if (!TryParseOptionalKind(kindStr, out var kindFilter))
            {
                Console.Error.WriteLine($"Invalid kind '{kindStr}'. Expected: text, link, command.");
                return 1;
            }

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest
                {
                    Action = "list",
                    Kind = kindFilter?.ToDbValue(),
                    Limit = limit,
                },
                async store =>
                {
                    var clips = await store.ListAsync(kindFilter, limit, ct);
                    return IpcResponse.Success(clips: clips.Select(ClipSummaryDto.FromClip).ToList());
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                r => PrintClips(r.Clips ?? []),
                "Failed to list clips.");
        });

        return cmd;
    }

    private static Command BuildSearchCommand()
    {
        var queryArg = new Argument<string>("query") { Description = "Text to search for" };
        var kindOpt = new Option<string?>("--kind") { Description = "Filter by kind (text, link, command)" };
        var limitOpt = new Option<int>("--limit")
        {
            Description = "Maximum number of clips to display",
            DefaultValueFactory = _ => 20,
        };

        var cmd = new Command("search", "Search stored clips");
        cmd.Arguments.Add(queryArg);
        cmd.Options.Add(kindOpt);
        cmd.Options.Add(limitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var query = parseResult.GetValue(queryArg)!;
            var kindStr = parseResult.GetValue(kindOpt);
            var limit = parseResult.GetValue(limitOpt);

            if (!TryParseOptionalKind(kindStr, out var kindFilter))
            {
                Console.Error.WriteLine($"Invalid kind '{kindStr}'. Expected: text, link, command.");
                return 1;
            }

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest
                {
                    Action = "search",
                    Query = query,
                    Kind = kindFilter?.ToDbValue(),
                    Limit = limit,
                },
                async store =>
                {
                    var clips = await store.SearchAsync(query, kindFilter, limit, ct);
                    return IpcResponse.Success(clips: clips.Select(ClipSummaryDto.FromClip).ToList());
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                r => PrintClips(r.Clips ?? []),
                "Failed to search clips.");
        });

        return cmd;
    }

    private static Command BuildCopyCommand()
    {
        var idArg = new Argument<long>("id") { Description = "Clip ID to restore" };
        var cmd = new Command("copy", "Restore a clip to the system clipboard");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var id = parseResult.GetValue(idArg);

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest { Action = "copy", Id = id },
                async store =>
                {
                    var clip = await store.GetByIdAsync(id, ct);
                    if (clip is null)
                    {
                        return IpcResponse.Failure($"Clip {id} not found.");
                    }

                    var backend = ClipboardBackendFactory.Detect();
                    await backend.WriteAsync(clip.Mime, clip.Content, ct);
                    return IpcResponse.Success(clip: ClipSummaryDto.FromClip(clip));
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                r => Console.WriteLine($"Copied clip #{r.Clip!.Id} ({r.Clip.SizeBytes} bytes)"),
                $"Failed to copy clip {id}.");
        });

        return cmd;
    }

    private static Command BuildDeleteCommand()
    {
        var idArg = new Argument<long>("id") { Description = "Clip ID to delete" };
        var cmd = new Command("delete", "Delete a clip");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var id = parseResult.GetValue(idArg);

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest { Action = "delete", Id = id },
                async store =>
                {
                    var deleted = await store.DeleteAsync(id, ct);
                    return deleted
                        ? IpcResponse.Success(affected: 1)
                        : IpcResponse.Failure($"Clip {id} not found.");
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                _ => Console.WriteLine($"Deleted clip #{id}"),
                $"Failed to delete clip {id}.");
        });

        return cmd;
    }

    private static Command BuildClearCommand()
    {
        var allOpt = new Option<bool>("--all") { Description = "Also delete pinned clips" };
        var cmd = new Command("clear", "Clear clipboard history");
        cmd.Options.Add(allOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var options = CreateOptions(parseResult);
            var includePinned = parseResult.GetValue(allOpt);

            var response = await ExecuteWithFallbackAsync(
                options,
                new IpcRequest { Action = "clear", IncludePinned = includePinned },
                async store =>
                {
                    var count = await store.ClearAsync(includePinned, ct);
                    return IpcResponse.Success(affected: count);
                },
                ct);

            return WriteResponse(
                parseResult,
                response,
                r => Console.WriteLine($"Cleared {r.Affected} clip(s)"),
                "Failed to clear history.");
        });

        return cmd;
    }

    private static Command BuildServiceCommand()
    {
        var serviceCmd = new Command("service", "Manage the systemd --user daemon service");

        var execOpt = new Option<string?>("--exec")
        {
            Description = "Path to the clipsharp executable (defaults to current binary)",
        };
        var backendOpt = new Option<string?>("--backend")
        {
            Description = "Clipboard backend for the service (auto, wayland, x11, noop)",
        };
        var noEnableOpt = new Option<bool>("--no-enable")
        {
            Description = "Write unit file and reload systemd without enabling/starting it",
        };

        var installCmd = new Command("install", "Install ~/.config/systemd/user/clipsharp.service");
        installCmd.Options.Add(execOpt);
        installCmd.Options.Add(backendOpt);
        installCmd.Options.Add(noEnableOpt);
        installCmd.SetAction(async (parseResult, ct) =>
        {
            var execPath = parseResult.GetValue(execOpt) ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(execPath))
            {
                Console.Error.WriteLine("Could not determine executable path. Pass --exec <path>.");
                return 1;
            }

            var dbPath = parseResult.GetValue(DbOption);
            var socketPath = parseResult.GetValue(SocketOption);
            var backend = parseResult.GetValue(backendOpt);
            var enableNow = !parseResult.GetValue(noEnableOpt);

            var manager = new SystemdServiceManager();
            try
            {
                await manager.InstallAsync(
                    Path.GetFullPath(execPath),
                    dbPath,
                    socketPath,
                    backend,
                    enableNow: enableNow,
                    runSystemctl: true,
                    ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            Console.WriteLine(enableNow
                ? $"Installed and started {manager.UnitFilePath}"
                : $"Installed {manager.UnitFilePath}");
            return 0;
        });

        var uninstallCmd = new Command("uninstall", "Stop, disable, and remove clipsharp.service");
        uninstallCmd.SetAction(async (_, ct) =>
        {
            var manager = new SystemdServiceManager();
            var removed = await manager.UninstallAsync(runSystemctl: true, ct);
            Console.WriteLine(removed
                ? $"Removed {manager.UnitFilePath}"
                : $"Service unit not found at {manager.UnitFilePath}");
            return 0;
        });

        var statusCmd = new Command("status", "Show systemd --user status for clipsharp.service");
        statusCmd.SetAction(async (_, ct) =>
        {
            var manager = new SystemdServiceManager();
            var (exists, exitCode, output) = await manager.StatusAsync(ct);
            Console.WriteLine($"Unit file: {manager.UnitFilePath} ({(exists ? "present" : "missing")})");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Console.WriteLine(output);
            }

            return exitCode;
        });

        serviceCmd.Subcommands.Add(installCmd);
        serviceCmd.Subcommands.Add(uninstallCmd);
        serviceCmd.Subcommands.Add(statusCmd);
        return serviceCmd;
    }

    private static int WriteResponse(
        ParseResult parseResult,
        IpcResponse response,
        Action<IpcResponse> printHuman,
        string fallbackError)
    {
        if (parseResult.GetValue(JsonOption))
        {
            Console.WriteLine(JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse));
            return response.Ok ? 0 : 1;
        }

        if (!response.Ok)
        {
            Console.Error.WriteLine(response.Error ?? fallbackError);
            return 1;
        }

        printHuman(response);
        return 0;
    }

    private static ClipOptions CreateOptions(ParseResult parseResult) =>
        ClipOptions.CreateDefault(
            parseResult.GetValue(DbOption),
            parseResult.GetValue(SocketOption));

    private static async Task<IpcResponse> ExecuteWithFallbackAsync(
        ClipOptions options,
        IpcRequest request,
        Func<IClipStore, Task<IpcResponse>> directHandler,
        CancellationToken ct)
    {
        var client = new IpcClient(options.SocketPath);
        var ipcResponse = await client.TrySendAsync(request, ct);
        if (ipcResponse is not null)
        {
            return ipcResponse;
        }

        var store = new SqliteClipStore(options);
        return await directHandler(store);
    }

    private static bool TryParseOptionalKind(string? kindStr, out ClipKind? kind)
    {
        if (string.IsNullOrWhiteSpace(kindStr))
        {
            kind = null;
            return true;
        }

        if (ClipKindExtensions.TryParse(kindStr, out var parsed))
        {
            kind = parsed;
            return true;
        }

        kind = null;
        return false;
    }

    private static void PrintClips(IReadOnlyList<ClipSummaryDto> clips)
    {
        if (clips.Count == 0)
        {
            Console.WriteLine("No clips found.");
            return;
        }

        foreach (var clip in clips)
        {
            var pinMarker = clip.Pinned ? "*" : " ";
            Console.WriteLine($"{clip.Id,4} {pinMarker} [{clip.Kind,-7}] {clip.Preview}");
        }
    }
}
