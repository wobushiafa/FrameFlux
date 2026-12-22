using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FrameFlux.Presentation;

namespace FrameFlux.Wpf;

internal sealed class MediaPresentationCoordinator : IDisposable
{
    private readonly Grid _surface;
    private readonly Action<MediaVideoPresentationMode?> _modeChanged;
    private readonly Action<string> _diagnosticsChanged;
    private readonly Action<MediaPresentationFailure> _presentationFailed;
    private readonly Action _framePresented;
    private readonly Action _nativeOverlayUnavailable;
    private readonly SoftwareBitmapMediaOutput _softwareOutput = new();
    private readonly D3D11ImageMediaOutput _compositedOutput = new();
    private readonly D3D11SwapChainPresenter _nativePresenter = new();
    private readonly NativeOverlayWindowHost _nativeOverlayHost;
    private readonly List<UIElement> _hostedOverlayChildren = [];
    private MediaVideoPresentationMode _configuredRequestedMode = MediaVideoPresentationMode.Automatic;
    private MediaVideoPresentationMode? _effectiveMode;
    private MediaVideoPresentationMode? _presentationFallbackMode;
    private string? _presentationFallbackReason;
    private bool _isReparentingOverlays;
    private bool _disposed;

    internal MediaPresentationCoordinator(
        Grid surface,
        Action<MediaVideoPresentationMode?> modeChanged,
        Action<string> diagnosticsChanged,
        Action<MediaPresentationFailure> presentationFailed,
        Action framePresented,
        Action nativeOverlayUnavailable)
    {
        _surface = surface;
        _modeChanged = modeChanged;
        _diagnosticsChanged = diagnosticsChanged;
        _presentationFailed = presentationFailed;
        _framePresented = framePresented;
        _nativeOverlayUnavailable = nativeOverlayUnavailable;
        _nativeOverlayHost = new NativeOverlayWindowHost(
            surface,
            OnNativeOverlayUnavailable);
        _softwareOutput.FramePresented += OnSoftwareFramePresented;
        _surface.Children.Add(_softwareOutput);
        _compositedOutput.Visibility = Visibility.Collapsed;
        _compositedOutput.FramePresented += OnCompositedFramePresented;
        _compositedOutput.PresentationFailed += OnCompositedPresentationFailed;
        _surface.Children.Add(_compositedOutput);
        _nativePresenter.Visibility = Visibility.Collapsed;
        _nativePresenter.FramePresented += OnNativeFramePresented;
        _nativePresenter.PresentationFailed += OnNativePresentationFailed;
        _surface.Children.Add(_nativePresenter);
    }

    internal bool IsReparentingOverlays => _isReparentingOverlays;

    internal bool IsNativeOverlaySupported => _nativeOverlayHost.CanHost(out _);

    internal IMediaVideoOutput Configure(
        MediaOpenOptions options,
        MediaVideoPresentationMode requestedMode,
        Stretch stretch)
    {
        _configuredRequestedMode = requestedMode;
        var effectiveRequest = _presentationFallbackMode ?? requestedMode;
        var isWindows = OperatingSystem.IsWindows();
        var nativeOverlaySupported = _nativeOverlayHost.CanHost(out var nativeOverlayUnavailableReason);
        var plan = MediaPresentationPolicy.Resolve(
            effectiveRequest,
            options,
            gpuCompositionAvailable: isWindows,
            nativeSurfaceAvailable: isWindows,
            hasOverlay: HasOverlayChildren(),
            nativeOverlaySupported: nativeOverlaySupported,
            nativeOverlayUnavailableReason: nativeOverlayUnavailableReason);

        var diagnostics = _presentationFallbackMode is not null && _presentationFallbackReason is not null
            ? $"{requestedMode} -> {plan.EffectiveMode} ({_presentationFallbackReason})"
            : plan.Diagnostics;

        if (plan.IsFallback || _presentationFallbackMode is not null)
        {
            Trace.TraceWarning("FrameFlux WPF presentation fallback: {0}", diagnostics);
        }

        SetStretch(stretch);
        _nativePresenter.Visibility =
            plan.UsesNativeSurface ? Visibility.Visible : Visibility.Collapsed;
        _compositedOutput.Visibility =
            plan.UsesGpuComposition ? Visibility.Visible : Visibility.Collapsed;
        _softwareOutput.Visibility =
            plan.UsesNativeSurface || plan.UsesGpuComposition
                ? Visibility.Collapsed
                : Visibility.Visible;
        ApplyOverlayPlacement(useNativeOverlayHost: plan.UsesNativeOverlayHost);
        UpdatePresentationState(plan.EffectiveMode, diagnostics);

        if (plan.UsesNativeSurface)
        {
            return new AdaptiveMediaVideoOutput(_nativePresenter, _softwareOutput);
        }

        return plan.UsesGpuComposition
            ? new AdaptiveMediaVideoOutput(_compositedOutput, _softwareOutput)
            : _softwareOutput;
    }

    internal void SetStretch(Stretch stretch)
    {
        _softwareOutput.Stretch = stretch;
        _compositedOutput.Stretch = stretch;
        _nativePresenter.SetStretch(stretch);
    }

    internal void SyncOverlayChildren()
    {
        if (_disposed || _effectiveMode != MediaVideoPresentationMode.NativeSurface)
        {
            return;
        }

        var inlineOverlays = GetInlineOverlayChildren();
        if (inlineOverlays.Count > 0 && _nativeOverlayHost.CanHost(out _))
        {
            MoveInlineOverlaysToHost(inlineOverlays);
            _diagnosticsChanged("NativeSurface (Overlay window active)");
        }
        else if (!HasOverlayChildren() && _nativeOverlayHost.IsActive)
        {
            RestoreHostedOverlaysToSurface();
            _diagnosticsChanged("NativeSurface");
        }
    }

    internal void OnLoaded() => _nativeOverlayHost.OnLoaded();

    internal void OnUnloaded() => _nativeOverlayHost.OnUnloaded();

    internal void ClearSoftwareFallback()
    {
        _presentationFallbackMode = null;
        _presentationFallbackReason = null;
    }

    internal void Reset()
    {
        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _softwareOutput.Clear();
        _compositedOutput.Clear();
        _compositedOutput.Visibility = Visibility.Collapsed;
        _nativePresenter.Clear();
        _nativePresenter.Visibility = Visibility.Collapsed;
        _softwareOutput.Visibility = Visibility.Visible;
        UpdatePresentationState(null, MediaPresentationPolicy.DefaultDiagnostics);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RestoreHostedOverlaysToSurface();
        _nativeOverlayHost.Dispose();
        _softwareOutput.FramePresented -= OnSoftwareFramePresented;
        _compositedOutput.FramePresented -= OnCompositedFramePresented;
        _compositedOutput.PresentationFailed -= OnCompositedPresentationFailed;
        _nativePresenter.FramePresented -= OnNativeFramePresented;
        _nativePresenter.PresentationFailed -= OnNativePresentationFailed;
        _softwareOutput.Dispose();
        _compositedOutput.Dispose();
        _nativePresenter.Dispose();
    }

    internal bool HasOverlayChildren() =>
        _hostedOverlayChildren.Count > 0 ||
        _surface.Children.Cast<UIElement>().Any(IsUserOverlayChild);

    private bool IsUserOverlayChild(UIElement child) =>
        !ReferenceEquals(child, _softwareOutput) &&
        !ReferenceEquals(child, _compositedOutput) &&
        !ReferenceEquals(child, _nativePresenter);

    private List<UIElement> GetInlineOverlayChildren() =>
        _surface.Children.Cast<UIElement>().Where(IsUserOverlayChild).ToList();

    private void ApplyOverlayPlacement(bool useNativeOverlayHost)
    {
        if (useNativeOverlayHost && HasOverlayChildren())
        {
            var inlineOverlays = GetInlineOverlayChildren();
            if (inlineOverlays.Count > 0)
            {
                MoveInlineOverlaysToHost(inlineOverlays);
            }
            else if (_hostedOverlayChildren.Count > 0 && !_nativeOverlayHost.IsActive)
            {
                _nativeOverlayHost.Activate(_hostedOverlayChildren);
            }

            return;
        }

        RestoreHostedOverlaysToSurface();
    }

    private void MoveInlineOverlaysToHost(List<UIElement> inlineOverlays)
    {
        _isReparentingOverlays = true;
        try
        {
            foreach (var child in inlineOverlays)
            {
                _surface.Children.Remove(child);
                if (!_hostedOverlayChildren.Contains(child))
                {
                    _hostedOverlayChildren.Add(child);
                }
            }
        }
        finally
        {
            _isReparentingOverlays = false;
        }

        if (_nativeOverlayHost.IsActive)
        {
            foreach (var child in inlineOverlays)
            {
                _nativeOverlayHost.AddOverlay(child);
            }
        }
        else
        {
            _nativeOverlayHost.Activate(_hostedOverlayChildren);
        }
    }

    private void RestoreHostedOverlaysToSurface()
    {
        if (!_nativeOverlayHost.IsActive && _hostedOverlayChildren.Count == 0)
        {
            return;
        }

        _isReparentingOverlays = true;
        try
        {
            _nativeOverlayHost.Deactivate(child =>
            {
                if (!_surface.Children.Contains(child))
                {
                    _surface.Children.Add(child);
                }
            });
            foreach (var child in _hostedOverlayChildren)
            {
                if (!_surface.Children.Contains(child))
                {
                    _surface.Children.Add(child);
                }
            }
            _hostedOverlayChildren.Clear();
        }
        finally
        {
            _isReparentingOverlays = false;
        }
    }

    private void OnSoftwareFramePresented(object? sender, EventArgs args)
    {
        _framePresented();
        if (_softwareOutput.Visibility == Visibility.Visible &&
            _compositedOutput.Visibility == Visibility.Collapsed &&
            _nativePresenter.Visibility == Visibility.Collapsed)
        {
            return;
        }

        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _compositedOutput.Visibility = Visibility.Collapsed;
        _nativePresenter.Visibility = Visibility.Collapsed;
        _softwareOutput.Visibility = Visibility.Visible;
        var diagnostics = _configuredRequestedMode == MediaVideoPresentationMode.SoftwareBitmap
            ? "SoftwareBitmap"
            : $"{_configuredRequestedMode} -> SoftwareBitmap (Decoder delivered software frames)";
        UpdatePresentationState(MediaVideoPresentationMode.SoftwareBitmap, diagnostics);
    }

    private void OnCompositedFramePresented(object? sender, EventArgs args)
    {
        _framePresented();
        if (_compositedOutput.Visibility == Visibility.Visible &&
            _softwareOutput.Visibility == Visibility.Collapsed &&
            _nativePresenter.Visibility == Visibility.Collapsed)
        {
            return;
        }

        ApplyOverlayPlacement(useNativeOverlayHost: false);
        _nativePresenter.Visibility = Visibility.Collapsed;
        _softwareOutput.Visibility = Visibility.Collapsed;
        _compositedOutput.Visibility = Visibility.Visible;
        var diagnostics = _configuredRequestedMode switch
        {
            MediaVideoPresentationMode.Automatic => "Automatic -> GpuComposition",
            MediaVideoPresentationMode.GpuComposition => "GpuComposition",
            _ => $"{_configuredRequestedMode} -> GpuComposition"
        };
        UpdatePresentationState(MediaVideoPresentationMode.GpuComposition, diagnostics);
    }

    private void OnNativeFramePresented(object? sender, EventArgs args)
    {
        _framePresented();
        if (_nativePresenter.Visibility == Visibility.Visible &&
            _softwareOutput.Visibility == Visibility.Collapsed &&
            _compositedOutput.Visibility == Visibility.Collapsed)
        {
            return;
        }

        _compositedOutput.Visibility = Visibility.Collapsed;
        _softwareOutput.Visibility = Visibility.Collapsed;
        _nativePresenter.Visibility = Visibility.Visible;
        var useOverlayWindow = HasOverlayChildren() && _nativeOverlayHost.CanHost(out _);
        ApplyOverlayPlacement(useNativeOverlayHost: useOverlayWindow);
        UpdatePresentationState(
            MediaVideoPresentationMode.NativeSurface,
            useOverlayWindow ? "NativeSurface (Overlay window active)" : "NativeSurface");
    }

    private void OnNativeOverlayUnavailable(string reason)
    {
        if (_disposed)
        {
            return;
        }

        RestoreHostedOverlaysToSurface();
        _nativeOverlayUnavailable();
    }

    private void OnCompositedPresentationFailed(
        object? sender,
        MediaPresentationFailure failure) =>
        ReportPresentationFailure(failedNativeSurface: false, failure);

    private void OnNativePresentationFailed(
        object? sender,
        MediaPresentationFailure failure) =>
        ReportPresentationFailure(failedNativeSurface: true, failure);

    private void ReportPresentationFailure(
        bool failedNativeSurface,
        MediaPresentationFailure failure)
    {
        if (failure.RequiresSoftwareFallback)
        {
            _presentationFallbackMode = MediaPresentationFallbackPolicy.Resolve(
                failedNativeSurface,
                gpuCompositionAvailable: OperatingSystem.IsWindows());
            _presentationFallbackReason = failedNativeSurface
                ? $"Runtime NativeSurface failure: {failure.Exception.Message}"
                : $"Runtime GpuComposition failure: {failure.Exception.Message}";
        }

        _presentationFailed(failure);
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
