namespace ClipSharp.Classification;

/// <summary>
/// Filters clipboard items before storage (sensitive hints, empty payloads, size caps).
/// </summary>
public static class ClipFilter
{
    public const string KdePasswordManagerHintMime = "x-kde-passwordManagerHint";

    /// <summary>
    /// Returns true if the clipboard item should be ignored and never persisted.
    /// </summary>
    public static bool ShouldIgnore(
        IReadOnlyCollection<string> availableMimes,
        ReadOnlySpan<byte> content,
        int maxItemBytes)
    {
        foreach (var mime in availableMimes)
        {
            if (string.Equals(mime, KdePasswordManagerHintMime, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return content.IsEmpty || content.Length > maxItemBytes;
    }
}
