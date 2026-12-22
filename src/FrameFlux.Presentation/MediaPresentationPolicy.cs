namespace FrameFlux.Presentation;

internal readonly record struct MediaPresentationPlan(
    MediaVideoPresentationMode RequestedMode,
    MediaVideoPresentationMode EffectiveMode,
    bool UsesNativeSurface,
    bool UsesGpuComposition,
    bool UsesNativeOverlayHost,
    bool IsFallback,
    string Diagnostics);

internal static class MediaPresentationPolicy
{
    internal const string DefaultDiagnostics = "Not started";

    internal static bool RequiresOverlayReconfiguration(
        MediaVideoPresentationMode requestedMode,
        MediaVideoPresentationMode? effectiveMode,
        bool nativeOverlaySupported = false)
    {
        if (nativeOverlaySupported)
        {
            return requestedMode == MediaVideoPresentationMode.NativeSurface &&
                   effectiveMode is not null &&
                   effectiveMode != MediaVideoPresentationMode.NativeSurface;
        }

        return requestedMode == MediaVideoPresentationMode.NativeSurface ||
               effectiveMode == MediaVideoPresentationMode.NativeSurface;
    }

    internal static int ResolveEffectiveRotationDegrees(
        MediaVideoRotation requested,
        int streamRotationDegrees) =>
        requested switch
        {
            MediaVideoRotation.Degrees0 => 0,
            MediaVideoRotation.Degrees90 => 90,
            MediaVideoRotation.Degrees180 => 180,
            MediaVideoRotation.Degrees270 => 270,
            _ => (((streamRotationDegrees % 360) + 360) % 360) switch
            {
                90 => 90,
                180 => 180,
                270 => 270,
                _ => 0
            }
        };

    internal static MediaPresentationPlan Resolve(
        MediaVideoPresentationMode requestedMode,
        MediaOpenOptions options,
        bool gpuCompositionAvailable,
        bool nativeSurfaceAvailable,
        bool hasOverlay,
        bool nativeOverlaySupported = false,
        string? nativeOverlayUnavailableReason = null,
        bool requiresVideoTransform = false)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        options.Validate();
        if (!RuntimeCompat.IsDefined(requestedMode))
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestedMode),
                requestedMode,
                "Unsupported presentation mode.");
        }

        var softwareOnly =
            options.Video.DecodingPolicy == MediaVideoDecodingPolicy.SoftwareOnly;
        var canUseGpuComposition = gpuCompositionAvailable && !softwareOnly;
        var canUseNativeSurface = nativeSurfaceAvailable && !softwareOnly;

        switch (requestedMode)
        {
            case MediaVideoPresentationMode.SoftwareBitmap:
                return new MediaPresentationPlan(
                    RequestedMode: requestedMode,
                    EffectiveMode: MediaVideoPresentationMode.SoftwareBitmap,
                    UsesNativeSurface: false,
                    UsesGpuComposition: false,
                    UsesNativeOverlayHost: false,
                    IsFallback: false,
                    Diagnostics: "SoftwareBitmap");

            case MediaVideoPresentationMode.Automatic:
                if (canUseGpuComposition)
                {
                    return new MediaPresentationPlan(
                        RequestedMode: requestedMode,
                        EffectiveMode: MediaVideoPresentationMode.GpuComposition,
                        UsesNativeSurface: false,
                        UsesGpuComposition: true,
                        UsesNativeOverlayHost: false,
                        IsFallback: false,
                        Diagnostics: "Automatic -> GpuComposition");
                }

                var autoReason = softwareOnly
                    ? "SoftwareOnly decoding"
                    : "GPU composition unavailable";
                return new MediaPresentationPlan(
                    RequestedMode: requestedMode,
                    EffectiveMode: MediaVideoPresentationMode.SoftwareBitmap,
                    UsesNativeSurface: false,
                    UsesGpuComposition: false,
                    UsesNativeOverlayHost: false,
                    IsFallback: false,
                    Diagnostics: $"Automatic -> SoftwareBitmap ({autoReason})");

            case MediaVideoPresentationMode.GpuComposition:
                if (canUseGpuComposition)
                {
                    return new MediaPresentationPlan(
                        RequestedMode: requestedMode,
                        EffectiveMode: MediaVideoPresentationMode.GpuComposition,
                        UsesNativeSurface: false,
                        UsesGpuComposition: true,
                        UsesNativeOverlayHost: false,
                        IsFallback: false,
                        Diagnostics: "GpuComposition");
                }

                var gpuReason = softwareOnly
                    ? "SoftwareOnly decoding"
                    : "GPU composition unavailable";
                return new MediaPresentationPlan(
                    RequestedMode: requestedMode,
                    EffectiveMode: MediaVideoPresentationMode.SoftwareBitmap,
                    UsesNativeSurface: false,
                    UsesGpuComposition: false,
                    UsesNativeOverlayHost: false,
                    IsFallback: true,
                    Diagnostics: $"GpuComposition -> SoftwareBitmap ({gpuReason})");

            case MediaVideoPresentationMode.NativeSurface:
                if (canUseNativeSurface && !requiresVideoTransform && (!hasOverlay || nativeOverlaySupported))
                {
                    var usesNativeOverlayHost = hasOverlay && nativeOverlaySupported;
                    return new MediaPresentationPlan(
                        RequestedMode: requestedMode,
                        EffectiveMode: MediaVideoPresentationMode.NativeSurface,
                        UsesNativeSurface: true,
                        UsesGpuComposition: false,
                        UsesNativeOverlayHost: usesNativeOverlayHost,
                        IsFallback: false,
                        Diagnostics: usesNativeOverlayHost
                            ? "NativeSurface (Overlay window active)"
                            : "NativeSurface");
                }

                var primaryReason = !nativeSurfaceAvailable
                    ? "Native surface unavailable"
                    : softwareOnly
                        ? "SoftwareOnly decoding"
                        : requiresVideoTransform
                            ? "Video rotation/mirroring requires composited presentation"
                            : string.IsNullOrWhiteSpace(nativeOverlayUnavailableReason)
                                ? "Native overlay unsupported"
                                : nativeOverlayUnavailableReason;

                if (canUseGpuComposition)
                {
                    return new MediaPresentationPlan(
                        RequestedMode: requestedMode,
                        EffectiveMode: MediaVideoPresentationMode.GpuComposition,
                        UsesNativeSurface: false,
                        UsesGpuComposition: true,
                        UsesNativeOverlayHost: false,
                        IsFallback: true,
                        Diagnostics: $"NativeSurface -> GpuComposition ({primaryReason})");
                }

                var softwareReason = softwareOnly
                    ? "SoftwareOnly decoding"
                    : !nativeSurfaceAvailable && !gpuCompositionAvailable
                        ? "Native surface and GPU composition unavailable"
                        : $"{primaryReason}; GPU composition unavailable";

                return new MediaPresentationPlan(
                    RequestedMode: requestedMode,
                    EffectiveMode: MediaVideoPresentationMode.SoftwareBitmap,
                    UsesNativeSurface: false,
                    UsesGpuComposition: false,
                    UsesNativeOverlayHost: false,
                    IsFallback: true,
                    Diagnostics: $"NativeSurface -> SoftwareBitmap ({softwareReason})");

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(requestedMode),
                    requestedMode,
                    "Unsupported presentation mode.");
        }
    }
}

internal sealed class AdaptiveMediaVideoOutput(
    IMediaVideoOutput primary,
    IMediaVideoOutput softwareFallback) :
    IMediaVideoOutput,
    IMediaVideoOutputFeatureProvider
{
    public MediaFrameStorageKind PreferredFrameStorage => primary.PreferredFrameStorage;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
        primary.Supports(storageKind, pixelFormat) ||
        softwareFallback.Supports(storageKind, pixelFormat);

    public bool TryPresent(IMediaFrameLease frame)
    {
        var output = primary.Supports(frame.StorageKind, frame.PixelFormat)
            ? primary
            : softwareFallback;
        return output.Supports(frame.StorageKind, frame.PixelFormat) &&
               output.TryPresent(frame);
    }

    public object? GetVideoOutputFeature(Type featureType)
    {
        RuntimeCompat.NotNull(featureType, nameof(featureType));
        return GetFeature(primary, featureType) ?? GetFeature(softwareFallback, featureType);
    }

    private static object? GetFeature(IMediaVideoOutput output, Type featureType) =>
        featureType.IsInstanceOfType(output)
            ? output
            : (output as IMediaVideoOutputFeatureProvider)?.GetVideoOutputFeature(featureType);
}

internal sealed record MediaPresentationFailure(
    Exception Exception,
    int ConsecutiveFailureCount,
    bool RequiresSoftwareFallback)
{
    internal bool RequiresBackendRestart { get; init; }

    internal int RestartAttemptCount { get; init; }

    internal MediaVideoPresentationMode FailedMode { get; init; } =
        MediaVideoPresentationMode.GpuComposition;
}

internal sealed class MediaPresentationFailureTracker(int maximumAttempts = 3)
{
    private int _consecutiveFailureCount;

    internal bool IsExhausted =>
        Volatile.Read(ref _consecutiveFailureCount) >= maximumAttempts;

    internal MediaPresentationFailure Register(Exception exception)
    {
        RuntimeCompat.NotNull(exception, nameof(exception));
        var failureCount = Interlocked.Increment(ref _consecutiveFailureCount);
        var requiresFallback = failureCount == maximumAttempts;
        var requiresBackendRestart = failureCount < maximumAttempts;
        return new MediaPresentationFailure(
            exception,
            failureCount,
            requiresFallback)
        {
            RequiresBackendRestart = requiresBackendRestart,
            RestartAttemptCount = requiresBackendRestart ? failureCount : maximumAttempts - 1
        };
    }

    internal void ReportSuccess() =>
        Interlocked.Exchange(ref _consecutiveFailureCount, 0);

    internal void Reset() =>
        Interlocked.Exchange(ref _consecutiveFailureCount, 0);
}
