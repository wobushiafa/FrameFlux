using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FrameFlux.Avalonia;

/// <summary>
/// Hosts composited video surfaces and applies orthogonal 90-degree rotations and horizontal mirroring
/// without clipping or affecting overlay controls.
/// </summary>
internal sealed class VideoTransformPanel : Panel
{
    private int _rotationDegrees;
    private bool _isMirrored;

    internal VideoTransformPanel()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    internal void SetTransform(int rotationDegrees, bool isMirrored)
    {
        var normalized = (((rotationDegrees % 360) + 360) % 360) switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
        if (_rotationDegrees == normalized && _isMirrored == isMirrored)
        {
            return;
        }

        _rotationDegrees = normalized;
        _isMirrored = isMirrored;
        UpdateChildTransforms();
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var swapAxes = _rotationDegrees is 90 or 270;
        var childAvailable = swapAxes
            ? new Size(availableSize.Height, availableSize.Width)
            : availableSize;
        var desiredWidth = 0d;
        var desiredHeight = 0d;

        foreach (var child in Children)
        {
            child.Measure(childAvailable);
            desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            desiredHeight = Math.Max(desiredHeight, child.DesiredSize.Height);
        }

        return swapAxes
            ? new Size(desiredHeight, desiredWidth)
            : new Size(desiredWidth, desiredHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var swapAxes = _rotationDegrees is 90 or 270;
        var childWidth = swapAxes ? finalSize.Height : finalSize.Width;
        var childHeight = swapAxes ? finalSize.Width : finalSize.Height;
        var offsetX = (finalSize.Width - childWidth) / 2d;
        var offsetY = (finalSize.Height - childHeight) / 2d;
        var childRect = new Rect(offsetX, offsetY, childWidth, childHeight);

        foreach (var child in Children)
        {
            ApplyTransform(child);
            child.Arrange(childRect);
        }

        return finalSize;
    }

    private void UpdateChildTransforms()
    {
        foreach (var child in Children)
        {
            ApplyTransform(child);
        }
    }

    private void ApplyTransform(Control child)
    {
        if (_rotationDegrees == 0 && !_isMirrored)
        {
            child.RenderTransform = null;
            return;
        }

        child.RenderTransformOrigin = RelativePoint.Center;
        var group = new TransformGroup();
        if (_isMirrored)
        {
            group.Children.Add(new ScaleTransform(-1d, 1d));
        }

        if (_rotationDegrees != 0)
        {
            group.Children.Add(new RotateTransform(_rotationDegrees));
        }

        child.RenderTransform = group;
    }
}
