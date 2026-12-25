using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;
using FrameFlux.Rendering.Windows;

namespace FrameFlux.AwAUI.Rendering.Windows;

/// <summary>
/// Windows native child-HWND DXGI SwapChain presentation output mounted into an AwAUI
/// <see cref="NativeViewHost"/>.
/// </summary>
internal sealed class WindowsD3D11NativeSurfaceOutput : IAwAuiNativeSurfaceMediaOutput
{
    private readonly LatestMediaFrameSlot _frameSlot = new();
    private readonly WindowsD3D11Presenter _presenter = new();
    private readonly MediaPresentationFailureTracker _failureTracker = new();
    private readonly Action _presentPendingFrame;

    private NativeViewHostElement? _hostElement;
    private IDispatcher? _dispatcher;
    private NativeViewHandle _nativeHandle;
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private bool _presentationNotified;
    private bool _disposed;

    internal WindowsD3D11NativeSurfaceOutput()
    {
        _presentPendingFrame = PresentPendingFrame;
    }

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.D3D11Texture;

    public NativeViewHandle NativeHandle => _nativeHandle;

    public MediaVideoStretch Stretch
    {
        get => _stretch;
        set => _stretch = value;
    }

    public event EventHandler? FramePresented;

    public event Action<object?, MediaPresentationFailure>? PresentationFailed;

    public event Action<NativeViewHandle>? NativeHandleChanged;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
        storageKind == MediaFrameStorageKind.D3D11Texture;

    public bool CanAttachHost(UIHost host)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var handle = host.Window.TryGetPlatformHandle();
        return handle is { IsValid: true } &&
               string.Equals(handle.Value.HandleDescriptor, "HWND", StringComparison.OrdinalIgnoreCase);
    }

    public void AttachHost(NativeViewHostElement element, UIHost host, IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(host);
        if (_disposed)
        {
            return;
        }

        _hostElement = element;
        _dispatcher = dispatcher;
        if (!_nativeHandle.IsEmpty)
        {
            return;
        }

        var parent = host.Window.TryGetPlatformHandle();
        if (parent is not { IsValid: true } ||
            !string.Equals(parent.Value.HandleDescriptor, "HWND", StringComparison.OrdinalIgnoreCase))
        {
            throw new PlatformNotSupportedException(
                "Windows NativeSurface requires an AwAUI Win32 HWND host window.");
        }

        var childHwnd = _presenter.CreateWindow(parent.Value.Handle);
        _nativeHandle = new NativeViewHandle(childHwnd, "frameflux-d3d11");
        NativeHandleChanged?.Invoke(_nativeHandle);

        if (_frameSlot.HasPendingFrame)
        {
            SchedulePresentation();
        }
    }

    public void DetachHost(NativeViewHostElement element)
    {
        if (!ReferenceEquals(_hostElement, element))
        {
            return;
        }

        _hostElement = null;
        _presentationNotified = false;
        _presenter.DestroyWindow();
        if (!_nativeHandle.IsEmpty)
        {
            _nativeHandle = NativeViewHandle.Empty;
            NativeHandleChanged?.Invoke(_nativeHandle);
        }
    }

    public bool TryPresent(IMediaFrameLease frame)
    {
        if (_disposed || _failureTracker.IsExhausted || !frame.TryGetD3D11Texture(out _))
        {
            return false;
        }

        if (!_frameSlot.TrySubmit(frame, out var schedulePresentation))
        {
            return false;
        }

        if (schedulePresentation)
        {
            SchedulePresentation();
        }

        return true;
    }

    public void Clear()
    {
        _frameSlot.ReleasePendingFrame();
        _failureTracker.Reset();
        _presentationNotified = false;
        _presenter.Reset();
    }

    public ValueTask ReleaseResourcesAsync()
    {
        Clear();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _frameSlot.Dispose();
        _presenter.Dispose();
        _hostElement = null;
        _nativeHandle = NativeViewHandle.Empty;
        return ValueTask.CompletedTask;
    }

    private void SchedulePresentation()
    {
        if (_disposed || _nativeHandle.IsEmpty)
        {
            return;
        }

        try
        {
            var dispatcher = _dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                _presentPendingFrame();
            }
            else
            {
                dispatcher.Post(_presentPendingFrame);
            }
        }
        catch
        {
            _frameSlot.Clear();
        }
    }

    private void PresentPendingFrame()
    {
        var frame = _frameSlot.TakeForPresentation();
        if (frame is null)
        {
            if (_frameSlot.CompletePresentation())
            {
                SchedulePresentation();
            }

            return;
        }

        try
        {
            if (_disposed || _nativeHandle.IsEmpty || !frame.TryGetD3D11Texture(out var texture))
            {
                return;
            }

            var (targetWidth, targetHeight) = ResolveTargetPixelSize(frame.Width, frame.Height);
            _presenter.Present(
                frame.Width,
                frame.Height,
                texture,
                targetWidth,
                targetHeight,
                ToMediaStretchMode(_stretch));
            _failureTracker.ReportSuccess();
            if (!_presentationNotified)
            {
                _presentationNotified = true;
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError("FrameFlux AwAUI Windows D3D11 native surface presentation failed: {0}", exception);
            _presenter.Reset();
            _presentationNotified = false;
            PresentationFailed?.Invoke(this, _failureTracker.Register(exception));
        }
        finally
        {
            frame.Dispose();
            if (_frameSlot.CompletePresentation())
            {
                SchedulePresentation();
            }
        }
    }

    private (int Width, int Height) ResolveTargetPixelSize(int fallbackWidth, int fallbackHeight)
    {
        if (_hostElement?.LastSubmittedLayout is { } layout &&
            !layout.Bounds.IsEmpty &&
            layout.Bounds.Width > 0 &&
            layout.Bounds.Height > 0)
        {
            var scale = layout.RenderScale > 0 && double.IsFinite(layout.RenderScale) ? layout.RenderScale : 1d;
            return (
                Math.Max(1, (int)Math.Ceiling(layout.Bounds.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(layout.Bounds.Height * scale)));
        }

        return (Math.Max(1, fallbackWidth), Math.Max(1, fallbackHeight));
    }

    private static MediaStretchMode ToMediaStretchMode(MediaVideoStretch stretch) => stretch switch
    {
        MediaVideoStretch.None => MediaStretchMode.None,
        MediaVideoStretch.Fill => MediaStretchMode.Fill,
        MediaVideoStretch.UniformToFill => MediaStretchMode.UniformToFill,
        _ => MediaStretchMode.Uniform
    };
}
