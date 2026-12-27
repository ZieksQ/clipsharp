using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ClipSharp.Models;
using Microsoft.Data.Sqlite;

namespace ClipSharp.Storage;

/// <summary>
/// SQLite-backed implementation of <see cref="IClipStore"/> with dedupe, retention, and 0600 file permissions.
/// </summary>
public sealed class SqliteClipStore : IClipStore
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS clips (
          id          INTEGER PRIMARY KEY AUTOINCREMENT,
          mime        TEXT    NOT NULL,
          content     BLOB    NOT NULL,
          hash        TEXT    NOT NULL UNIQUE,
          kind        TEXT    NOT NULL DEFAULT 'text',
          kind_locked INTEGER NOT NULL DEFAULT 0,
          pinned      INTEGER NOT NULL DEFAULT 0,
          updated_at  INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_clips_updated_at ON clips(updated_at DESC, id DESC);
        """;

    private readonly string _connectionString;
    private readonly ClipOptions _options;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    static SqliteClipStore()
    {
        NativeLibrary.SetDllImportResolver(
            typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
            static (libraryName, assembly, searchPath) =>
            {
                if (OperatingSystem.IsLinux() &&
                    string.Equals(libraryName, "sqlite3", StringComparison.Ordinal) &&
                    NativeLibrary.TryLoad("libsqlite3.so.0", assembly, searchPath, out var handle))
                {
                    return handle;
                }

                return IntPtr.Zero;
            });

        SQLitePCL.Batteries_V2.Init();
    }

    public SqliteClipStore(ClipOptions options)
    {
        _options = options;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
    }

    public async Task<Clip> AddAsync(
        string mime,
        byte[] content,
        ClipKind kind = ClipKind.Text,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mime);
        ArgumentNullException.ThrowIfNull(content);

        if (content.Length == 0)
        {
            throw new ArgumentException("Clip content cannot be empty.", nameof(content));
        }

        if (content.Length > _options.MaxItemBytes)
        {
            throw new ArgumentException(
                $"Clip content exceeds max size of {_options.MaxItemBytes} bytes.",
                nameof(content));
        }

        await using var conn = await OpenConnectionAsync(ct);
        var hash = ComputeHash(mime, content);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using var upsert = conn.CreateCommand();
        upsert.CommandText = """
            INSERT INTO clips (mime, content, hash, kind, kind_locked, pinned, updated_at)
            VALUES ($mime, $content, $hash, $kind, 0, 0, $updated_at)
            ON CONFLICT(hash) DO UPDATE SET
              updated_at = excluded.updated_at
            RETURNING id, mime, content, hash, kind, kind_locked, pinned, updated_at;
            """;
        upsert.Parameters.AddWithValue("$mime", mime);
        upsert.Parameters.AddWithValue("$content", content);
        upsert.Parameters.AddWithValue("$hash", hash);
        upsert.Parameters.AddWithValue("$kind", kind.ToDbValue());
        upsert.Parameters.AddWithValue("$updated_at", now);

        await using var reader = await upsert.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException("Failed to insert or update clip.");
        }

        var clip = ReadClip(reader);
        await reader.CloseAsync();

        await EnforceHistoryLimitAsync(conn, ct);
        return clip;
    }

    public async Task<IReadOnlyList<Clip>> ListAsync(
        ClipKind? kind = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();

        var clampedLimit = Math.Clamp(limit, 1, _options.MaxHistoryItems);
        if (kind is ClipKind filterKind)
        {
            cmd.CommandText = """
                SELECT id, mime, content, hash, kind, kind_locked, pinned, updated_at
                FROM clips
                WHERE kind = $kind
                ORDER BY pinned DESC, updated_at DESC, id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$kind", filterKind.ToDbValue());
        }
        else
        {
            cmd.CommandText = """
                SELECT id, mime, content, hash, kind, kind_locked, pinned, updated_at
                FROM clips
                ORDER BY pinned DESC, updated_at DESC, id DESC
                LIMIT $limit;
                """;
        }

        cmd.Parameters.AddWithValue("$limit", clampedLimit);
        return await ReadClipsAsync(cmd, ct);
    }

    public async Task<IReadOnlyList<Clip>> SearchAsync(
        string query,
        ClipKind? kind = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();

        var clampedLimit = Math.Clamp(limit, 1, _options.MaxHistoryItems);
        var escaped = query
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

        if (kind is ClipKind filterKind)
        {
            cmd.CommandText = """
                SELECT id, mime, content, hash, kind, kind_locked, pinned, updated_at
                FROM clips
                WHERE mime LIKE 'text/%'
                  AND kind = $kind
                  AND CAST(content AS TEXT) LIKE $pattern ESCAPE '\'
                ORDER BY pinned DESC, updated_at DESC, id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$kind", filterKind.ToDbValue());
        }
        else
        {
            cmd.CommandText = """
                SELECT id, mime, content, hash, kind, kind_locked, pinned, updated_at
                FROM clips
                WHERE mime LIKE 'text/%'
                  AND CAST(content AS TEXT) LIKE $pattern ESCAPE '\'
                ORDER BY pinned DESC, updated_at DESC, id DESC
                LIMIT $limit;
                """;
        }

        cmd.Parameters.AddWithValue("$pattern", $"%{escaped}%");
        cmd.Parameters.AddWithValue("$limit", clampedLimit);
        return await ReadClipsAsync(cmd, ct);
    }

    public async Task<Clip?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, mime, content, hash, kind, kind_locked, pinned, updated_at
            FROM clips
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadClip(reader) : null;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM clips WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<int> ClearAsync(bool includePinned = false, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = includePinned
            ? "DELETE FROM clips;"
            : "DELETE FROM clips WHERE pinned = 0;";

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct);

        return conn;
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_options.DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(
                        directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA journal_mode = WAL;\n{SchemaSql}";
            await cmd.ExecuteNonQueryAsync(ct);

            RestrictDatabasePermissions(_options.DatabasePath);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task EnforceHistoryLimitAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM clips
            WHERE pinned = 0
              AND id NOT IN (
                SELECT id FROM clips
                ORDER BY pinned DESC, updated_at DESC, id DESC
                LIMIT $max_items
              );
            """;
        cmd.Parameters.AddWithValue("$max_items", _options.MaxHistoryItems);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<IReadOnlyList<Clip>> ReadClipsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var results = new List<Clip>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(ReadClip(reader));
        }

        return results;
    }

    private static Clip ReadClip(SqliteDataReader reader) => new(
        Id: reader.GetInt64(0),
        Mime: reader.GetString(1),
        Content: (byte[])reader[2],
        Hash: reader.GetString(3),
        Kind: ClipKindExtensions.ParseOrDefault(reader.GetString(4)),
        KindLocked: reader.GetInt64(5) != 0,
        Pinned: reader.GetInt64(6) != 0,
        UpdatedAt: reader.GetInt64(7));

    private static string ComputeHash(string mime, byte[] content)
    {
        var mimeBytes = Encoding.UTF8.GetBytes(mime);
        var buffer = new byte[mimeBytes.Length + 1 + content.Length];
        mimeBytes.CopyTo(buffer, 0);
        buffer[mimeBytes.Length] = 0;
        content.CopyTo(buffer, mimeBytes.Length + 1);
        return Convert.ToHexStringLower(SHA256.HashData(buffer));
    }

    private static void RestrictDatabasePermissions(string dbPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        foreach (var path in new[] { dbPath, $"{dbPath}-wal", $"{dbPath}-shm" })
        {
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, mode);
            }
        }
    }
}
