using Android.Graphics;
using Android.Views;
using Android.Widget;
using AwAUI.Android;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.FFmpeg.Android;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI.Rendering.Android;

/// <summary>
/// Android native <see cref="SurfaceView"/> presentation output mounted via AwAUI's
/// <see cref="AndroidNativeViewRegistry"/> and <see cref="NativeViewHost"/>.
/// </summary>
internal sealed class AndroidNativeSurfaceOutput :
    IAwAuiNativeSurfaceMediaOutput,
    IAndroidVideoSurfaceOutput,
    IMediaVideoOutputFeatureProvider
{
    private readonly object _surfaceSync = new();
    private readonly AndroidNativeSurfaceLifecycle _lifecycle = new();
    private readonly MediaPresentationFailureTracker _failureTracker = new(maximumAttempts: 1);
    private readonly SurfaceCallback _surfaceCallback;
    private readonly Action _updateNativeLayout;

    private NativeViewHostElement? _hostElement;
    private IDispatcher? _dispatcher;
    private NativeViewHandle _nativeHandle;
    private FrameLayout? _nativeHost;
    private SurfaceView? _surfaceView;
    private global::Android.Views.Surface? _decoderSurface;
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _appliedLayoutWidth = -1;
    private int _appliedLayoutHeight = -1;
    private int _layoutUpdateScheduled;
    private int _presentationNotified;

    internal AndroidNativeSurfaceOutput()
    {
        _surfaceCallback = new SurfaceCallback(this);
        _updateNativeLayout = UpdateNativeLayout;
    }

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;

    public NativeViewHandle NativeHandle => _nativeHandle;

    public MediaVideoStretch Stretch
    {
        get => _stretch;
        set
        {
            if (_stretch == value)
            {
                return;
            }

            _stretch = value;
            ScheduleLayoutUpdate();
        }
    }

    public event EventHandler? FramePresented;

    public event Action<object?, MediaPresentationFailure>? PresentationFailed;

    public event Action<NativeViewHandle>? NativeHandleChanged;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) => false;

    public bool TryPresent(IMediaFrameLease frame) => false;

    public object? GetVideoOutputFeature(Type featureType)
    {
        ArgumentNullException.ThrowIfNull(featureType);
        return featureType.IsInstanceOfType(this) ? this : null;
    }

    public bool CanAttachHost(UIHost host) =>
        OperatingSystem.IsAndroid() && host.Window.GetFeature<NativeViewHostManager>() is not null;

    public void AttachHost(NativeViewHostElement element, UIHost host, IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(host);
        if (_lifecycle.IsDisposed)
        {
            return;
        }

        _hostElement = element;
        _dispatcher = dispatcher;
        if (!_nativeHandle.IsEmpty)
        {
            return;
        }

        FrameLayout? container = null;
        SurfaceView? surfaceView = null;
        try
        {
            var context = (host.Window as AndroidWindow)?.Activity
                ?? global::Android.App.Application.Context
                ?? throw new PlatformNotSupportedException("Android Context is unavailable for NativeSurface.");

            container = new FrameLayout(context);
            container.SetClipChildren(true);
            container.SetClipToPadding(true);
            container.SetBackgroundColor(global::Android.Graphics.Color.Black);
            container.LayoutChange += OnHostContainerLayoutChange;

            surfaceView = new SurfaceView(context);
            surfaceView.SetBackgroundColor(global::Android.Graphics.Color.Black);
            surfaceView.SetZOrderOnTop(true);
            var holder = surfaceView.Holder ??
                throw new PlatformNotSupportedException("Android did not provide a SurfaceHolder.");
            holder.SetFormat(Format.Opaque);
            holder.AddCallback(_surfaceCallback);

            container.AddView(
                surfaceView,
                new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent,
                    GravityFlags.Center));

            var handle = AndroidNativeViewRegistry.Register(container, "frameflux-android-surface");
            lock (_surfaceSync)
            {
                ObjectDisposedException.ThrowIf(_lifecycle.IsDisposed, this);
                _nativeHost = container;
                _surfaceView = surfaceView;
                _nativeHandle = handle;
                _lifecycle.MarkHostCreated();
            }

            NativeHandleChanged?.Invoke(handle);
            UpdateNativeLayout();
        }
        catch (Exception exception)
        {
            if (container is not null)
            {
                container.LayoutChange -= OnHostContainerLayoutChange;
            }

            surfaceView?.Holder?.RemoveCallback(_surfaceCallback);
            container?.Dispose();
            SignalSurfaceFailure(exception);
            throw;
        }
    }

    public void DetachHost(NativeViewHostElement element)
    {
        if (!ReferenceEquals(_hostElement, element))
        {
            return;
        }

        _hostElement = null;
        var exception = new InvalidOperationException(
            "The Android NativeSurface host was detached while MediaCodec was active.");
        bool reportFailure;
        NativeViewHandle oldHandle;
        lock (_surfaceSync)
        {
            reportFailure = _lifecycle.MarkHostDestroyed(exception);
            oldHandle = _nativeHandle;
            _nativeHandle = NativeViewHandle.Empty;
        }

        if (!oldHandle.IsEmpty)
        {
            AndroidNativeViewRegistry.Unregister(oldHandle);
            NativeHandleChanged?.Invoke(NativeViewHandle.Empty);
        }

        DetachSurfaceCallback();
        if (reportFailure)
        {
            ReportFailure(exception);
        }
    }

    public global::Android.Views.Surface AcquireDecoderSurface(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_lifecycle.IsDisposed, this);
        lock (_surfaceSync)
        {
            if (_decoderSurface?.IsValid == true)
            {
                _lifecycle.MarkAcquired();
                return _decoderSurface;
            }

            _lifecycle.PrepareAcquire();
        }

        _lifecycle.WaitForSurface(cancellationToken);
        lock (_surfaceSync)
        {
            ObjectDisposedException.ThrowIf(_lifecycle.IsDisposed, this);
            if (_lifecycle.Failure is { } failure)
            {
                throw new PlatformNotSupportedException(
                    "The AwAUI Android native Surface is unavailable.",
                    failure);
            }

            if (_decoderSurface?.IsValid != true)
            {
                throw new PlatformNotSupportedException(
                    "The AwAUI Android native Surface was not created.");
            }

            _lifecycle.MarkAcquired();
            return _decoderSurface;
        }
    }

    public void SetDecodedVideoSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        lock (_surfaceSync)
        {
            if (_sourceWidth == width && _sourceHeight == height)
            {
                return;
            }

            _sourceWidth = width;
            _sourceHeight = height;
        }

        ScheduleLayoutUpdate();
    }

    public void NotifyFrameRendered()
    {
        if (_lifecycle.IsDisposed || Interlocked.Exchange(ref _presentationNotified, 1) != 0)
        {
            return;
        }

        PostToUi(() =>
        {
            if (!_lifecycle.IsDisposed)
            {
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    public void Clear()
    {
        Volatile.Write(ref _presentationNotified, 0);
        _failureTracker.Reset();
    }

    public ValueTask ReleaseResourcesAsync()
    {
        Volatile.Write(ref _presentationNotified, 0);
        lock (_surfaceSync)
        {
            _lifecycle.MarkReleased();
        }

        _failureTracker.Reset();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        NativeViewHandle oldHandle;
        lock (_surfaceSync)
        {
            if (!_lifecycle.MarkDisposed(new ObjectDisposedException(GetType().FullName)))
            {
                return ValueTask.CompletedTask;
            }

            oldHandle = _nativeHandle;
            _nativeHandle = NativeViewHandle.Empty;
        }

        if (!oldHandle.IsEmpty)
        {
            AndroidNativeViewRegistry.Unregister(oldHandle);
        }

        DetachSurfaceCallback();
        _surfaceCallback.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    private void OnHostContainerLayoutChange(object? sender, View.LayoutChangeEventArgs e) =>
        ScheduleLayoutUpdate();

    private void OnSurfaceCreated(ISurfaceHolder holder)
    {
        var surface = holder.Surface;
        Exception? failure = null;
        lock (_surfaceSync)
        {
            if (_lifecycle.IsDisposed)
            {
                return;
            }

            if (surface?.IsValid != true)
            {
                failure = new PlatformNotSupportedException("Android created an invalid NativeSurface.");
                _decoderSurface = null;
                _lifecycle.MarkSurfaceFailure(failure);
            }
            else
            {
                _decoderSurface = surface;
                _lifecycle.MarkSurfaceReady();
            }
        }

        if (failure is null)
        {
            _failureTracker.ReportSuccess();
            ScheduleLayoutUpdate();
        }
        else
        {
            ReportFailure(failure);
        }
    }

    private void OnSurfaceChanged(ISurfaceHolder holder, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var surface = holder.Surface;
        lock (_surfaceSync)
        {
            if (_lifecycle.IsDisposed)
            {
                return;
            }

            if (surface?.IsValid == true)
            {
                _decoderSurface = surface;
                _lifecycle.MarkSurfaceReady();
            }
        }

        ScheduleLayoutUpdate();
    }

    private void OnSurfaceDestroyed()
    {
        bool reportFailure;
        lock (_surfaceSync)
        {
            _decoderSurface = null;
            reportFailure = _lifecycle.MarkSurfaceDestroyed();
        }

        if (reportFailure)
        {
            ReportFailure(new InvalidOperationException(
                "The Android NativeSurface was destroyed while MediaCodec was active."));
        }
    }

    private void ScheduleLayoutUpdate()
    {
        if (_lifecycle.IsDisposed || Interlocked.Exchange(ref _layoutUpdateScheduled, 1) != 0)
        {
            return;
        }

        PostToUi(_updateNativeLayout);
    }

    private void UpdateNativeLayout()
    {
        Volatile.Write(ref _layoutUpdateScheduled, 0);
        FrameLayout? host;
        SurfaceView? surfaceView;
        int sourceWidth;
        int sourceHeight;
        MediaVideoStretch stretch;
        lock (_surfaceSync)
        {
            if (_lifecycle.IsDisposed)
            {
                return;
            }

            host = _nativeHost;
            surfaceView = _surfaceView;
            sourceWidth = _sourceWidth;
            sourceHeight = _sourceHeight;
            stretch = _stretch;
        }

        if (host is null || surfaceView is null)
        {
            return;
        }

        var targetWidth = host.Width;
        var targetHeight = host.Height;
        if ((targetWidth <= 0 || targetHeight <= 0) && _hostElement?.LastSubmittedLayout is { } submitted)
        {
            var scale = submitted.RenderScale > 0 && double.IsFinite(submitted.RenderScale) ? submitted.RenderScale : 1d;
            targetWidth = Math.Max(0, (int)Math.Round(submitted.Bounds.Width * scale, MidpointRounding.AwayFromZero));
            targetHeight = Math.Max(0, (int)Math.Round(submitted.Bounds.Height * scale, MidpointRounding.AwayFromZero));
        }

        if (targetWidth <= 0 || targetHeight <= 0)
        {
            return;
        }

        var layout = AndroidNativeSurfaceLayoutCalculator.Calculate(
            sourceWidth,
            sourceHeight,
            targetWidth,
            targetHeight,
            stretch);
        if (layout.Width == _appliedLayoutWidth && layout.Height == _appliedLayoutHeight)
        {
            return;
        }

        _appliedLayoutWidth = layout.Width;
        _appliedLayoutHeight = layout.Height;
        surfaceView.LayoutParameters = new FrameLayout.LayoutParams(
            layout.Width,
            layout.Height,
            GravityFlags.Center);
        surfaceView.RequestLayout();
    }

    private void DetachSurfaceCallback()
    {
        FrameLayout? host;
        SurfaceView? surfaceView;
        lock (_surfaceSync)
        {
            host = _nativeHost;
            surfaceView = _surfaceView;
            _nativeHost = null;
            _surfaceView = null;
            _decoderSurface = null;
            _appliedLayoutWidth = -1;
            _appliedLayoutHeight = -1;
        }

        if (host is not null)
        {
            host.LayoutChange -= OnHostContainerLayoutChange;
        }

        surfaceView?.Holder?.RemoveCallback(_surfaceCallback);
        surfaceView?.Dispose();
        host?.Dispose();
    }

    private void SignalSurfaceFailure(Exception exception)
    {
        lock (_surfaceSync)
        {
            _lifecycle.MarkSurfaceFailure(exception);
        }
    }

    private void ReportFailure(Exception exception)
    {
        if (_lifecycle.IsDisposed || _failureTracker.IsExhausted)
        {
            return;
        }

        var failure = _failureTracker.Register(exception);
        PostToUi(() =>
        {
            if (!_lifecycle.IsDisposed)
            {
                PresentationFailed?.Invoke(this, failure);
            }
        });
    }

    private void PostToUi(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }

    private sealed class SurfaceCallback(AndroidNativeSurfaceOutput owner) : Java.Lang.Object, ISurfaceHolderCallback
    {
        public void SurfaceCreated(ISurfaceHolder holder) => owner.OnSurfaceCreated(holder);

        public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height) =>
            owner.OnSurfaceChanged(holder, width, height);

        public void SurfaceDestroyed(ISurfaceHolder holder) => owner.OnSurfaceDestroyed();
    }
}
