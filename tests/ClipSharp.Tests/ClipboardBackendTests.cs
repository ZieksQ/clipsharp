using ClipSharp.Classification;
using ClipSharp.Clipboard;

namespace ClipSharp.Tests;

public sealed class ClipboardBackendTests
{
    [Fact]
    public void SelectPreferredMime_PrefersUtf8AndNormalizesX11Targets()
    {
        var wayland = ClipboardToolHelper.SelectPreferredMime(["text/html", "text/plain;charset=utf-8"]);
        Assert.NotNull(wayland);
        Assert.Equal(("text/plain;charset=utf-8", "text/plain;charset=utf-8"), wayland.Value);

        var x11 = ClipboardToolHelper.SelectPreferredMime(["TARGETS", "UTF8_STRING", "STRING"]);
        Assert.NotNull(x11);
        Assert.Equal(("UTF8_STRING", "text/plain"), x11.Value);

        var imageOnly = ClipboardToolHelper.SelectPreferredMime(["image/png"]);
        Assert.Null(imageOnly);
    }

    [Fact]
    public void ContainsSensitiveHint_DetectsKdePasswordHint()
    {
        Assert.True(ClipboardToolHelper.ContainsSensitiveHint(["text/plain", ClipFilter.KdePasswordManagerHintMime]));
        Assert.False(ClipboardToolHelper.ContainsSensitiveHint(["text/plain", "text/html"]));
    }

    [Fact]
    public void FactoryDetect_SupportsExplicitNoopAndRejectsUnknown()
    {
        var noop = ClipboardBackendFactory.Detect("noop");
        Assert.IsType<NoopClipboardBackend>(noop);

        Assert.Throws<ArgumentException>(() => ClipboardBackendFactory.Detect("invalid-backend"));
    }
}
