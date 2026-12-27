using System.Text;

namespace ClipSharp.Models;

/// <summary>
/// Semantic category assigned to a stored clipboard entry.
/// </summary>
public enum ClipKind
{
    Text,
    Link,
    Command,
}

public static class ClipKindExtensions
{
    public static string ToDbValue(this ClipKind kind) => kind switch
    {
        ClipKind.Link => "link",
        ClipKind.Command => "command",
        _ => "text",
    };

    public static bool TryParse(string? value, out ClipKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "text":
                kind = ClipKind.Text;
                return true;
            case "link":
                kind = ClipKind.Link;
                return true;
            case "command":
                kind = ClipKind.Command;
                return true;
            default:
                kind = ClipKind.Text;
                return false;
        }
    }

    public static ClipKind ParseOrDefault(string? value) =>
        TryParse(value, out var kind) ? kind : ClipKind.Text;
}

/// <summary>
/// Represents a stored clipboard item.
/// </summary>
public sealed record Clip(
    long Id,
    string Mime,
    byte[] Content,
    string Hash,
    ClipKind Kind,
    bool KindLocked,
    bool Pinned,
    long UpdatedAt)
{
    /// <summary>
    /// Returns a single-line UTF-8 preview of the clip content for CLI listing.
    /// </summary>
    public string GetPreview(int maxLength = 80)
    {
        if (!Mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return $"[{Mime}, {Content.Length} bytes]";
        }

        var text = Encoding.UTF8.GetString(Content)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace('\t', ' ')
            .Trim();

        if (text.Length <= maxLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, Math.Max(0, maxLength - 1)), "…");
    }
}
