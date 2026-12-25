using System.Collections.Concurrent;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI;

internal interface IAwAuiPlatformMediaOutput :
    IMediaVideoOutput,
    IAsyncDisposable
{
    MediaVideoStretch Stretch { get; set; }

    event EventHandler? FramePresented;

    event Action<object?, MediaPresentationFailure>? PresentationFailed;

    void Clear();

    ValueTask ReleaseResourcesAsync();
}

internal interface IAwAuiGpuCompositionMediaOutput : IAwAuiPlatformMediaOutput
{
    bool IsSupported(GpuInteropFeature? interop);

    void AttachGpuViewport(
        GpuViewportElement element,
        GpuSurface surface,
        GpuInteropFeature? interop,
        PixelSize pixelSize,
        IDispatcher? dispatcher);

    void UpdateViewportSize(PixelSize pixelSize);

    void OnResourcesInvalidated();

    void OnContextLost();

    void DetachGpuViewport();
}

internal interface IAwAuiNativeSurfaceMediaOutput : IAwAuiPlatformMediaOutput
{
    NativeViewHandle NativeHandle { get; }

    event Action<NativeViewHandle>? NativeHandleChanged;

    bool CanAttachHost(UIHost host);

    void AttachHost(
        NativeViewHostElement element,
        UIHost host,
        IDispatcher? dispatcher);

    void DetachHost(NativeViewHostElement element);
}

internal interface IAwAuiCompositedNativeOverlaySink
{
    void UpdateOverlayRgba(ReadOnlySpan<byte> premultipliedRgba, int width, int height);

    void ClearOverlay();
}

internal readonly record struct AwAuiPlatformMediaOutputs(
    IAwAuiGpuCompositionMediaOutput? GpuComposition,
    Func<IAwAuiNativeSurfaceMediaOutput?>? CreateNativeSurface);

internal static class AwAuiPlatformMediaOutputRegistry
{
    internal const string AndroidPlatformKey = "Android";
    internal const string LinuxPlatformKey = "Linux";
    internal const string WindowsPlatformKey = "Windows";
    internal const string MacOsPlatformKey = "macOS";
    internal const string IosPlatformKey = "iOS";

    private static readonly ConcurrentDictionary<string, Func<AwAuiPlatformMediaOutputs>> Factories =
        new(StringComparer.OrdinalIgnoreCase);

    private static int _builtInsRegistered;

    internal static void EnsureBuiltInPlatformsRegistered()
    {
        if (Interlocked.CompareExchange(ref _builtInsRegistered, 1, 0) != 0)
        {
            return;
        }

#if ANDROID
        FrameFlux.FFmpeg.Android.FrameFluxAndroidMediaCodec.Register();
        Factories.TryAdd(
            AndroidPlatformKey,
            static () => new AwAuiPlatformMediaOutputs(
                OperatingSystem.IsAndroidVersionAtLeast(26)
                    ? new Rendering.Android.AndroidHardwareBufferGpuOutput()
                    : null,
                static () => new Rendering.Android.AndroidNativeSurfaceOutput()));
#else
        if (OperatingSystem.IsWindows())
        {
            Factories.TryAdd(
                WindowsPlatformKey,
                static () => new AwAuiPlatformMediaOutputs(
                    new Rendering.Windows.WindowsD3D11GpuCompositionOutput(),
                    static () => new Rendering.Windows.WindowsD3D11NativeSurfaceOutput()));
        }
        else if (OperatingSystem.IsLinux())
        {
            Factories.TryAdd(
                LinuxPlatformKey,
                static () => new AwAuiPlatformMediaOutputs(
                    Rendering.Linux.LinuxDmaBufGpuCompositionOutput.IsPlatformSupported
                        ? new Rendering.Linux.LinuxDmaBufGpuCompositionOutput()
                        : null,
                    static () => new Rendering.Linux.LinuxX11NativeSurfaceOutput()));
        }
#endif
    }

    internal static void RegisterFactory(
        string platformKey,
        Func<AwAuiPlatformMediaOutputs> factory,
        bool replaceExisting = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformKey);
        ArgumentNullException.ThrowIfNull(factory);
        if (replaceExisting)
        {
            Factories[platformKey] = factory;
            return;
        }

        var existing = Factories.GetOrAdd(platformKey, factory);
        if (existing != factory)
        {
            throw new InvalidOperationException(
                $"A FrameFlux AwAUI {platformKey} platform backend is already registered.");
        }
    }

    internal static bool UnregisterFactory(string platformKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformKey);
        return Factories.TryRemove(platformKey, out _);
    }

    internal static bool IsRegistered(string platformKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformKey);
        EnsureBuiltInPlatformsRegistered();
        return Factories.ContainsKey(platformKey);
    }

    internal static string? GetCurrentPlatformKey() =>
        OperatingSystem.IsAndroid() ? AndroidPlatformKey :
        OperatingSystem.IsWindows() ? WindowsPlatformKey :
        OperatingSystem.IsLinux() ? LinuxPlatformKey :
        OperatingSystem.IsMacOS() ? MacOsPlatformKey :
        OperatingSystem.IsIOS() ? IosPlatformKey :
        null;

    internal static AwAuiPlatformMediaOutputs TryCreate()
    {
        EnsureBuiltInPlatformsRegistered();
        var key = GetCurrentPlatformKey();
        if (key is null || !Factories.TryGetValue(key, out var factory))
        {
            return default;
        }

        return factory.Invoke();
    }
}
