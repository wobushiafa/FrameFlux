using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using FrameFlux.Presentation;

namespace FrameFlux.Avalonia;

internal sealed class MediaPresentationCoordinator : IAsyncDisposable
{
    private readonly Action<MediaVideoPresentationMode?> _modeChanged;
    private readonly Action<string> _diagnosticsChanged;
    private readonly Action<MediaPresentationFailure> _presentationFailed;
    private readonly Action _framePresented;
    private readonly Action _nativeOverlayUnavailable;
    private readonly SoftwareBitmapMediaOutput _softwareOutput = new();
    private readonly VideoTransformPanel _videoTransformHost = new();
    private readonly IAvaloniaPlatformMediaOutput? _gpuOutput;
    private readonly Func<IAvaloniaPlatformMediaOutput?>? _nativeOutputFactory;
    private readonly NativeOverlayWindowHost _nativeOverlayHost;
    private IAvaloniaPlatformMediaOutput? _nativeOutput;
    private Control? _overlay;
    private int _videoRotationDegrees;
    private bool _isMirrored;
    private MediaVideoPresentationMode _configuredRequestedMode = MediaVideoPresentationMode.Automatic;
    private MediaVideoPresentationMode? _effectiveMode;
    private MediaVideoPresentationMode? _presentationFallbackMode;
    private string? _presentationFallbackReason;
    private bool _disposed;

    internal MediaPresentationCoordinator(
        Control hostView,
        Action<MediaVideoPresentationMode?> modeChanged,
        Action<string> diagnosticsChanged,
        Action<MediaPresentationFailure> presentationFailed,
        Action framePresented,
        Action nativeOverlayUnavailable)
    {
        _modeChanged = modeChanged;
        _diagnosticsChanged = diagnosticsChanged;
        _presentationFailed = presentationFailed;
        _framePresented = framePresented;
        _nativeOverlayUnavailable = nativeOverlayUnavailable;
        _nativeOverlayHost = new NativeOverlayWindowHost(
            hostView,
            OnNativeOverlayTransparencyUnavailable);
        Surface = new Grid();
        _softwareOutput.FramePresented += OnSoftwareFramePresented;
        _videoTransformHost.Children.Add(_softwareOutput);
        var platformOutputs = AvaloniaPlatformMediaOutputRegistry.TryCreate();
        _gpuOutput = platformOutputs.GpuComposition;
        _nativeOutputFactory = platformOutputs.CreateNativeSurface;
        if (_gpuOutput is not null)
        {
            _gpuOutput.Surface.IsVisible = false;
            _gpuOutput.FramePresented += OnGpuFramePresented;
            _gpuOutput.PresentationFailed += OnPlatformPresentationFailed;
            _videoTransformHost.Children.Add(_gpuOutput.Surface);
        }

        Surface.Children.Add(_videoTransformHost);
    }

    internal Grid Surface { get; }

    internal bool IsNativeOverlaySupported => _nativeOverlayHost.CanHost(out _);

    internal bool HasVideoTransform => _videoRotationDegrees != 0 || _isMirrored;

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
        _videoRotationDegrees = normalized;
        _isMirrored = isMirrored;
        _videoTransformHost.SetTransform(normalized, isMirrored);
        return hadTransform != HasVideoTransform;
    }

    internal IMediaVideoOutput Configure(
        MediaOpenOptions options,
        MediaVideoPresentationMode requestedMode,
        Stretch stretch)
    {
        _configuredRequestedMode = requestedMode;
        var effectiveRequest = _presentationFallbackMode ?? requestedMode;
        var nativeOverlaySupported = _nativeOverlayHost.CanHost(out var nativeOverlayUnavailableReason);
        var plan = MediaPresentationPolicy.Resolve(
            effectiveRequest,
            options,
            gpuCompositionAvailable: _gpuOutput is not null,
            nativeSurfaceAvailable: _nativeOutputFactory is not null,
            hasOverlay: _overlay is not null,
            nativeOverlaySupported: nativeOverlaySupported,
            nativeOverlayUnavailableReason: nativeOverlayUnavailableReason,
            requiresVideoTransform: HasVideoTransform);

        var diagnostics = _presentationFallbackMode is not null && _presentationFallbackReason is not null
            ? $"{requestedMode} -> {plan.EffectiveMode} ({_presentationFallbackReason})"
            : plan.Diagnostics;

        if (plan.IsFallback || _presentationFallbackMode is not null)
        {
            Trace.TraceWarning("FrameFlux Avalonia presentation fallback: {0}", diagnostics);
        }

        if (plan.UsesNativeSurface)
        {
            EnsureNativeOutput();
        }

        SetStretch(stretch);
        if (_gpuOutput is IConfigurableMediaVideoOutput configurableGpuOutput)
        {
            configurableGpuOutput.ConfigureVideoOptions(options.Video);
        }
        if (_nativeOutput is IConfigurableMediaVideoOutput configurableNativeOutput)
        {
            configurableNativeOutput.ConfigureVideoOptions(options.Video);
        }
        if (_gpuOutput is not null)
        {
            _gpuOutput.Surface.IsVisible = plan.UsesGpuComposition;
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.Surface.IsVisible = plan.UsesNativeSurface;
        }

        ApplyOverlayPlacement(useNativeOverlayHost: plan.UsesNativeOverlayHost);

        var primaryOutput = plan.UsesNativeSurface
            ? (IMediaVideoOutput)_nativeOutput!
            : plan.UsesGpuComposition
                ? _gpuOutput!
                : _softwareOutput;
        var output = plan.UsesNativeSurface || plan.UsesGpuComposition
            ? new AdaptiveMediaVideoOutput(primaryOutput, _softwareOutput)
            : primaryOutput;
        _softwareOutput.IsVisible =
            !plan.UsesNativeSurface && !plan.UsesGpuComposition;
        UpdatePresentationState(plan.EffectiveMode, diagnostics);
        return output;
    }

    internal void SetStretch(Stretch stretch)
    {
        _softwareOutput.Stretch = stretch;
        if (_gpuOutput is not null)
        {
            _gpuOutput.Stretch = stretch;
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.Stretch = stretch;
        }
    }

    internal void SetOverlay(Control? overlay)
    {
        if (ReferenceEquals(_overlay, overlay))
        {
            return;
        }

        if (_effectiveMode == MediaVideoPresentationMode.NativeSurface &&
            overlay is not null &&
            _nativeOverlayHost.CanHost(out _))
        {
            if (_overlay is not null && Surface.Children.Remove(_overlay))
            {
                NativeOverlayWindowHost.FlushTopLevelLayout(TopLevel.GetTopLevel(Surface));
            }

            _overlay = overlay;
            _nativeOverlayHost.Activate(_overlay);
            _diagnosticsChanged("NativeSurface (Overlay window active)");
            return;
        }

        if (_nativeOverlayHost.IsActive)
        {
            _nativeOverlayHost.Deactivate();
        }

        if (_overlay is not null && Surface.Children.Remove(_overlay))
        {
            NativeOverlayWindowHost.FlushTopLevelLayout(TopLevel.GetTopLevel(Surface));
        }

        _overlay = overlay;
        if (_effectiveMode == MediaVideoPresentationMode.NativeSurface && _overlay is null)
        {
            _diagnosticsChanged("NativeSurface");
            return;
        }

        if (_overlay is not null)
        {
            Surface.Children.Add(_overlay);
        }
    }

    internal void OnAttachedToVisualTree() => _nativeOverlayHost.OnAttachedToVisualTree();

    internal void OnDetachedFromVisualTree() => _nativeOverlayHost.OnDetachedFromVisualTree();

    internal void ClearSoftwareFallback()
    {
        _presentationFallbackMode = null;
        _presentationFallbackReason = null;
    }

    internal void Reset()
    {
        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _softwareOutput.Clear();
        _gpuOutput?.Clear();
        if (_gpuOutput is not null)
        {
            _gpuOutput.Surface.IsVisible = false;
        }

        _nativeOutput?.Clear();
        if (_nativeOutput is not null)
        {
            _nativeOutput.Surface.IsVisible = false;
        }

        _softwareOutput.IsVisible = true;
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
        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _nativeOverlayHost.Dispose();
        _softwareOutput.FramePresented -= OnSoftwareFramePresented;
        _softwareOutput.Dispose();
        if (_gpuOutput is not null)
        {
            _gpuOutput.FramePresented -= OnGpuFramePresented;
            _gpuOutput.PresentationFailed -= OnPlatformPresentationFailed;
            await _gpuOutput.DisposeAsync();
        }

        if (_nativeOutput is not null)
        {
            _nativeOutput.FramePresented -= OnNativeFramePresented;
            _nativeOutput.PresentationFailed -= OnPlatformPresentationFailed;
            await _nativeOutput.DisposeAsync();
        }
    }

    private void ApplyOverlayPlacement(bool useNativeOverlayHost)
    {
        if (useNativeOverlayHost && _overlay is not null)
        {
            if (Surface.Children.Remove(_overlay))
            {
                NativeOverlayWindowHost.FlushTopLevelLayout(TopLevel.GetTopLevel(Surface));
            }

            _nativeOverlayHost.Activate(_overlay);
            return;
        }

        if (_nativeOverlayHost.IsActive)
        {
            _nativeOverlayHost.Deactivate();
        }

        if (_overlay is not null && !Surface.Children.Contains(_overlay))
        {
            Surface.Children.Add(_overlay);
        }
    }

    private void EnsureNativeOutput()
    {
        if (_nativeOutput is not null)
        {
            return;
        }

        var nativeOutput = _nativeOutputFactory?.Invoke() ??
            throw new PlatformNotSupportedException(
                "The active Avalonia renderer cannot create a native media surface.");
        nativeOutput.Surface.IsVisible = false;
        nativeOutput.FramePresented += OnNativeFramePresented;
        nativeOutput.PresentationFailed += OnPlatformPresentationFailed;
        var overlayIndex = _overlay is not null ? Surface.Children.IndexOf(_overlay) : -1;
        if (overlayIndex >= 0)
        {
            Surface.Children.Insert(overlayIndex, nativeOutput.Surface);
        }
        else
        {
            Surface.Children.Add(nativeOutput.Surface);
        }

        _nativeOutput = nativeOutput;
    }

    private void OnSoftwareFramePresented(object? sender, EventArgs args)
    {
        if (!_softwareOutput.IsVisible ||
            _gpuOutput?.Surface.IsVisible == true ||
            _nativeOutput?.Surface.IsVisible == true)
        {
            ApplyOverlayPlacement(useNativeOverlayHost: false);
            if (_gpuOutput?.Surface.IsVisible == true)
            {
                _gpuOutput.Clear();
                _gpuOutput.Surface.IsVisible = false;
            }

            if (_nativeOutput is not null)
            {
                _nativeOutput.Surface.IsVisible = false;
            }

            _softwareOutput.IsVisible = true;
            var diagnostics = _configuredRequestedMode == MediaVideoPresentationMode.SoftwareBitmap
                ? "SoftwareBitmap"
                : $"{_configuredRequestedMode} -> SoftwareBitmap (Decoder delivered software frames)";
            UpdatePresentationState(MediaVideoPresentationMode.SoftwareBitmap, diagnostics);
        }

        _framePresented();
    }

    private void OnGpuFramePresented(object? sender, EventArgs args)
    {
        if (_gpuOutput?.Surface.IsVisible != true ||
            _softwareOutput.IsVisible ||
            _nativeOutput?.Surface.IsVisible == true)
        {
            ApplyOverlayPlacement(useNativeOverlayHost: false);
            if (_nativeOutput is not null)
            {
                _nativeOutput.Surface.IsVisible = false;
            }

            _softwareOutput.IsVisible = false;
            if (_gpuOutput is not null)
            {
                _gpuOutput.Surface.IsVisible = true;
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
        if (_nativeOutput?.Surface.IsVisible != true ||
            _softwareOutput.IsVisible ||
            _gpuOutput?.Surface.IsVisible == true)
        {
            if (_gpuOutput is not null)
            {
                _gpuOutput.Surface.IsVisible = false;
            }

            _softwareOutput.IsVisible = false;
            if (_nativeOutput is not null)
            {
                _nativeOutput.Surface.IsVisible = true;
            }

            var useOverlayWindow = _overlay is not null && _nativeOverlayHost.CanHost(out _);
            ApplyOverlayPlacement(useNativeOverlayHost: useOverlayWindow);
            UpdatePresentationState(
                MediaVideoPresentationMode.NativeSurface,
                useOverlayWindow ? "NativeSurface (Overlay window active)" : "NativeSurface");
        }

        _framePresented();
    }

    private void OnNativeOverlayTransparencyUnavailable(string reason)
    {
        if (_disposed)
        {
            return;
        }

        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _nativeOverlayUnavailable();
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
                _gpuOutput is not null);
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
