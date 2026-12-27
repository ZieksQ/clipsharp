using ClipSharp.Models;

namespace ClipSharp.Storage;

/// <summary>
/// Persistence contract for clipboard history items.
/// </summary>
public interface IClipStore
{
    Task<Clip> AddAsync(string mime, byte[] content, ClipKind kind = ClipKind.Text, CancellationToken ct = default);
    Task<IReadOnlyList<Clip>> ListAsync(ClipKind? kind = null, int limit = 50, CancellationToken ct = default);
    Task<IReadOnlyList<Clip>> SearchAsync(string query, ClipKind? kind = null, int limit = 50, CancellationToken ct = default);
    Task<Clip?> GetByIdAsync(long id, CancellationToken ct = default);
    Task<bool> DeleteAsync(long id, CancellationToken ct = default);
    Task<int> ClearAsync(bool includePinned = false, CancellationToken ct = default);
}
