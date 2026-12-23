using FrameFlux.Presentation;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class CompositionOutputSizePolicyTests
{
    [Fact]
    public void SourceResolution_WithoutCaps_AlwaysUsesExactSourceSize()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var size = policy.Resolve(
            sourceWidth: 3840,
            sourceHeight: 2160,
            viewportPhysicalWidth: 480,
            viewportPhysicalHeight: 270,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.SourceResolution,
            maximumWidth: null,
            maximumHeight: null);

        Assert.Equal((3840, 2160), size);
    }

    [Fact]
    public void SourceResolution_WithMaximumDimensions_CapsPreservingAspectAndNeverUpscales()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var capped = policy.Resolve(
            sourceWidth: 3840,
            sourceHeight: 2160,
            viewportPhysicalWidth: 3840,
            viewportPhysicalHeight: 2160,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.SourceResolution,
            maximumWidth: 640,
            maximumHeight: 360);
        Assert.Equal((640, 360), capped);

        var notUpscaled = policy.Resolve(
            sourceWidth: 320,
            sourceHeight: 240,
            viewportPhysicalWidth: 1920,
            viewportPhysicalHeight: 1080,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.SourceResolution,
            maximumWidth: 1280,
            maximumHeight: 720);
        Assert.Equal((320, 240), notUpscaled);
    }

    [Theory]
    [InlineData(479, 269)]
    [InlineData(480, 270)]
    [InlineData(481, 271)]
    public void ViewportAdaptive_AdjacentGridTileSizes_QuantizeToIdenticalBucket(
        int viewportWidth,
        int viewportHeight)
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var size = policy.Resolve(
            sourceWidth: 3840,
            sourceHeight: 2160,
            viewportPhysicalWidth: viewportWidth,
            viewportPhysicalHeight: viewportHeight,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);

        Assert.Equal((512, 288), size);
    }

    [Fact]
    public void ViewportAdaptive_RespectsUniformToFillAndNoneStretchModes()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var uniformToFill = policy.Resolve(
            sourceWidth: 1920,
            sourceHeight: 1080,
            viewportPhysicalWidth: 480,
            viewportPhysicalHeight: 480,
            CompositionStretchKind.UniformToFill,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);
        // 480/1080 = 0.444 -> required width ~854 -> bucket 896x504
        Assert.Equal((896, 504), uniformToFill);

        policy.Reset();
        var none = policy.Resolve(
            sourceWidth: 1920,
            sourceHeight: 1080,
            viewportPhysicalWidth: 480,
            viewportPhysicalHeight: 270,
            CompositionStretchKind.None,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);
        Assert.Equal((1920, 1080), none);
    }

    [Fact]
    public void ViewportAdaptive_PortraitVideo_PreservesAspectAndVerticalSharpness()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var size = policy.Resolve(
            sourceWidth: 1080,
            sourceHeight: 1920,
            viewportPhysicalWidth: 400,
            viewportPhysicalHeight: 600,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);

        Assert.True(size.Width >= 338 && size.Width <= 1080);
        Assert.True(size.Height >= 600 && size.Height <= 1920);
        Assert.Equal(0, size.Width % 2);
        Assert.Equal(0, size.Height % 2);
    }

    [Fact]
    public void ViewportAdaptive_NearFullResolution_SnapsToExactSource()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        var size = policy.Resolve(
            sourceWidth: 1920,
            sourceHeight: 1080,
            viewportPhysicalWidth: 1860,
            viewportPhysicalHeight: 1046,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);

        Assert.Equal((1920, 1080), size);
    }

    [Fact]
    public void ViewportAdaptive_GrowsImmediatelyAndDebouncesShrink()
    {
        var clock = new FakeTimeProvider();
        var policy = new MediaCompositionOutputSizePolicy(
            clock,
            bucketStep: 128,
            shrinkDebounce: TimeSpan.FromMilliseconds(300));

        // Initial small grid tile -> 512x288
        var initial = policy.Resolve(
            1920, 1080, 480, 270,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            null, null);
        Assert.Equal((512, 288), initial);

        // Double-click maximize -> grows immediately to 1920x1080 at t=0
        var maximized = policy.Resolve(
            1920, 1080, 1920, 1080,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            null, null);
        Assert.Equal((1920, 1080), maximized);

        // Return to 4x4 grid -> debounced before 300ms
        var shrinkStart = policy.Resolve(
            1920, 1080, 480, 270,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            null, null);
        Assert.Equal((1920, 1080), shrinkStart);

        clock.Advance(TimeSpan.FromMilliseconds(200));
        var stillDebouncing = policy.Resolve(
            1920, 1080, 480, 270,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            null, null);
        Assert.Equal((1920, 1080), stillDebouncing);

        clock.Advance(TimeSpan.FromMilliseconds(150));
        var shrunk = policy.Resolve(
            1920, 1080, 480, 270,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            null, null);
        Assert.Equal((512, 288), shrunk);
    }

    [Fact]
    public void ViewportAdaptive_HandlesUnlaidOutViewportAndHonorsMaximumBounds()
    {
        var policy = new MediaCompositionOutputSizePolicy();

        // First frame before layout uses bounded initial size rather than full 4K.
        var unlaidOut = policy.Resolve(
            3840, 2160, 0, 0,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: null,
            maximumHeight: null);
        Assert.Equal((640, 360), unlaidOut);

        // Grow to 1920x1080 viewport, but MaximumWidth=960 caps it at 960x540.
        var capped = policy.Resolve(
            3840, 2160, 1920, 1080,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: 960,
            maximumHeight: 540);
        Assert.Equal((960, 540), capped);

        // Transient 0x0 viewport (e.g. minimized/hidden tab) retains current size.
        var transientHidden = policy.Resolve(
            3840, 2160, 0, 0,
            CompositionStretchKind.Uniform,
            MediaCompositionScalingMode.ViewportAdaptive,
            maximumWidth: 960,
            maximumHeight: 540);
        Assert.Equal((960, 540), transientHidden);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
