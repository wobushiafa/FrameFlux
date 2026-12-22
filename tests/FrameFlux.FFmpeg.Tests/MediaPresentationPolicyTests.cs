using FrameFlux;
using FrameFlux.Presentation;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class MediaPresentationPolicyTests
{
    [Fact]
    public void Automatic_UsesGpuCompositionWhenEligible()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.Automatic,
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Dedicated,
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
                }
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: true);

        Assert.Equal(MediaVideoPresentationMode.GpuComposition, plan.EffectiveMode);
        Assert.True(plan.UsesGpuComposition);
        Assert.False(plan.UsesNativeSurface);
        Assert.False(plan.UsesNativeOverlayHost);
        Assert.False(plan.IsFallback);
        Assert.Equal("Automatic -> GpuComposition", plan.Diagnostics);
    }

    [Fact]
    public void Automatic_UsesGpuCompositionForSharedSession()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.Automatic,
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Shared
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: false);

        Assert.Equal(MediaVideoPresentationMode.GpuComposition, plan.EffectiveMode);
        Assert.True(plan.UsesGpuComposition);
        Assert.False(plan.UsesNativeSurface);
        Assert.False(plan.IsFallback);
    }

    [Fact]
    public void Automatic_UsesSoftwareForSharedSessionWithSoftwareOnlyDecoding()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.Automatic,
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Shared,
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
                }
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: false);

        Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, plan.EffectiveMode);
        Assert.False(plan.IsFallback);
        Assert.Contains("SoftwareOnly", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MediaVideoPresentationMode.GpuComposition, false, true)]
    [InlineData(MediaVideoPresentationMode.NativeSurface, true, false)]
    [InlineData(MediaVideoPresentationMode.SoftwareBitmap, false, false)]
    public void SharedSession_SupportsAllPresentationModes(
        MediaVideoPresentationMode requestedMode,
        bool expectedNativeSurface,
        bool expectedGpuComposition)
    {
        var plan = MediaPresentationPolicy.Resolve(
            requestedMode,
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Shared,
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
                }
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: false);

        Assert.Equal(requestedMode, plan.EffectiveMode);
        Assert.Equal(expectedNativeSurface, plan.UsesNativeSurface);
        Assert.Equal(expectedGpuComposition, plan.UsesGpuComposition);
        Assert.False(plan.IsFallback);
    }

    [Fact]
    public void ExplicitGpuMode_FallsBackToSoftwareWhenGpuUnavailable()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.GpuComposition,
            new MediaOpenOptions(),
            gpuCompositionAvailable: false,
            nativeSurfaceAvailable: false,
            hasOverlay: false);

        Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, plan.EffectiveMode);
        Assert.False(plan.UsesGpuComposition);
        Assert.False(plan.UsesNativeSurface);
        Assert.True(plan.IsFallback);
        Assert.Contains("GpuComposition -> SoftwareBitmap", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitGpuMode_FallsBackToSoftwareWhenSoftwareOnlyDecoding()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.GpuComposition,
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
                }
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: false);

        Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, plan.EffectiveMode);
        Assert.True(plan.IsFallback);
        Assert.Contains("SoftwareOnly", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeSurface_WithOverlay_UsesNativeOverlayHostWhenSupported()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions(),
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: true,
            nativeOverlaySupported: true);

        Assert.Equal(MediaVideoPresentationMode.NativeSurface, plan.EffectiveMode);
        Assert.True(plan.UsesNativeSurface);
        Assert.False(plan.UsesGpuComposition);
        Assert.True(plan.UsesNativeOverlayHost);
        Assert.False(plan.IsFallback);
        Assert.Equal("NativeSurface (Overlay window active)", plan.Diagnostics);
    }

    [Fact]
    public void NativeSurface_WithOverlay_FallsBackToGpuCompositionWhenNativeOverlayUnsupported()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions(),
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: true,
            nativeOverlaySupported: false,
            nativeOverlayUnavailableReason: "Platform does not support floating transparent overlay windows.");

        Assert.Equal(MediaVideoPresentationMode.GpuComposition, plan.EffectiveMode);
        Assert.False(plan.UsesNativeSurface);
        Assert.True(plan.UsesGpuComposition);
        Assert.False(plan.UsesNativeOverlayHost);
        Assert.True(plan.IsFallback);
        Assert.Contains("NativeSurface -> GpuComposition", plan.Diagnostics, StringComparison.Ordinal);
        Assert.Contains("floating transparent overlay windows", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeSurface_WithOverlay_FallsBackToSoftwareWhenNeitherNativeOverlayNorGpuCompositionAvailable()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions(),
            gpuCompositionAvailable: false,
            nativeSurfaceAvailable: true,
            hasOverlay: true,
            nativeOverlaySupported: false,
            nativeOverlayUnavailableReason: "MediaView is not attached to a top-level Window.");

        Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, plan.EffectiveMode);
        Assert.False(plan.UsesNativeSurface);
        Assert.False(plan.UsesGpuComposition);
        Assert.False(plan.UsesNativeOverlayHost);
        Assert.True(plan.IsFallback);
        Assert.Contains("NativeSurface -> SoftwareBitmap", plan.Diagnostics, StringComparison.Ordinal);
        Assert.Contains("GPU composition unavailable", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeSurface_WithoutOverlay_FallsBackToGpuCompositionWhenNativeBackendUnavailable()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions(),
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: false,
            hasOverlay: false);

        Assert.Equal(MediaVideoPresentationMode.GpuComposition, plan.EffectiveMode);
        Assert.True(plan.UsesGpuComposition);
        Assert.True(plan.IsFallback);
        Assert.Contains("Native surface unavailable", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeSurface_FallsBackToSoftwareWhenSoftwareOnlyDecoding()
    {
        var plan = MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
                }
            },
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: true,
            nativeOverlaySupported: true);

        Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, plan.EffectiveMode);
        Assert.True(plan.IsFallback);
        Assert.Contains("SoftwareOnly", plan.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void Automatic_ReconfiguresOverlayWhenEffectiveModeUsesNativeSurfaceAndNativeOverlayUnsupported()
    {
        Assert.True(MediaPresentationPolicy.RequiresOverlayReconfiguration(
            MediaVideoPresentationMode.Automatic,
            MediaVideoPresentationMode.NativeSurface,
            nativeOverlaySupported: false));
    }

    [Fact]
    public void NativeSurface_DoesNotReconfigureOverlayWhenNativeOverlaySupportedAndAlreadyActive()
    {
        Assert.False(MediaPresentationPolicy.RequiresOverlayReconfiguration(
            MediaVideoPresentationMode.NativeSurface,
            MediaVideoPresentationMode.NativeSurface,
            nativeOverlaySupported: true));
    }

    [Fact]
    public void NativeSurface_ReconfiguresOverlayWhenPreviouslyFallenBackToGpuComposition()
    {
        Assert.True(MediaPresentationPolicy.RequiresOverlayReconfiguration(
            MediaVideoPresentationMode.NativeSurface,
            MediaVideoPresentationMode.GpuComposition,
            nativeOverlaySupported: true));
    }

    [Fact]
    public void Automatic_DoesNotReconfigureOverlayForGpuComposition()
    {
        Assert.False(MediaPresentationPolicy.RequiresOverlayReconfiguration(
            MediaVideoPresentationMode.Automatic,
            MediaVideoPresentationMode.GpuComposition,
            nativeOverlaySupported: false));
    }

    [Fact]
    public void PresentationFailures_RequireFallbackAfterThreeConsecutiveAttempts()
    {
        var tracker = new MediaPresentationFailureTracker();

        Assert.False(tracker.Register(new InvalidOperationException("first")).RequiresSoftwareFallback);
        Assert.False(tracker.Register(new InvalidOperationException("second")).RequiresSoftwareFallback);
        var final = tracker.Register(new InvalidOperationException("third"));

        Assert.True(final.RequiresSoftwareFallback);
        Assert.True(tracker.IsExhausted);
        Assert.Equal(3, final.ConsecutiveFailureCount);
    }

    [Fact]
    public void SuccessfulPresentation_ResetsFailureBudget()
    {
        var tracker = new MediaPresentationFailureTracker();
        _ = tracker.Register(new InvalidOperationException("first"));
        _ = tracker.Register(new InvalidOperationException("second"));

        tracker.ReportSuccess();

        var next = tracker.Register(new InvalidOperationException("next"));
        Assert.Equal(1, next.ConsecutiveFailureCount);
        Assert.False(next.RequiresSoftwareFallback);
    }

    [Fact]
    public void ExhaustedFailureBudget_RequestsFallbackOnlyOnce()
    {
        var tracker = new MediaPresentationFailureTracker(maximumAttempts: 3);

        var failures = Enumerable.Range(0, 5)
            .Select(index => tracker.Register(
                new InvalidOperationException(index.ToString())))
            .ToArray();

        Assert.Single(failures, failure => failure.RequiresSoftwareFallback);
        Assert.False(failures[^1].RequiresSoftwareFallback);
        Assert.True(tracker.IsExhausted);
    }

    [Fact]
    public async Task ConcurrentFailures_AreCountedAtomically()
    {
        const int failureCount = 64;
        var tracker = new MediaPresentationFailureTracker(failureCount);

        var failures = await Task.WhenAll(
            Enumerable.Range(0, failureCount)
                .Select(index => Task.Run(() =>
                    tracker.Register(new InvalidOperationException(index.ToString())))));

        Assert.Equal(
            Enumerable.Range(1, failureCount),
            failures.Select(failure => failure.ConsecutiveFailureCount).Order());
        Assert.Single(failures, failure => failure.RequiresSoftwareFallback);
        Assert.True(tracker.IsExhausted);
    }
}
