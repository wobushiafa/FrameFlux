using FrameFlux.Capture;
using Xunit;

namespace FrameFlux.Capture.Tests;

public sealed class CaptureFormatSelectorTests
{
    [Fact]
    public void SelectBestFormat_PrefersSmooth1080pMjpegOverLowFpsYuy2()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(2592, 1944, 5d, MediaCapturePixelFormat.Yuy2),
            new MediaCaptureVideoFormat(1920, 1080, 5d, MediaCapturePixelFormat.Yuy2),
            new MediaCaptureVideoFormat(1920, 1080, 30d, MediaCapturePixelFormat.Mjpeg),
            new MediaCaptureVideoFormat(1280, 720, 30d, MediaCapturePixelFormat.Mjpeg)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: null,
            requestedHeight: null,
            requestedFps: null,
            requestedFormat: null,
            videoOptions: null);

        Assert.NotNull(selected);
        Assert.Equal(1920, selected!.Width);
        Assert.Equal(1080, selected.Height);
        Assert.Equal(30d, selected.FrameRate);
        Assert.Equal(MediaCapturePixelFormat.Mjpeg, selected.PixelFormat);
    }

    [Fact]
    public void SelectBestFormat_PrefersNv12OverMjpegAtSameResolutionAndRate()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(1920, 1080, 60d, MediaCapturePixelFormat.Mjpeg),
            new MediaCaptureVideoFormat(1920, 1080, 60d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(1920, 1080, 60d, MediaCapturePixelFormat.Yuy2)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: 1920,
            requestedHeight: 1080,
            requestedFps: 60d,
            requestedFormat: null,
            videoOptions: null);

        Assert.NotNull(selected);
        Assert.Equal(MediaCapturePixelFormat.Nv12, selected!.PixelFormat);
    }

    [Fact]
    public void SelectBestFormat_RespectsMediaVideoOptionsMaxConstraints()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(1920, 1080, 60d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(1280, 720, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Yuy2)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: null,
            requestedHeight: null,
            requestedFps: null,
            requestedFormat: null,
            videoOptions: new MediaVideoOptions
            {
                MaximumWidth = 1280,
                MaximumHeight = 720,
                MaximumFrameRate = 30d
            });

        Assert.NotNull(selected);
        Assert.Equal(1280, selected!.Width);
        Assert.Equal(720, selected.Height);
        Assert.Equal(30d, selected.FrameRate);
    }

    [Fact]
    public void SelectBestFormat_HonorsExplicitResolutionEvenWhenFrameRateIsBelowSmoothThreshold()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(1280, 720, 30d, MediaCapturePixelFormat.Mjpeg),
            new MediaCaptureVideoFormat(1920, 1080, 15d, MediaCapturePixelFormat.Yuy2),
            new MediaCaptureVideoFormat(2592, 1944, 10d, MediaCapturePixelFormat.Mjpeg)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: 1920,
            requestedHeight: 1080,
            requestedFps: null,
            requestedFormat: null,
            videoOptions: null);

        Assert.NotNull(selected);
        Assert.Equal(1920, selected!.Width);
        Assert.Equal(1080, selected.Height);
        Assert.Equal(15d, selected.FrameRate);
        Assert.Equal(MediaCapturePixelFormat.Yuy2, selected.PixelFormat);
    }

    [Fact]
    public void SelectBestFormat_HonorsExplicitResolutionAndFormatCombinationOverSmoothLowerResolution()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Yuy2),
            new MediaCaptureVideoFormat(1920, 1080, 30d, MediaCapturePixelFormat.Mjpeg),
            new MediaCaptureVideoFormat(1920, 1080, 5d, MediaCapturePixelFormat.Yuy2)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: 1920,
            requestedHeight: 1080,
            requestedFps: null,
            requestedFormat: MediaCapturePixelFormat.Yuy2,
            videoOptions: null);

        Assert.NotNull(selected);
        Assert.Equal(1920, selected!.Width);
        Assert.Equal(1080, selected.Height);
        Assert.Equal(MediaCapturePixelFormat.Yuy2, selected.PixelFormat);
    }

    [Fact]
    public void SelectBestFormat_HonorsExplicitResolutionWhenRequestedPixelFormatIsUnavailableAtTargetSize()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(1920, 1080, 30d, MediaCapturePixelFormat.Mjpeg)
        };

        var selectedWithSize = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: 1920,
            requestedHeight: 1080,
            requestedFps: null,
            requestedFormat: MediaCapturePixelFormat.Nv12,
            videoOptions: null);

        Assert.NotNull(selectedWithSize);
        Assert.Equal(1920, selectedWithSize!.Width);
        Assert.Equal(1080, selectedWithSize.Height);

        var selectedFormatOnly = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: null,
            requestedHeight: null,
            requestedFps: null,
            requestedFormat: MediaCapturePixelFormat.Nv12,
            videoOptions: null);

        Assert.NotNull(selectedFormatOnly);
        Assert.Equal(640, selectedFormatOnly!.Width);
        Assert.Equal(480, selectedFormatOnly.Height);
        Assert.Equal(MediaCapturePixelFormat.Nv12, selectedFormatOnly.PixelFormat);
    }

    [Fact]
    public void SelectBestFormat_HonorsPlayerOptionsPreferredDimensions()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(1920, 1080, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(1280, 720, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Nv12)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: null,
            requestedHeight: null,
            requestedFps: null,
            requestedFormat: null,
            videoOptions: null,
            playerOptions: new CapturePlayerOptions
            {
                PreferredWidth = 640,
                PreferredHeight = 480
            });

        Assert.NotNull(selected);
        Assert.Equal(640, selected!.Width);
        Assert.Equal(480, selected.Height);
    }

    [Fact]
    public void SelectBestFormat_PicksSmallestCoveringNativeModeForCustomSmallSize()
    {
        var formats = new[]
        {
            new MediaCaptureVideoFormat(1920, 1080, 30d, MediaCapturePixelFormat.Mjpeg),
            new MediaCaptureVideoFormat(1280, 720, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(640, 480, 30d, MediaCapturePixelFormat.Nv12),
            new MediaCaptureVideoFormat(320, 240, 30d, MediaCapturePixelFormat.Yuy2)
        };

        var selected = CaptureFormatSelector.SelectBestFormat(
            formats,
            requestedWidth: 64,
            requestedHeight: 48,
            requestedFps: null,
            requestedFormat: null,
            videoOptions: null);

        Assert.NotNull(selected);
        Assert.Equal(320, selected!.Width);
        Assert.Equal(240, selected.Height);
    }

    [Fact]
    public void ResolveTargetOutputSize_HonorsExplicitAndSingleAxisDimensions()
    {
        Assert.Equal((64, 48), CaptureFormatSelector.ResolveTargetOutputSize(64, 48, 640, 480));
        Assert.Equal((64, 48), CaptureFormatSelector.ResolveTargetOutputSize(64, null, 640, 480));
        Assert.Equal((64, 48), CaptureFormatSelector.ResolveTargetOutputSize(null, 48, 640, 480));
        Assert.Equal((640, 480), CaptureFormatSelector.ResolveTargetOutputSize(null, null, 640, 480));
        Assert.Equal((1920, 1080), CaptureFormatSelector.ResolveTargetOutputSize(1920, 1080, 1280, 720));
    }
}
