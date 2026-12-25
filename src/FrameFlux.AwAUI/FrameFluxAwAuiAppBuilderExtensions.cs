using AwAUI;

namespace FrameFlux.AwAUI;

/// <summary>
/// Process-wide initialization entry points for <c>FrameFlux.AwAUI</c>.
/// </summary>
public static class FrameFluxAwAui
{
    /// <summary>
    /// Registers the active platform's FrameFlux AwAUI video presentation and decoder backends.
    /// Repeated calls are safe and idempotent.
    /// </summary>
    public static void Initialize() =>
        AwAuiPlatformMediaOutputRegistry.EnsureBuiltInPlatformsRegistered();
}

/// <summary>
/// Fluent <see cref="AppBuilder{TSelf}"/> integration extensions for FrameFlux.
/// </summary>
public static class FrameFluxAwAuiAppBuilderExtensions
{
    /// <summary>
    /// Initializes FrameFlux AwAUI platform presentation backends (Windows D3D11, Linux DMA-BUF/X11,
    /// Android MediaCodec/HardwareBuffer/SurfaceView, and universal SoftwareBitmap fallback).
    /// </summary>
    public static TBuilder UseFrameFlux<TBuilder>(this TBuilder builder)
        where TBuilder : AppBuilder<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        FrameFluxAwAui.Initialize();
        return builder;
    }
}
