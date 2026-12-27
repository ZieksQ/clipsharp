using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ClipSharp.Models;

namespace ClipSharp.Ipc;

public sealed class IpcRequest
{
    public required string Action { get; init; }
    public long? Id { get; init; }
    public string? Mime { get; init; }
    public string? ContentBase64 { get; init; }
    public string? Kind { get; init; }
    public string? Query { get; init; }
    public int? Limit { get; init; }
    public bool IncludePinned { get; init; }
}

public sealed class IpcResponse
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public ClipSummaryDto? Clip { get; init; }
    public List<ClipSummaryDto>? Clips { get; init; }
    public int Affected { get; init; }
    public string? Message { get; init; }

    public static IpcResponse Success(
        ClipSummaryDto? clip = null,
        List<ClipSummaryDto>? clips = null,
        int affected = 0,
        string? message = null) => new()
        {
            Ok = true,
            Clip = clip,
            Clips = clips,
            Affected = affected,
            Message = message,
        };

    public static IpcResponse Failure(string error) => new()
    {
        Ok = false,
        Error = error,
    };
}

public sealed class ClipSummaryDto
{
    public long Id { get; init; }
    public required string Mime { get; init; }
    public required string Kind { get; init; }
    public bool KindLocked { get; init; }
    public bool Pinned { get; init; }
    public long UpdatedAt { get; init; }
    public int SizeBytes { get; init; }
    public required string Preview { get; init; }

    public static ClipSummaryDto FromClip(Clip clip) => new()
    {
        Id = clip.Id,
        Mime = clip.Mime,
        Kind = clip.Kind.ToDbValue(),
        KindLocked = clip.KindLocked,
        Pinned = clip.Pinned,
        UpdatedAt = clip.UpdatedAt,
        SizeBytes = clip.Content.Length,
        Preview = clip.GetPreview(),
    };
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(ClipSummaryDto))]
public partial class IpcJsonContext : JsonSerializerContext;

/// <summary>
/// Length-prefixed JSON framing over Unix domain sockets.
/// </summary>
public static class IpcFraming
{
    private const int MaxFrameBytes = 4 * 1024 * 1024; // 4 MiB

    public static async Task WriteAsync<T>(
        NetworkStream stream,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC frame exceeds {MaxFrameBytes} bytes.");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);

        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<T?> ReadAsync<T>(
        NetworkStream stream,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct))
        {
            return default;
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid IPC frame length: {length}.");
        }

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct))
        {
            throw new EndOfStreamException("Unexpected EOF while reading IPC frame.");
        }

        return JsonSerializer.Deserialize(payload, typeInfo);
    }

    private static async Task<bool> ReadExactAsync(
        NetworkStream stream,
        byte[] buffer,
        CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0)
            {
                return offset == 0 ? false : throw new EndOfStreamException("Truncated IPC frame.");
            }

            offset += read;
        }

        return true;
    }
}
