namespace FrameFlux.Presentation;

/// <summary>
/// Optional internal contract implemented by GPU video outputs that adapt intermediate
/// textures and staging behavior to <see cref="MediaVideoOptions"/>.
/// </summary>
internal interface IConfigurableMediaVideoOutput
{
    void ConfigureVideoOptions(MediaVideoOptions options);
}

internal enum CompositionStretchKind
{
    None,
    Fill,
    Uniform,
    UniformToFill
}

/// <summary>
/// Computes the intermediate GPU composition texture dimensions from source frame size,
/// <see cref="MediaVideoOptions"/>, physical control viewport dimensions, and stretch mode.
/// In <see cref="MediaCompositionScalingMode.ViewportAdaptive"/> mode, output dimensions are
/// quantized into buckets and shrink transitions are debounced to avoid resize churn while
/// keeping multi-stream VRAM and GPU bandwidth low.
/// </summary>
internal sealed class MediaCompositionOutputSizePolicy
{
    internal const int DefaultBucketStep = 128;
    internal const int InitialUnlaidOutMaxDimension = 640;
    internal static readonly TimeSpan DefaultShrinkDebounce = TimeSpan.FromMilliseconds(300);

    private readonly TimeProvider _clock;
    private readonly int _bucketStep;
    private readonly TimeSpan _shrinkDebounce;

    private int _lastSourceWidth;
    private int _lastSourceHeight;
    private MediaCompositionScalingMode _lastScalingMode;
    private int? _lastMaximumWidth;
    private int? _lastMaximumHeight;
    private int _currentWidth;
    private int _currentHeight;
    private long _pendingShrinkSinceTicks;
    private int _pendingShrinkWidth;
    private int _pendingShrinkHeight;

    internal MediaCompositionOutputSizePolicy(
        TimeProvider? clock = null,
        int bucketStep = DefaultBucketStep,
        TimeSpan? shrinkDebounce = null)
    {
        if (bucketStep <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketStep));
        }

        _clock = clock ?? TimeProvider.System;
        _bucketStep = bucketStep;
        _shrinkDebounce = shrinkDebounce ?? DefaultShrinkDebounce;
    }

    internal void Reset()
    {
        _lastSourceWidth = 0;
        _lastSourceHeight = 0;
        _currentWidth = 0;
        _currentHeight = 0;
        ClearPendingShrink();
    }

    internal (int Width, int Height) Resolve(
        int sourceWidth,
        int sourceHeight,
        int viewportPhysicalWidth,
        int viewportPhysicalHeight,
        CompositionStretchKind stretch,
        MediaCompositionScalingMode scalingMode,
        int? maximumWidth,
        int? maximumHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (Math.Max(1, sourceWidth), Math.Max(1, sourceHeight));
        }

        var capped = FitWithinBounds(sourceWidth, sourceHeight, maximumWidth, maximumHeight);
        if (_lastSourceWidth != sourceWidth ||
            _lastSourceHeight != sourceHeight ||
            _lastScalingMode != scalingMode ||
            _lastMaximumWidth != maximumWidth ||
            _lastMaximumHeight != maximumHeight)
        {
            _lastSourceWidth = sourceWidth;
            _lastSourceHeight = sourceHeight;
            _lastScalingMode = scalingMode;
            _lastMaximumWidth = maximumWidth;
            _lastMaximumHeight = maximumHeight;
            _currentWidth = 0;
            _currentHeight = 0;
            ClearPendingShrink();
        }

        if (scalingMode != MediaCompositionScalingMode.ViewportAdaptive)
        {
            ClearPendingShrink();
            _currentWidth = capped.Width;
            _currentHeight = capped.Height;
            return capped;
        }

        var desired = ComputeViewportAdaptiveTarget(
            sourceWidth,
            sourceHeight,
            capped.Width,
            capped.Height,
            viewportPhysicalWidth,
            viewportPhysicalHeight,
            stretch);

        if (_currentWidth <= 0 || _currentHeight <= 0)
        {
            ClearPendingShrink();
            _currentWidth = desired.Width;
            _currentHeight = desired.Height;
            return desired;
        }

        if (desired.Width == _currentWidth && desired.Height == _currentHeight)
        {
            ClearPendingShrink();
            return (_currentWidth, _currentHeight);
        }

        // Grow immediately (e.g., maximizing a tile to fullscreen) so sharpness never lags.
        if (desired.Width >= _currentWidth && desired.Height >= _currentHeight)
        {
            ClearPendingShrink();
            _currentWidth = desired.Width;
            _currentHeight = desired.Height;
            return desired;
        }

        // Shrink only after debounce settles to avoid texture rebuild churn while dragging borders.
        if (_shrinkDebounce <= TimeSpan.Zero)
        {
            ClearPendingShrink();
            _currentWidth = desired.Width;
            _currentHeight = desired.Height;
            return desired;
        }

        var now = _clock.GetTimestamp();
        if (_pendingShrinkSinceTicks == 0 ||
            _pendingShrinkWidth != desired.Width ||
            _pendingShrinkHeight != desired.Height)
        {
            _pendingShrinkSinceTicks = now;
            _pendingShrinkWidth = desired.Width;
            _pendingShrinkHeight = desired.Height;
            return (_currentWidth, _currentHeight);
        }

        if (_clock.GetElapsedTime(_pendingShrinkSinceTicks, now) >= _shrinkDebounce)
        {
            ClearPendingShrink();
            _currentWidth = desired.Width;
            _currentHeight = desired.Height;
            return desired;
        }

        return (_currentWidth, _currentHeight);
    }

    internal static (int Width, int Height) FitWithinBounds(
        int sourceWidth,
        int sourceHeight,
        int? maximumWidth,
        int? maximumHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (Math.Max(1, sourceWidth), Math.Max(1, sourceHeight));
        }

        var hasMaxWidth = maximumWidth is > 0;
        var hasMaxHeight = maximumHeight is > 0;
        if (!hasMaxWidth && !hasMaxHeight)
        {
            return (sourceWidth, sourceHeight);
        }

        var widthScale = hasMaxWidth
            ? maximumWidth!.Value / (double)sourceWidth
            : double.PositiveInfinity;
        var heightScale = hasMaxHeight
            ? maximumHeight!.Value / (double)sourceHeight
            : double.PositiveInfinity;
        var scale = Math.Min(1d, Math.Min(widthScale, heightScale));
        if (scale >= 1d)
        {
            return (sourceWidth, sourceHeight);
        }

        var widthLimit = hasMaxWidth ? Math.Min(sourceWidth, maximumWidth!.Value) : sourceWidth;
        var heightLimit = hasMaxHeight ? Math.Min(sourceHeight, maximumHeight!.Value) : sourceHeight;
        var width = RoundEvenClamped(sourceWidth * scale, widthLimit);
        var height = RoundEvenClamped(sourceHeight * scale, heightLimit);
        return (width, height);
    }

    private (int Width, int Height) ComputeViewportAdaptiveTarget(
        int sourceWidth,
        int sourceHeight,
        int cappedWidth,
        int cappedHeight,
        int viewportPhysicalWidth,
        int viewportPhysicalHeight,
        CompositionStretchKind stretch)
    {
        if (stretch == CompositionStretchKind.None)
        {
            return (cappedWidth, cappedHeight);
        }

        if (viewportPhysicalWidth <= 0 || viewportPhysicalHeight <= 0)
        {
            return _currentWidth > 0 && _currentHeight > 0
                ? (_currentWidth, _currentHeight)
                : FitWithinBounds(
                    cappedWidth,
                    cappedHeight,
                    InitialUnlaidOutMaxDimension,
                    InitialUnlaidOutMaxDimension);
        }

        var scaleX = viewportPhysicalWidth / (double)sourceWidth;
        var scaleY = viewportPhysicalHeight / (double)sourceHeight;
        var requiredScale = stretch == CompositionStretchKind.Uniform
            ? Math.Min(scaleX, scaleY)
            : Math.Max(scaleX, scaleY);

        if (!double.IsFinite(requiredScale) || requiredScale >= 1d)
        {
            return (cappedWidth, cappedHeight);
        }

        var requiredWidth = Math.Max(1, (int)Math.Ceiling(sourceWidth * requiredScale));
        var requiredHeight = Math.Max(1, (int)Math.Ceiling(sourceHeight * requiredScale));
        if (requiredWidth >= cappedWidth || requiredHeight >= cappedHeight)
        {
            return (cappedWidth, cappedHeight);
        }

        var bucketWidth = QuantizeUp(requiredWidth, _bucketStep);
        if (bucketWidth >= cappedWidth - (_bucketStep / 2))
        {
            return (cappedWidth, cappedHeight);
        }

        var bucketHeight = RoundEvenClamped(
            bucketWidth * (double)sourceHeight / sourceWidth,
            cappedHeight);

        if (bucketHeight < requiredHeight)
        {
            bucketHeight = Math.Min(cappedHeight, QuantizeUp(requiredHeight, _bucketStep));
            if (bucketHeight >= cappedHeight - (_bucketStep / 2))
            {
                return (cappedWidth, cappedHeight);
            }

            bucketWidth = RoundEvenClamped(
                bucketHeight * (double)sourceWidth / sourceHeight,
                cappedWidth);
        }

        return (
            Math.Clamp(bucketWidth, 1, cappedWidth),
            Math.Clamp(bucketHeight, 1, cappedHeight));
    }

    private static int QuantizeUp(int value, int step) =>
        ((Math.Max(1, value) + step - 1) / step) * step;

    private static int RoundEvenClamped(double value, int upperBound)
    {
        if (upperBound <= 1)
        {
            return 1;
        }

        var rounded = (int)Math.Round(value / 2d, MidpointRounding.AwayFromZero) * 2;
        if (rounded < 2)
        {
            rounded = 2;
        }

        return Math.Min(rounded, upperBound);
    }

    private void ClearPendingShrink()
    {
        _pendingShrinkSinceTicks = 0;
        _pendingShrinkWidth = 0;
        _pendingShrinkHeight = 0;
    }
}
