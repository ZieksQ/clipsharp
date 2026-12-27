# ClipSharp

A Linux clipboard manager backend built with **.NET 10 Native AOT** and **SQLite**.

A single binary acts as both the background **daemon** (watching the clipboard and serving requests over a Unix domain socket) and the **CLI client** (with direct SQLite fallback when the daemon is not running).

## Features

- **SQLite storage** (`Microsoft.Data.Sqlite`) with SHA-256 deduplication, 1 MiB item size cap, and 500-item history retention.
- **Wayland & X11 capture** using existing system tools:
  - **Wayland**: `wl-paste --watch` + `wl-copy`
  - **X11**: `xclip` + `clipnotify` (falls back to polling when `clipnotify` is not installed)
- **Unix domain socket IPC** with source-generated `System.Text.Json` (Native AOT compatible).
- **Security**: Skips `x-kde-passwordManagerHint` items and restricts the SQLite database and Unix socket to `0600`.
- **systemd integration**: Built-in `service install`, `service uninstall`, and `service status` commands for `~/.config/systemd/user/clipsharp.service`.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/) (to build/publish)
- **Wayland**: `wl-clipboard` (`wl-paste`, `wl-copy`)
- **X11**: `xclip` (and optionally `clipnotify` for event-driven capture)

## Build & Publish

Build for development:
```bash
dotnet build clipsharp.csproj
```

Publish a standalone Native AOT binary:
```bash
dotnet publish clipsharp.csproj -c Release -o ./publish
```

Optional installation to `~/.local/bin`:
```bash
install -Dm755 ./publish/clipsharp ~/.local/bin/clipsharp
```

## Usage

### Run the Daemon
```bash
clipsharp daemon
# Optional backend override: --backend auto | wayland | x11 | noop
```

### CLI Commands

| Command | Description |
|---|---|
| `clipsharp daemon [--backend <name>]` | Run the background clipboard daemon |
| `clipsharp ping` | Check if the daemon is running over the Unix socket |
| `clipsharp add [text] [--mime <m>] [--kind <k>]` | Store a clip from argument or `stdin` (`text`, `link`, `command`) |
| `clipsharp list [--kind <k>] [--limit <n>]` | Show clipboard history |
| `clipsharp search <query> [--kind <k>] [--limit <n>]` | Search stored text clips |
| `clipsharp copy <id>` | Restore clip `<id>` to the system clipboard |
| `clipsharp delete <id>` | Delete clip `<id>` |
| `clipsharp clear [--all]` | Clear history (`--all` includes pinned items) |
| `clipsharp service install [--exec <path>] [--backend <name>] [--no-enable]` | Install and start `clipsharp.service` (`systemd --user`) |
| `clipsharp service status` | Show `systemd --user` service status |
| `clipsharp service uninstall` | Stop, disable, and remove `clipsharp.service` |

Global options available on all commands:
- `--db <path>` — Override the SQLite database path (default: `$XDG_DATA_HOME/clipsharp/clips.db` or `~/.local/share/clipsharp/clips.db`)
- `--socket <path>` — Override the Unix socket path (default: `$XDG_RUNTIME_DIR/clipsharp.sock`)

## Project Structure

```text
clipsharp/
├── Program.cs              # Thin entry point
├── Models/                 # Clip, ClipKind, ClipOptions
├── Storage/                # IClipStore and SqliteClipStore
├── Ipc/                    # IPC DTOs, JsonSerializerContext, length-prefixed framing
├── Clipboard/              # Wayland, X11, and Noop clipboard backends
├── Classification/         # Sensitive-item and payload filtering
├── Daemon/                 # DaemonServer and SystemdServiceManager
├── Cli/                    # System.CommandLine commands and IpcClient
└── tests/ClipSharp.Tests/  # xUnit test suite
```

## Tests

```bash
dotnet test tests/ClipSharp.Tests/ClipSharp.Tests.csproj
```
