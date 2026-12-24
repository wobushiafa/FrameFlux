using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FrameFlux.Presentation;

namespace FrameFlux.Wpf;

internal sealed class MediaPresentationCoordinator : IDisposable
{
    private readonly Grid _ownerGrid;
    private readonly Grid _videoSurfaceHost;
    private readonly Action<MediaVideoPresentationMode?> _modeChanged;
    private readonly Action<string> _diagnosticsChanged;
    private readonly Action<MediaPresentationFailure> _presentationFailed;
    private readonly Action _framePresented;
    private readonly Action _nativeOverlayUnavailable;
    private readonly SoftwareBitmapMediaOutput _softwareOutput = new();
    private readonly D3D11ImageMediaOutput _compositedOutput = new();
    private readonly Grid _videoTransformHost = new()
    {
        ClipToBounds = true,
        IsHitTestVisible = false
    };
    private readonly D3D11SwapChainPresenter _nativePresenter = new();
    private readonly NativeOverlayWindowHost _nativeOverlayHost;
    private readonly List<UIElement> _hostedOverlayChildren = [];
    private UIElement? _overlayPropertyElement;
    private int _videoRotationDegrees;
    private bool _isMirrored;
    private MediaVideoPresentationMode _configuredRequestedMode = MediaVideoPresentationMode.Automatic;
    private MediaVideoPresentationMode? _effectiveMode;
    private MediaVideoPresentationMode? _presentationFallbackMode;
    private string? _presentationFallbackReason;
    private bool _isReparentingOverlays;
    private bool _disposed;

    internal MediaPresentationCoordinator(
        Grid ownerGrid,
        Grid videoSurfaceHost,
        Action<MediaVideoPresentationMode?> modeChanged,
        Action<string> diagnosticsChanged,
        Action<MediaPresentationFailure> presentationFailed,
        Action framePresented,
        Action nativeOverlayUnavailable)
    {
        _ownerGrid = ownerGrid;
        _videoSurfaceHost = videoSurfaceHost;
        _modeChanged = modeChanged;
        _diagnosticsChanged = diagnosticsChanged;
        _presentationFailed = presentationFailed;
        _framePresented = framePresented;
        _nativeOverlayUnavailable = nativeOverlayUnavailable;
        _nativeOverlayHost = new NativeOverlayWindowHost(
            ownerGrid,
            OnNativeOverlayUnavailable);
        _softwareOutput.FramePresented += OnSoftwareFramePresented;
        _videoTransformHost.Children.Add(_softwareOutput);
        _compositedOutput.Visibility = Visibility.Collapsed;
        _compositedOutput.FramePresented += OnCompositedFramePresented;
        _compositedOutput.PresentationFailed += OnCompositedPresentationFailed;
        _videoTransformHost.Children.Add(_compositedOutput);
        _videoSurfaceHost.Children.Add(_videoTransformHost);
        _nativePresenter.Visibility = Visibility.Collapsed;
        _nativePresenter.FramePresented += OnNativeFramePresented;
        _nativePresenter.PresentationFailed += OnNativePresentationFailed;
        _videoSurfaceHost.Children.Add(_nativePresenter);
    }

    internal bool IsReparentingOverlays => _isReparentingOverlays;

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

        if (normalized == 0 && !isMirrored)
        {
            _videoTransformHost.LayoutTransform = Transform.Identity;
        }
        else
        {
            var group = new TransformGroup();
            if (isMirrored)
            {
                group.Children.Add(new ScaleTransform(-1d, 1d));
            }

            if (normalized != 0)
            {
                group.Children.Add(new RotateTransform(normalized));
            }

            group.Freeze();
            _videoTransformHost.LayoutTransform = group;
        }

        return hadTransform != HasVideoTransform;
    }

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
            nativeOverlayUnavailableReason: nativeOverlayUnavailableReason,
            requiresVideoTransform: HasVideoTransform);

        var diagnostics = _presentationFallbackMode is not null && _presentationFallbackReason is not null
            ? $"{requestedMode} -> {plan.EffectiveMode} ({_presentationFallbackReason})"
            : plan.Diagnostics;

        if (plan.IsFallback || _presentationFallbackMode is not null)
        {
            Trace.TraceWarning("FrameFlux WPF presentation fallback: {0}", diagnostics);
        }

        SetStretch(stretch);
        _compositedOutput.ConfigureVideoOptions(options.Video);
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

    internal void SetOverlay(UIElement? overlay)
    {
        if (ReferenceEquals(_overlayPropertyElement, overlay))
        {
            return;
        }

        var previous = _overlayPropertyElement;
        if (previous is not null)
        {
            RemoveOverlayPropertyElement(previous);
        }

        _overlayPropertyElement = overlay;
        if (_effectiveMode == MediaVideoPresentationMode.NativeSurface)
        {
            if (overlay is not null && _nativeOverlayHost.CanHost(out _))
            {
                if (!_hostedOverlayChildren.Contains(overlay))
                {
                    _hostedOverlayChildren.Add(overlay);
                }

                if (_nativeOverlayHost.IsActive)
                {
                    _nativeOverlayHost.AddOverlay(overlay);
                }
                else
                {
                    _nativeOverlayHost.Activate(_hostedOverlayChildren);
                }

                _diagnosticsChanged("NativeSurface (Overlay window active)");
                return;
            }

            if (!HasOverlayChildren())
            {
                RestoreHostedOverlaysToOwner();
                _diagnosticsChanged("NativeSurface");
                return;
            }
        }

        if (overlay is not null && !_videoSurfaceHost.Children.Contains(overlay))
        {
            _videoSurfaceHost.Children.Add(overlay);
        }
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
            RestoreHostedOverlaysToOwner();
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
        RestoreHostedOverlaysToOwner();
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
        _overlayPropertyElement is not null ||
        _hostedOverlayChildren.Count > 0 ||
        _ownerGrid.Children.Count > 0;

    private List<UIElement> GetInlineOverlayChildren()
    {
        var result = new List<UIElement>();
        if (_overlayPropertyElement is not null &&
            _videoSurfaceHost.Children.Contains(_overlayPropertyElement))
        {
            result.Add(_overlayPropertyElement);
        }

        foreach (UIElement child in _ownerGrid.Children)
        {
            if (!result.Contains(child))
            {
                result.Add(child);
            }
        }

        return result;
    }

    private void RemoveOverlayPropertyElement(UIElement previous)
    {
        _videoSurfaceHost.Children.Remove(previous);
        if (_hostedOverlayChildren.Remove(previous) && _nativeOverlayHost.IsActive)
        {
            _nativeOverlayHost.RemoveOverlay(previous);
        }
    }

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

        RestoreHostedOverlaysToOwner();
    }

    private void MoveInlineOverlaysToHost(List<UIElement> inlineOverlays)
    {
        _isReparentingOverlays = true;
        try
        {
            foreach (var child in inlineOverlays)
            {
                if (ReferenceEquals(child, _overlayPropertyElement))
                {
                    _videoSurfaceHost.Children.Remove(child);
                }
                else
                {
                    _ownerGrid.Children.Remove(child);
                }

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

    private void RestoreHostedOverlaysToOwner()
    {
        if (!_nativeOverlayHost.IsActive && _hostedOverlayChildren.Count == 0)
        {
            return;
        }

        _isReparentingOverlays = true;
        try
        {
            _nativeOverlayHost.Deactivate(RestoreSingleOverlayChild);
            foreach (var child in _hostedOverlayChildren)
            {
                RestoreSingleOverlayChild(child);
            }

            _hostedOverlayChildren.Clear();
        }
        finally
        {
            _isReparentingOverlays = false;
        }
    }

    private void RestoreSingleOverlayChild(UIElement child)
    {
        if (ReferenceEquals(child, _overlayPropertyElement))
        {
            if (!_videoSurfaceHost.Children.Contains(child))
            {
                _videoSurfaceHost.Children.Add(child);
            }

            return;
        }

        if (!_ownerGrid.Children.Contains(child))
        {
            _ownerGrid.Children.Add(child);
        }
    }

    private void OnSoftwareFramePresented(object? sender, EventArgs args)
    {
        if (_softwareOutput.Visibility != Visibility.Visible ||
            _compositedOutput.Visibility != Visibility.Collapsed ||
            _nativePresenter.Visibility != Visibility.Collapsed)
        {
            ApplyOverlayPlacement(useNativeOverlayHost: false);
            _compositedOutput.Visibility = Visibility.Collapsed;
            _nativePresenter.Visibility = Visibility.Collapsed;
            _softwareOutput.Visibility = Visibility.Visible;
            var diagnostics = _configuredRequestedMode == MediaVideoPresentationMode.SoftwareBitmap
                ? "SoftwareBitmap"
                : $"{_configuredRequestedMode} -> SoftwareBitmap (Decoder delivered software frames)";
            UpdatePresentationState(MediaVideoPresentationMode.SoftwareBitmap, diagnostics);
        }

        _framePresented();
    }

    private void OnCompositedFramePresented(object? sender, EventArgs args)
    {
        if (_compositedOutput.Visibility != Visibility.Visible ||
            _softwareOutput.Visibility != Visibility.Collapsed ||
            _nativePresenter.Visibility != Visibility.Collapsed)
        {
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

        _framePresented();
    }

    private void OnNativeFramePresented(object? sender, EventArgs args)
    {
        if (_nativePresenter.Visibility != Visibility.Visible ||
            _softwareOutput.Visibility != Visibility.Collapsed ||
            _compositedOutput.Visibility != Visibility.Collapsed)
        {
            _compositedOutput.Visibility = Visibility.Collapsed;
            _softwareOutput.Visibility = Visibility.Collapsed;
            _nativePresenter.Visibility = Visibility.Visible;
            var useOverlayWindow = HasOverlayChildren() && _nativeOverlayHost.CanHost(out _);
            ApplyOverlayPlacement(useNativeOverlayHost: useOverlayWindow);
            UpdatePresentationState(
                MediaVideoPresentationMode.NativeSurface,
                useOverlayWindow ? "NativeSurface (Overlay window active)" : "NativeSurface");
        }

        _framePresented();
    }

    private void OnNativeOverlayUnavailable(string reason)
    {
        if (_disposed)
        {
            return;
        }

        RestoreHostedOverlaysToOwner();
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
                gpuCompositionAvailable: OperatingSystem.IsWindows());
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
