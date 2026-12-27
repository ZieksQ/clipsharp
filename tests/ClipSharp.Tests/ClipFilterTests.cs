using ClipSharp.Classification;

namespace ClipSharp.Tests;

public sealed class ClipFilterTests
{
    [Fact]
    public void ShouldIgnore_ReturnsTrueForPasswordManagerHint()
    {
        var ignored = ClipFilter.ShouldIgnore(
            ["text/plain", ClipFilter.KdePasswordManagerHintMime],
            "secret"u8,
            1024);

        Assert.True(ignored);
    }

    [Fact]
    public void ShouldIgnore_ReturnsTrueForEmptyOrOversizedPayload()
    {
        Assert.True(ClipFilter.ShouldIgnore(["text/plain"], [], 1024));
        Assert.True(ClipFilter.ShouldIgnore(["text/plain"], new byte[11], 10));
        Assert.False(ClipFilter.ShouldIgnore(["text/plain"], "ok"u8, 10));
    }
}
