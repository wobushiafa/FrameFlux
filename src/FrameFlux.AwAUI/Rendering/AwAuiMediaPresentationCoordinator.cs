using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI;

internal sealed class AwAuiMediaPresentationCoordinator : IAsyncDisposable
{
    private readonly Action<MediaVideoPresentationMode?> _modeChanged;
    private readonly Action<string> _diagnosticsChanged;
    private readonly Action<MediaPresentationFailure> _presentationFailed;
    private readonly Action _framePresented;
    private readonly Action _visualStateChanged;
    private readonly Action _reconfigureRequested;
    private readonly AwAuiSoftwareBitmapMediaOutput _softwareOutput = new();
    private readonly AwAuiNativeOverlayWindowHost _nativeOverlayHost;
#if !ANDROID
    private readonly Rendering.Linux.LinuxInlineOverlayRasterizer? _linuxInlineOverlay =
        OperatingSystem.IsLinux() ? new Rendering.Linux.LinuxInlineOverlayRasterizer() : null;
#endif
    private readonly IAwAuiGpuCompositionMediaOutput? _gpuOutput;
    private readonly Func<IAwAuiNativeSurfaceMediaOutput?>? _nativeOutputFactory;

    private IAwAuiNativeSurfaceMediaOutput? _nativeOutput;
    private GpuViewportElement? _gpuViewportElement;
    private GpuSurface? _gpuSurface;
    private GpuInteropFeature? _gpuInterop;
    private PixelSize _viewportPixelSize;
    private bool _gpuViewportAttached;
    private NativeViewHostElement? _nativeHostElement;
    private UIHost? _viewHost;
    private UIHost? _uiHost;
    private IDispatcher? _dispatcher;

    private Node? _overlayContent;
    private bool _hasOverlay;
    private bool _usesNativeOverlayHost;
    private bool _usesInlineNativeOverlay;
    private int _videoRotationDegrees;
    private bool _isMirrored;
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private MediaVideoPresentationMode _configuredRequestedMode = MediaVideoPresentationMode.Automatic;
    private MediaVideoPresentationMode? _effectiveMode;
    private MediaVideoPresentationMode? _presentationFallbackMode;
    private string? _presentationFallbackReason;
    private bool _usesNativeSurface;
    private NativeViewHandle _nativeHandle;
    private bool _disposed;

    internal AwAuiMediaPresentationCoordinator(
        Action<MediaVideoPresentationMode?> modeChanged,
        Action<string> diagnosticsChanged,
        Action<MediaPresentationFailure> presentationFailed,
        Action framePresented,
        Action visualStateChanged,
        Action reconfigureRequested)
    {
        _modeChanged = modeChanged;
        _diagnosticsChanged = diagnosticsChanged;
        _presentationFailed = presentationFailed;
        _framePresented = framePresented;
        _visualStateChanged = visualStateChanged;
        _reconfigureRequested = reconfigureRequested;

        _softwareOutput.FramePresented += OnSoftwareFramePresented;
        _nativeOverlayHost = new AwAuiNativeOverlayWindowHost(OnNativeOverlayUnavailable);

        var platformOutputs = AwAuiPlatformMediaOutputRegistry.TryCreate();
        _gpuOutput = platformOutputs.GpuComposition;
        _nativeOutputFactory = platformOutputs.CreateNativeSurface;
        if (_gpuOutput is not null)
        {
            _gpuOutput.FramePresented += OnGpuFramePresented;
            _gpuOutput.PresentationFailed += OnPlatformPresentationFailed;
        }
    }

    internal bool HasVideoTransform => _videoRotationDegrees != 0 || _isMirrored;

    internal int VideoRotationDegrees => _videoRotationDegrees;

    internal bool IsMirrored => _isMirrored;

    internal bool UsesNativeSurface => _usesNativeSurface;

    internal bool UsesNativeOverlayHost => _usesNativeOverlayHost;

    internal bool UsesInlineNativeOverlay => _usesInlineNativeOverlay;

    internal NativeViewHandle NativeHandle => _nativeHandle;

    internal PixelSize ViewportPixelSize => _viewportPixelSize;

    internal IDispatcher? Dispatcher => _dispatcher;

    internal bool IsNativeOverlaySupported => CanSupportNativeOverlay(out _);

    internal bool SetVideoTransform(int rotationDegrees, bool isMirrored)
    {
        var normalized = (((rotationDegrees % 360) + 360) % 360) switch
        {
            90 => 90,
            180 => 180,
            270 => 270,
            _ => 0
        };
        var hadTransform = HasVideoTransform;
        var changed = _videoRotationDegrees != normalized || _isMirrored != isMirrored;
        _videoRotationDegrees = normalized;
        _isMirrored = isMirrored;
        if (changed)
        {
            _visualStateChanged();
        }

        return hadTransform != HasVideoTransform;
    }

    internal void SetStretch(MediaVideoStretch stretch)
    {
        if (_stretch == stretch)
        {
            return;
        }

        _stretch = stretch;
        if (_gpuOutput is not null)
        {
            _gpuOutput.Stretch = stretch;
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.Stretch = stretch;
        }

        _visualStateChanged();
    }

    internal void AttachViewHost(UIHost? ownerHost, Element? anchorElement, Element? overlayElement)
    {
        if (_disposed)
        {
            return;
        }

        _viewHost = ownerHost;
        _nativeOverlayHost.AttachOwner(ownerHost, anchorElement);
#if !ANDROID
        _linuxInlineOverlay?.AttachHost(ownerHost, overlayElement);
#endif
    }

    internal void DetachViewHost()
    {
        _viewHost = null;
        _nativeOverlayHost.DetachOwner();
#if !ANDROID
        _linuxInlineOverlay?.DetachHost();
#endif
    }

    internal void SetHasOverlay(bool hasOverlay)
    {
        _hasOverlay = hasOverlay;
    }

    internal void SetOverlayContent(Node? content)
    {
        _overlayContent = content;
        _hasOverlay = content is not null;
        _nativeOverlayHost.SetOverlayContent(content);
#if !ANDROID
        _linuxInlineOverlay?.NotifyOverlayContentChanged();
#endif

        if (_disposed || !_usesNativeSurface || _effectiveMode != MediaVideoPresentationMode.NativeSurface)
        {
            return;
        }

        if (_hasOverlay && CanSupportNativeOverlay(out _))
        {
            ApplyOverlayPlacement(useNativeOverlayHost: true);
            UpdatePresentationState(
                MediaVideoPresentationMode.NativeSurface,
                "NativeSurface (Overlay window active)");
        }
        else if (!_hasOverlay)
        {
            ApplyOverlayPlacement(useNativeOverlayHost: false);
            UpdatePresentationState(
                MediaVideoPresentationMode.NativeSurface,
                "NativeSurface");
        }
    }

    internal void SetDispatcher(IDispatcher? dispatcher)
    {
        if (dispatcher is not null)
        {
            _dispatcher = dispatcher;
        }
    }

    internal void AttachGpuViewport(GpuViewportReadyEventArgs args, IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        _gpuViewportElement = args.Element;
        _gpuSurface = args.Surface;
        _gpuInterop = args.Interop;
        _viewportPixelSize = args.PixelSize;
        _gpuViewportAttached = true;
        if (dispatcher is not null)
        {
            _dispatcher = dispatcher;
        }

        _softwareOutput.AttachSurface(args.Surface, _dispatcher);

        if (_gpuOutput is not null)
        {
            if (_gpuOutput.IsSupported(args.Interop))
            {
                _gpuOutput.AttachGpuViewport(
                    args.Element,
                    args.Surface,
                    args.Interop,
                    args.PixelSize,
                    _dispatcher);
            }
            else if (_effectiveMode == MediaVideoPresentationMode.GpuComposition)
            {
                // Playback was configured before the GpuViewport reported its backend,
                // and this host runs on a software/incompatible renderer. Reconfigure cleanly.
                _presentationFallbackMode = MediaVideoPresentationMode.SoftwareBitmap;
                _presentationFallbackReason = args.Interop is null
                    ? "AwAUI software renderer active"
                    : $"AwAUI GPU interop '{args.Interop.BackendApi}' does not support this platform handle";
                _reconfigureRequested();
            }
        }
    }

    internal void UpdateViewportSize(PixelSize pixelSize)
    {
        if (_disposed || _viewportPixelSize == pixelSize)
        {
            return;
        }

        _viewportPixelSize = pixelSize;
        _gpuOutput?.UpdateViewportSize(pixelSize);
    }

    internal void OnGpuResourcesInvalidated()
    {
        if (_disposed)
        {
            return;
        }

        _gpuOutput?.OnResourcesInvalidated();
    }

    internal void OnGpuContextLost()
    {
        if (_disposed)
        {
            return;
        }

        _gpuOutput?.OnContextLost();
    }

    internal void DetachGpuViewport()
    {
        _gpuViewportAttached = false;
        _gpuViewportElement = null;
        _gpuSurface = null;
        _gpuInterop = null;
        _softwareOutput.DetachSurface();
        _gpuOutput?.DetachGpuViewport();
    }

    internal void AttachNativeHost(NativeViewHostElement element, UIHost? uiHost, IDispatcher? dispatcher)
    {
        if (_disposed)
        {
            return;
        }

        if (dispatcher is not null)
        {
            _dispatcher = dispatcher;
        }

        if (uiHost is null)
        {
            if (ReferenceEquals(_nativeHostElement, element))
            {
                _nativeOutput?.DetachHost(element);
                _nativeOverlayHost.SetNativeHostElement(null);
                _nativeHostElement = null;
                _uiHost = null;
                UpdateNativeHandle(NativeViewHandle.Empty);
            }

            return;
        }

        _nativeHostElement = element;
        _uiHost = uiHost;
        _nativeOverlayHost.SetNativeHostElement(element);

        if (_nativeOutput is not null)
        {
            if (_nativeOutput.CanAttachHost(uiHost))
            {
                _nativeOutput.AttachHost(element, uiHost, _dispatcher);
                UpdateNativeHandle(_nativeOutput.NativeHandle);
            }
            else if (_effectiveMode == MediaVideoPresentationMode.NativeSurface)
            {
                _presentationFallbackMode = MediaPresentationFallbackPolicy.Resolve(
                    failedNativeSurface: true,
                    gpuCompositionAvailable: IsGpuCompositionAvailable());
                _presentationFallbackReason = "Active AwAUI window backend cannot host a native video surface";
                _reconfigureRequested();
            }
        }
    }

    internal void OnNativeOverlayOcclusionChanged(NativeViewHostElement element, bool occluded)
    {
        if (_disposed)
        {
            return;
        }

        element.SetAutoSuppressed(occluded);
        _nativeOverlayHost.SetOccluded(occluded);
    }

    internal IMediaVideoOutput Configure(
        MediaOpenOptions options,
        MediaVideoPresentationMode requestedMode,
        MediaVideoStretch stretch)
    {
        _configuredRequestedMode = requestedMode;
        var effectiveRequest = _presentationFallbackMode ?? requestedMode;
        var gpuAvailable = IsGpuCompositionAvailable();
        var nativeAvailable = IsNativeSurfaceAvailable();
        var nativeOverlaySupported = CanSupportNativeOverlay(out var nativeOverlayUnavailableReason);
        var plan = MediaPresentationPolicy.Resolve(
            effectiveRequest,
            options,
            gpuCompositionAvailable: gpuAvailable,
            nativeSurfaceAvailable: nativeAvailable,
            hasOverlay: _hasOverlay,
            nativeOverlaySupported: nativeOverlaySupported,
            nativeOverlayUnavailableReason: nativeOverlayUnavailableReason ??
                "NativeSurface does not support composited AwAUI overlays",
            requiresVideoTransform: HasVideoTransform);

        var diagnostics = _presentationFallbackMode is not null && _presentationFallbackReason is not null
            ? $"{requestedMode} -> {plan.EffectiveMode} ({_presentationFallbackReason})"
            : plan.Diagnostics;

        if (plan.IsFallback || _presentationFallbackMode is not null)
        {
            Trace.TraceWarning("FrameFlux AwAUI presentation fallback: {0}", diagnostics);
        }

        if (plan.UsesNativeSurface)
        {
            EnsureNativeOutput();
        }

        _stretch = stretch;
        if (_gpuOutput is not null)
        {
            _gpuOutput.Stretch = stretch;
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.Stretch = stretch;
        }

        if (_gpuOutput is IConfigurableMediaVideoOutput configurableGpuOutput)
        {
            configurableGpuOutput.ConfigureVideoOptions(options.Video);
        }

        if (_nativeOutput is IConfigurableMediaVideoOutput configurableNativeOutput)
        {
            configurableNativeOutput.ConfigureVideoOptions(options.Video);
        }

        SetUsesNativeSurface(plan.UsesNativeSurface);
        ApplyOverlayPlacement(plan.UsesNativeOverlayHost);
        if (!plan.UsesGpuComposition && !plan.UsesNativeSurface)
        {
            _softwareOutput.RequestClearGpuTextureBeforeFallback();
        }

        var primaryOutput = plan.UsesNativeSurface
            ? (IMediaVideoOutput)_nativeOutput!
            : plan.UsesGpuComposition
                ? _gpuOutput!
                : _softwareOutput;

        var output = plan.UsesNativeSurface || plan.UsesGpuComposition
            ? new AdaptiveMediaVideoOutput(primaryOutput, _softwareOutput)
            : primaryOutput;

        UpdatePresentationState(plan.EffectiveMode, diagnostics);
        return output;
    }

    internal void ClearSoftwareFallback()
    {
        _presentationFallbackMode = null;
        _presentationFallbackReason = null;
    }

    internal void Reset()
    {
        _softwareOutput.Clear();
        _gpuOutput?.Clear();
        _nativeOutput?.Clear();
        ApplyOverlayPlacement(false);
        SetUsesNativeSurface(false);
        UpdatePresentationState(null, MediaPresentationPolicy.DefaultDiagnostics);
    }

    internal async ValueTask ReleaseResourcesAsync()
    {
        if (_gpuOutput is not null)
        {
            await _gpuOutput.ReleaseResourcesAsync();
        }

        if (_nativeOutput is not null)
        {
            await _nativeOutput.ReleaseResourcesAsync();
        }

        Reset();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _nativeOverlayHost.Dispose();
#if !ANDROID
        _linuxInlineOverlay?.Dispose();
#endif
        _softwareOutput.FramePresented -= OnSoftwareFramePresented;
        _softwareOutput.Dispose();

        if (_gpuOutput is not null)
        {
            _gpuOutput.FramePresented -= OnGpuFramePresented;
            _gpuOutput.PresentationFailed -= OnPlatformPresentationFailed;
            _gpuOutput.DetachGpuViewport();
            await _gpuOutput.DisposeAsync();
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.FramePresented -= OnNativeFramePresented;
            _nativeOutput.PresentationFailed -= OnPlatformPresentationFailed;
            _nativeOutput.NativeHandleChanged -= OnNativeHandleChanged;
            if (_nativeHostElement is not null)
            {
                _nativeOutput.DetachHost(_nativeHostElement);
            }

            await _nativeOutput.DisposeAsync();
            _nativeOutput = null;
        }

        _gpuViewportElement = null;
        _gpuSurface = null;
        _gpuInterop = null;
        _nativeHostElement = null;
        _uiHost = null;
        _nativeHandle = NativeViewHandle.Empty;
    }

    private bool IsGpuCompositionAvailable()
    {
        if (_gpuOutput is null)
        {
            return false;
        }

        if (!_gpuViewportAttached)
        {
            return true;
        }

        return _gpuOutput.IsSupported(_gpuInterop);
    }

    private bool IsNativeSurfaceAvailable()
    {
        if (_nativeOutputFactory is null)
        {
            return false;
        }

        if (_nativeOutput is not null && _uiHost is not null)
        {
            return _nativeOutput.CanAttachHost(_uiHost);
        }

        return true;
    }

    private void EnsureNativeOutput()
    {
        if (_nativeOutput is not null)
        {
            if (_nativeHostElement is not null && _uiHost is not null && _nativeHandle.IsEmpty)
            {
                if (_nativeOutput.CanAttachHost(_uiHost))
                {
                    _nativeOutput.AttachHost(_nativeHostElement, _uiHost, _dispatcher);
                    UpdateNativeHandle(_nativeOutput.NativeHandle);
                }
            }

            return;
        }

        var nativeOutput = _nativeOutputFactory?.Invoke() ??
            throw new PlatformNotSupportedException(
                "The active AwAUI platform cannot create a native media surface.");
        nativeOutput.Stretch = _stretch;
        nativeOutput.FramePresented += OnNativeFramePresented;
        nativeOutput.PresentationFailed += OnPlatformPresentationFailed;
        nativeOutput.NativeHandleChanged += OnNativeHandleChanged;
        _nativeOutput = nativeOutput;
#if !ANDROID
        if (nativeOutput is IAwAuiCompositedNativeOverlaySink overlaySink)
        {
            _linuxInlineOverlay?.SetSink(overlaySink);
        }
#endif

        if (_nativeHostElement is not null && _uiHost is not null && nativeOutput.CanAttachHost(_uiHost))
        {
            nativeOutput.AttachHost(_nativeHostElement, _uiHost, _dispatcher);
            UpdateNativeHandle(nativeOutput.NativeHandle);
        }
    }

    private void OnNativeHandleChanged(NativeViewHandle handle) =>
        UpdateNativeHandle(handle);

    private void UpdateNativeHandle(NativeViewHandle handle)
    {
        if (_nativeHandle == handle)
        {
            return;
        }

        _nativeHandle = handle;
        _visualStateChanged();
    }

    private void SetUsesNativeSurface(bool usesNative)
    {
        if (_usesNativeSurface == usesNative)
        {
            return;
        }

        _usesNativeSurface = usesNative;
        _visualStateChanged();
    }

    private bool CanUseInlineNativeOverlay(out string? unavailableReason)
    {
#if !ANDROID
        if (_linuxInlineOverlay is not null &&
            (_nativeOutput is null || _nativeOutput is IAwAuiCompositedNativeOverlaySink))
        {
            var host = _uiHost ?? _viewHost;
            if (host is not null &&
                host.Window.TryGetPlatformHandle() is { IsValid: true } handle &&
                string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase) &&
                _linuxInlineOverlay.CanHost(host, out unavailableReason))
            {
                return true;
            }
        }
#endif
        unavailableReason = null;
        return false;
    }

    private bool CanSupportNativeOverlay(out string? unavailableReason)
    {
        if (CanUseInlineNativeOverlay(out unavailableReason))
        {
            return true;
        }

        return _nativeOverlayHost.CanHost(out unavailableReason);
    }

    private void ApplyOverlayPlacement(bool useNativeOverlayHost)
    {
        var effective = useNativeOverlayHost && _overlayContent is not null && !_disposed;
        var useInline = effective && CanUseInlineNativeOverlay(out _);
        var useExternalWindow = effective && !useInline;

        var visualChanged = false;
        if (_usesInlineNativeOverlay != useInline)
        {
            _usesInlineNativeOverlay = useInline;
            visualChanged = true;
        }

        if (_usesNativeOverlayHost != useExternalWindow)
        {
            _usesNativeOverlayHost = useExternalWindow;
            visualChanged = true;
        }

        if (visualChanged)
        {
            _visualStateChanged();
        }

#if !ANDROID
        if (_linuxInlineOverlay is not null)
        {
            if (useInline)
            {
                var sink = _nativeOutput as IAwAuiCompositedNativeOverlaySink;
                if (!_linuxInlineOverlay.IsActive)
                {
                    _linuxInlineOverlay.Activate(sink);
                }
                else
                {
                    _linuxInlineOverlay.SetSink(sink);
                    _linuxInlineOverlay.NotifyOverlayContentChanged();
                }
            }
            else if (_linuxInlineOverlay.IsActive)
            {
                _linuxInlineOverlay.Deactivate();
            }
        }
#endif

        if (useExternalWindow)
        {
            if (!_nativeOverlayHost.IsActive)
            {
                _nativeOverlayHost.Activate(_overlayContent);
            }
            else
            {
                _nativeOverlayHost.SetOverlayContent(_overlayContent);
            }
        }
        else if (_nativeOverlayHost.IsActive)
        {
            _nativeOverlayHost.Deactivate();
        }
    }

    private void OnNativeOverlayUnavailable(string reason)
    {
        ApplyOverlayPlacement(false);
        if (_disposed || _effectiveMode != MediaVideoPresentationMode.NativeSurface || !_hasOverlay)
        {
            return;
        }

        _presentationFallbackMode = MediaPresentationFallbackPolicy.Resolve(
            failedNativeSurface: true,
            gpuCompositionAvailable: IsGpuCompositionAvailable());
        _presentationFallbackReason = reason;
        _reconfigureRequested();
    }

    private void OnSoftwareFramePresented(object? sender, EventArgs args)
    {
        if (_effectiveMode != MediaVideoPresentationMode.SoftwareBitmap || _usesNativeSurface)
        {
            if (_usesNativeSurface)
            {
                _nativeOutput?.Clear();
                ApplyOverlayPlacement(false);
                SetUsesNativeSurface(false);
            }

            var diagnostics = _configuredRequestedMode == MediaVideoPresentationMode.SoftwareBitmap
                ? "SoftwareBitmap"
                : $"{_configuredRequestedMode} -> SoftwareBitmap (Decoder delivered software frames)";
            UpdatePresentationState(MediaVideoPresentationMode.SoftwareBitmap, diagnostics);
        }

        _framePresented();
    }

    private void OnGpuFramePresented(object? sender, EventArgs args)
    {
        if (_effectiveMode != MediaVideoPresentationMode.GpuComposition || _usesNativeSurface)
        {
            if (_usesNativeSurface)
            {
                _nativeOutput?.Clear();
                ApplyOverlayPlacement(false);
                SetUsesNativeSurface(false);
            }

            var diagnostics = _configuredRequestedMode switch
            {
                MediaVideoPresentationMode.Automatic => "Automatic -> GpuComposition",
                MediaVideoPresentationMode.GpuComposition => "GpuComposition",
                _ => $"{_configuredRequestedMode} -> GpuComposition"
            };
            UpdatePresentationState(MediaVideoPresentationMode.GpuComposition, diagnostics);
        }

        _framePresented();
    }

    private void OnNativeFramePresented(object? sender, EventArgs args)
    {
        if (_effectiveMode != MediaVideoPresentationMode.NativeSurface || !_usesNativeSurface)
        {
            SetUsesNativeSurface(true);
            var useOverlayWindow = _hasOverlay && CanSupportNativeOverlay(out _);
            ApplyOverlayPlacement(useOverlayWindow);
            UpdatePresentationState(
                MediaVideoPresentationMode.NativeSurface,
                useOverlayWindow ? "NativeSurface (Overlay window active)" : "NativeSurface");
        }

        _framePresented();
    }

    private void OnPlatformPresentationFailed(
        object? sender,
        MediaPresentationFailure failure)
    {
        var failedNativeSurface = ReferenceEquals(sender, _nativeOutput);
        var enrichedFailure = failure with
        {
            FailedMode = failedNativeSurface
                ? MediaVideoPresentationMode.NativeSurface
                : MediaVideoPresentationMode.GpuComposition
        };

        if (enrichedFailure.RequiresSoftwareFallback)
        {
            _presentationFallbackMode = MediaPresentationFallbackPolicy.Resolve(
                failedNativeSurface,
                gpuCompositionAvailable: !failedNativeSurface ? false : IsGpuCompositionAvailable());
            _presentationFallbackReason = failedNativeSurface
                ? $"Runtime NativeSurface failure: {enrichedFailure.Exception.Message}"
                : $"Runtime GpuComposition failure: {enrichedFailure.Exception.Message}";
        }

        _presentationFailed(enrichedFailure);
    }

    private void UpdatePresentationState(
        MediaVideoPresentationMode? mode,
        string diagnostics)
    {
        _effectiveMode = mode;
        _modeChanged(mode);
        _diagnosticsChanged(diagnostics);
    }
}
