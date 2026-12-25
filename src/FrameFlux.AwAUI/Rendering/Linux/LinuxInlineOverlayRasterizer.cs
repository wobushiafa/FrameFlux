using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.UI;

namespace FrameFlux.AwAUI.Rendering.Linux;

/// <summary>
/// Rasterizes an in-tree AwAUI <see cref="MediaView.Overlay"/> subtree offscreen whenever its
/// recorded <see cref="DisplayList"/> changes and uploads premultiplied RGBA8888 pixels to a
/// Linux X11 EGL native video presenter for single-window, zero-lag GPU alpha compositing.
/// </summary>
internal sealed class LinuxInlineOverlayRasterizer : IDisposable
{
    private UIHost? _ownerHost;
    private Element? _overlayElement;
    private IAwAuiCompositedNativeOverlaySink? _sink;
    private SoftwareRenderBackend? _backend;
    private RenderTarget? _target;
    private byte[]? _pixelBuffer;
    private bool _subscribed;
    private bool _isActive;
    private bool _hasPublishedFrame;
    private ulong _lastContentHash;
    private int _lastCommandCount;
    private int _lastPixelWidth;
    private int _lastPixelHeight;
    private double _lastScale;
    private bool _disposed;

    internal bool IsActive => _isActive;

    internal bool CanHost(UIHost? ownerHost, out string? unavailableReason)
    {
        if (_disposed)
        {
            unavailableReason = "Inline native overlay rasterizer is disposed";
            return false;
        }

        if (ownerHost is null)
        {
            unavailableReason = "Native overlay requires an attached desktop UIHost";
            return false;
        }

        unavailableReason = null;
        return true;
    }

    internal void AttachHost(UIHost? ownerHost, Element? overlayElement)
    {
        if (_disposed)
        {
            return;
        }

        if (!ReferenceEquals(_overlayElement, overlayElement))
        {
            _overlayElement = overlayElement;
            InvalidateCache();
        }

        if (!ReferenceEquals(_ownerHost, ownerHost))
        {
            UnsubscribeHost();
            _ownerHost = ownerHost;
            InvalidateCache();
            if (_isActive && _ownerHost is not null)
            {
                SubscribeHost();
            }
        }

        if (_isActive)
        {
            CaptureIfDirty();
        }
    }

    internal void DetachHost()
    {
        UnsubscribeHost();
        _sink?.ClearOverlay();
        _ownerHost = null;
        _overlayElement = null;
        InvalidateCache();
    }

    internal void SetSink(IAwAuiCompositedNativeOverlaySink? sink)
    {
        if (_disposed)
        {
            return;
        }

        if (!ReferenceEquals(_sink, sink))
        {
            _sink?.ClearOverlay();
            _sink = sink;
            InvalidateCache();
        }

        if (_isActive)
        {
            CaptureIfDirty();
        }
    }

    internal void Activate(IAwAuiCompositedNativeOverlaySink? sink)
    {
        if (_disposed)
        {
            return;
        }

        if (sink is not null && !ReferenceEquals(_sink, sink))
        {
            _sink?.ClearOverlay();
            _sink = sink;
        }

        _isActive = true;
        InvalidateCache();
        SubscribeHost();
        CaptureIfDirty();
    }

    internal void NotifyOverlayContentChanged()
    {
        if (_disposed || !_isActive)
        {
            return;
        }

        if (_ownerHost?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(CaptureIfDirty);
            return;
        }

        CaptureIfDirty();
    }

    internal void Deactivate()
    {
        _isActive = false;
        UnsubscribeHost();
        _sink?.ClearOverlay();
        InvalidateCache();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isActive = false;
        UnsubscribeHost();
        _sink?.ClearOverlay();
        _target?.Dispose();
        _target = null;
        _backend?.Dispose();
        _backend = null;
        _pixelBuffer = null;
        _ownerHost = null;
        _overlayElement = null;
        _sink = null;
    }

    private void SubscribeHost()
    {
        if (_subscribed || _ownerHost is null)
        {
            return;
        }

        _ownerHost.FrameCompleted += OnOwnerFrameCompleted;
        _ownerHost.Closed += OnOwnerHostClosed;
        _subscribed = true;
    }

    private void UnsubscribeHost()
    {
        if (!_subscribed)
        {
            return;
        }

        _subscribed = false;
        if (_ownerHost is not null)
        {
            _ownerHost.FrameCompleted -= OnOwnerFrameCompleted;
            _ownerHost.Closed -= OnOwnerHostClosed;
        }
    }

    private void OnOwnerFrameCompleted(UIHost _) => CaptureIfDirty();

    private void OnOwnerHostClosed(UIHost _) => Deactivate();

    private void InvalidateCache()
    {
        _hasPublishedFrame = false;
        _lastContentHash = 0;
        _lastCommandCount = -1;
        _lastPixelWidth = 0;
        _lastPixelHeight = 0;
        _lastScale = 0d;
    }

    private void CaptureIfDirty()
    {
        if (_disposed || !_isActive)
        {
            return;
        }

        var host = _ownerHost;
        var element = _overlayElement;
        var sink = _sink;
        if (host is null || element is null || sink is null || !element.IsAttached || !element.IsVisible)
        {
            return;
        }

        if (host.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(CaptureIfDirty);
            return;
        }

        try
        {
            var displayList = host.Pipeline.TryRecordSubtreeDisplayList(element, exclude: null, out var bounds);
            if (displayList is null || displayList.IsEmpty || bounds.IsEmpty || bounds.Width <= 0f || bounds.Height <= 0f)
            {
                if (_hasPublishedFrame)
                {
                    sink.ClearOverlay();
                    InvalidateCache();
                }

                return;
            }

            var scale = host.EffectiveRenderScale;
            if (!double.IsFinite(scale) || scale <= 0d)
            {
                scale = 1d;
            }

            var pixelWidth = Math.Max(1, (int)Math.Ceiling(bounds.Width * scale));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(bounds.Height * scale));

            if (_hasPublishedFrame &&
                _lastContentHash == displayList.ContentHash &&
                _lastCommandCount == displayList.CommandCount &&
                _lastPixelWidth == pixelWidth &&
                _lastPixelHeight == pixelHeight &&
                Math.Abs(_lastScale - scale) < 0.001d)
            {
                return;
            }

            _backend ??= new SoftwareRenderBackend();
            var targetSize = new PixelSize(pixelWidth, pixelHeight);
            if (_target is null)
            {
                _target = _backend.CreateOffscreenTarget(targetSize, scale);
            }
            else if (_target.PixelSize != targetSize || Math.Abs(_target.Scale - scale) >= 0.001d)
            {
                _target.Resize(targetSize, scale);
            }

            var renderOptions = new RenderOptions(Color.Transparent);
            _target.Render(displayList, in renderOptions);

            var requiredBytes = checked(pixelWidth * pixelHeight * 4);
            if (_pixelBuffer is null || _pixelBuffer.Length < requiredBytes)
            {
                _pixelBuffer = new byte[requiredBytes];
            }

            var span = _pixelBuffer.AsSpan(0, requiredBytes);
            _target.ReadPixels(new PixelRect(0, 0, pixelWidth, pixelHeight), span, PixelFormat.Rgba8888);

            sink.UpdateOverlayRgba(span, pixelWidth, pixelHeight);
            _hasPublishedFrame = true;
            _lastContentHash = displayList.ContentHash;
            _lastCommandCount = displayList.CommandCount;
            _lastPixelWidth = pixelWidth;
            _lastPixelHeight = pixelHeight;
            _lastScale = scale;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("FrameFlux AwAUI Linux inline overlay rasterization failed: {0}", exception);
        }
    }
}
