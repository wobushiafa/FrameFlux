using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Media;
using FrameFlux.Presentation;

namespace FrameFlux.Avalonia;

internal interface IAvaloniaPlatformMediaOutput :
    IMediaVideoOutput,
    IAsyncDisposable
{
    Control Surface { get; }

    Stretch Stretch { get; set; }

    event EventHandler? FramePresented;

    event Action<object?, MediaPresentationFailure>? PresentationFailed;

    void Clear();

    ValueTask ReleaseResourcesAsync();
}

internal static class AvaloniaPlatformMediaOutputRegistry
{
    internal const string AndroidPlatformKey = "Android";
    internal const string LinuxPlatformKey = "Linux";
    internal const string WindowsPlatformKey = "Windows";
    internal const string MacOsPlatformKey = "macOS";
    internal const string IosPlatformKey = "iOS";

    private static readonly ConcurrentDictionary<string, Func<AvaloniaPlatformMediaOutputs>> Factories =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void RegisterAndroidFactory(
        Func<AvaloniaPlatformMediaOutputs> factory) =>
        RegisterFactory(AndroidPlatformKey, factory);

    internal static void RegisterLinuxFactory(
        Func<AvaloniaPlatformMediaOutputs> factory) =>
        RegisterFactory(LinuxPlatformKey, factory);

    internal static void RegisterWindowsFactory(
        Func<AvaloniaPlatformMediaOutputs> factory) =>
        RegisterFactory(WindowsPlatformKey, factory);

    internal static void RegisterFactory(
        string platformKey,
        Func<AvaloniaPlatformMediaOutputs> factory,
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
                $"A FrameFlux Avalonia {platformKey} platform backend is already registered.");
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
        return Factories.ContainsKey(platformKey);
    }

    internal static bool IsCurrentPlatformRegistered =>
        GetCurrentPlatformKey() is { } key && Factories.ContainsKey(key);

    internal static string? GetCurrentPlatformKey() =>
        OperatingSystem.IsAndroid() ? AndroidPlatformKey :
        OperatingSystem.IsWindows() ? WindowsPlatformKey :
        OperatingSystem.IsLinux() ? LinuxPlatformKey :
        OperatingSystem.IsMacOS() ? MacOsPlatformKey :
        OperatingSystem.IsIOS() ? IosPlatformKey :
        null;

    internal static AvaloniaPlatformMediaOutputs TryCreate()
    {
        var key = GetCurrentPlatformKey();
        if (key is null || !Factories.TryGetValue(key, out var factory))
        {
            return default;
        }

        return factory.Invoke();
    }
}

internal readonly record struct AvaloniaPlatformMediaOutputs(
    IAvaloniaPlatformMediaOutput? GpuComposition,
    Func<IAvaloniaPlatformMediaOutput?>? CreateNativeSurface);
