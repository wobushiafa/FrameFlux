using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI.Rendering.Linux;

/// <summary>
/// Linux X11/XWayland child-window EGL presentation output mounted into an AwAUI
/// <see cref="NativeViewHost"/>.
/// </summary>
internal sealed class LinuxX11NativeSurfaceOutput :
    IAwAuiNativeSurfaceMediaOutput,
    IAwAuiCompositedNativeOverlaySink,
    IConfigurableMediaVideoOutput
{
    private readonly LatestMediaFrameSlot _frameSlot = new();
    private readonly LinuxX11EglPresenter _presenter = new();
    private readonly MediaPresentationFailureTracker _failureTracker = new();
    private readonly Action _presentPendingFrame;

    private NativeViewHostElement? _hostElement;
    private IDispatcher? _dispatcher;
    private NativeViewHandle _nativeHandle;
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private bool _presentationNotified;
    private bool _disposed;

    internal LinuxX11NativeSurfaceOutput()
    {
        _presentPendingFrame = PresentPendingFrame;
    }

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.DmaBuf;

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
        storageKind == MediaFrameStorageKind.DmaBuf ||
        (storageKind == MediaFrameStorageKind.CpuMemory &&
         pixelFormat is MediaPixelFormat.Bgra32 or MediaPixelFormat.Nv12 or MediaPixelFormat.Yuv420P);

    public void ConfigureVideoOptions(MediaVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _presenter.ShareDisplayContext =
            options.ResolveHardwareDeviceSharing() != MediaHardwareDeviceSharing.Dedicated;
    }

    public bool CanAttachHost(UIHost host)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var handle = host.Window.TryGetPlatformHandle();
        return handle is { IsValid: true } &&
               string.Equals(handle.Value.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase);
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
            !string.Equals(parent.Value.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase))
        {
            throw new PlatformNotSupportedException(
                "Linux NativeSurface requires AwAUI's X11 or XWayland host backend.");
        }

        var childXid = _presenter.CreateWindow(parent.Value.Handle);
        _nativeHandle = new NativeViewHandle(childXid, "frameflux-x11");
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
        if (_disposed ||
            _failureTracker.IsExhausted ||
            !Supports(frame.StorageKind, frame.PixelFormat) ||
            (frame.StorageKind == MediaFrameStorageKind.DmaBuf && !frame.TryGetDmaBuf(out _)) ||
            (frame.StorageKind == MediaFrameStorageKind.CpuMemory && !frame.TryGetCpuBuffer(out _)))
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

    public void UpdateOverlayRgba(ReadOnlySpan<byte> premultipliedRgba, int width, int height) =>
        _presenter.SetOverlayRgba(premultipliedRgba, width, height);

    public void ClearOverlay() =>
        _presenter.ClearOverlay();

    public void Clear()
    {
        _frameSlot.ReleasePendingFrame();
        _failureTracker.Reset();
        _presentationNotified = false;
        _presenter.Clear();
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
            if (_disposed || _nativeHandle.IsEmpty)
            {
                return;
            }

            var (targetWidth, targetHeight) = ResolveTargetPixelSize(frame.Width, frame.Height);
            if (frame.StorageKind == MediaFrameStorageKind.DmaBuf)
            {
                if (!frame.TryGetDmaBuf(out var dmaBuf))
                {
                    return;
                }

                _presenter.Present(dmaBuf, frame.Width, frame.Height, targetWidth, targetHeight, _stretch);
            }
            else if (frame.StorageKind == MediaFrameStorageKind.CpuMemory)
            {
                if (!frame.TryGetCpuBuffer(out var cpuFrame))
                {
                    return;
                }

                switch (frame.PixelFormat)
                {
                    case MediaPixelFormat.Bgra32:
                        _presenter.PresentCpuBgra(cpuFrame, frame.Width, frame.Height, targetWidth, targetHeight, _stretch);
                        break;
                    case MediaPixelFormat.Nv12:
                        _presenter.PresentCpuNv12(cpuFrame, frame.Width, frame.Height, targetWidth, targetHeight, _stretch);
                        break;
                    case MediaPixelFormat.Yuv420P:
                        _presenter.PresentCpuYuv420P(cpuFrame, frame.Width, frame.Height, targetWidth, targetHeight, _stretch);
                        break;
                    default:
                        return;
                }
            }
            else
            {
                return;
            }

            _failureTracker.ReportSuccess();
            if (!_presentationNotified)
            {
                _presentationNotified = true;
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError("FrameFlux AwAUI Linux NativeSurface presentation failed: {0}", exception);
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
}
