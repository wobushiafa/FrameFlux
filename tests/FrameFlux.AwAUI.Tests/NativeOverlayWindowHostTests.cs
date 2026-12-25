using AwAUI.Platform;
using FrameFlux.AwAUI;
using Xunit;

namespace FrameFlux.AwAUI.Tests;

public sealed class NativeOverlayWindowHostTests
{
    [Fact]
    public void CanHostCapabilities_AllowsStandardDesktopWithTransparentBackground()
    {
        var capabilities = WindowCapabilities.StandardDesktop | WindowCapabilities.TransparentBackground;

        var supported = AwAuiNativeOverlayWindowHost.CanHostCapabilities(
            capabilities,
            supportsMultipleWindows: true,
            hasOwnerWindow: true,
            out var reason);

        Assert.True(supported);
        Assert.Null(reason);
    }

    [Fact]
    public void CanHostCapabilities_RejectsWaylandWithoutClientPositioning()
    {
        var capabilities =
            WindowCapabilities.MultipleWindows |
            WindowCapabilities.TransparentBackground |
            WindowCapabilities.WindowOwnership;

        var supported = AwAuiNativeOverlayWindowHost.CanHostCapabilities(
            capabilities,
            supportsMultipleWindows: true,
            hasOwnerWindow: true,
            out var reason);

        Assert.False(supported);
        Assert.Contains("client-positioned", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CanHostCapabilities_RejectsNonCompositedWithoutTransparentBackground()
    {
        var capabilities = WindowCapabilities.StandardDesktop;

        var supported = AwAuiNativeOverlayWindowHost.CanHostCapabilities(
            capabilities,
            supportsMultipleWindows: true,
            hasOwnerWindow: true,
            out var reason);

        Assert.False(supported);
        Assert.Contains("transparent", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CanHostCapabilities_RejectsSingleWindowOrDetachedHost()
    {
        var full = AwAuiNativeOverlayWindowHost.RequiredCapabilities;

        Assert.False(AwAuiNativeOverlayWindowHost.CanHostCapabilities(
            full,
            supportsMultipleWindows: false,
            hasOwnerWindow: true,
            out _));

        Assert.False(AwAuiNativeOverlayWindowHost.CanHostCapabilities(
            full,
            supportsMultipleWindows: true,
            hasOwnerWindow: false,
            out _));
    }
}
