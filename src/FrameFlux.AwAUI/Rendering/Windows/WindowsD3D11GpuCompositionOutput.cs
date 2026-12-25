using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;
using FrameFlux.Rendering.Windows;

namespace FrameFlux.AwAUI.Rendering.Windows;

/// <summary>
/// Windows zero-copy GPU composition output for AwAUI.
/// Renders decoded D3D11 video textures (NV12 / P010 / BGRA) via
/// <see cref="WindowsD3D11CompositionTexture"/> (zero-VEBOX 3D Pixel Shader primary path with
/// shared <c>ID3D11VideoProcessor</c> fallback) into a shared BGRA8 texture, then imports the
/// DXGI shared handle directly into AwAUI's <see cref="GpuInteropFeature"/> with zero CPU readback.
/// </summary>
internal sealed class WindowsD3D11GpuCompositionOutput :
    IAwAuiGpuCompositionMediaOutput,
    IConfigurableMediaVideoOutput
{
    private readonly LatestMediaFrameSlot _frameSlot = new();
    private readonly MediaPresentationFailureTracker _failureTracker = new();
    private readonly MediaCompositionOutputSizePolicy _sizePolicy = new();
    private readonly object _stateSync = new();
    private readonly Action _presentLatestFrame;

    private WindowsD3D11CompositionTexture? _compositionTexture;
    private WindowsD3D11CompositionSynchronization _synchronization = WindowsD3D11CompositionSynchronization.KeyedMutexSameKey;
    private MediaVideoOptions _videoOptions = new();
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;

    private GpuSurface? _surface;
    private GpuInteropFeature? _interop;
    private IDispatcher? _dispatcher;
    private PixelSize _viewportPixelSize;

    private ImportedGpuTexture? _importedTexture;
    private long _importedGeneration;
    private bool _needsReimport;
    private bool _presentationNotified;
    private bool _disposed;

    internal WindowsD3D11GpuCompositionOutput()
    {
        _presentLatestFrame = PresentLatestFrame;
    }

    public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.D3D11Texture;

    public MediaVideoStretch Stretch
    {
        get => _stretch;
        set => _stretch = value;
    }

    public event EventHandler? FramePresented;

    public event Action<object?, MediaPresentationFailure>? PresentationFailed;

    public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
        storageKind == MediaFrameStorageKind.D3D11Texture;

    public void ConfigureVideoOptions(MediaVideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_stateSync)
        {
            _videoOptions = options;
            if (_compositionTexture is not null)
            {
                _compositionTexture.ShareStagingTexture =
                    options.HardwareMemoryProfile != MediaHardwareMemoryProfile.HighQuality;
            }
        }
    }

    public bool IsSupported(GpuInteropFeature? interop)
    {
        if (!OperatingSystem.IsWindows() || interop is null || !interop.IsAvailable)
        {
            return false;
        }

        var handles = interop.SupportedHandleKinds;
        for (var i = 0; i < handles.Count; i++)
        {
            if (handles[i] == ExternalGpuHandleKind.DxgiGlobalHandle)
            {
                return true;
            }
        }

        return false;
    }

    public void AttachGpuViewport(
        GpuViewportElement element,
        GpuSurface surface,
        GpuInteropFeature? interop,
        PixelSize pixelSize,
        IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(surface);
        bool hasPending;
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            if (!ReferenceEquals(_interop, interop))
            {
                DisposeImportedTextureLocked();
                _compositionTexture?.Dispose();
                _compositionTexture = null;
            }

            _surface = surface;
            _interop = interop;
            _dispatcher = dispatcher;
            _viewportPixelSize = pixelSize;
            _synchronization = SupportsKeyedMutex(interop)
                ? WindowsD3D11CompositionSynchronization.KeyedMutexSameKey
                : WindowsD3D11CompositionSynchronization.Shared;
            hasPending = _frameSlot.HasPendingFrame;
        }

        if (hasPending)
        {
            SchedulePresentation();
        }
    }

    public void UpdateViewportSize(PixelSize pixelSize)
    {
        lock (_stateSync)
        {
            _viewportPixelSize = pixelSize;
        }
    }

    public void OnResourcesInvalidated()
    {
        lock (_stateSync)
        {
            _needsReimport = true;
            DisposeImportedTextureLocked();
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }
    }

    public void OnContextLost()
    {
        lock (_stateSync)
        {
            DisposeImportedTextureLocked();
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }
        }

        var exception = new GpuInteropException("AwAUI Direct3D 11 GPU interop context was lost.");
        PresentationFailed?.Invoke(
            this,
            new MediaPresentationFailure(exception, ConsecutiveFailureCount: 1, RequiresSoftwareFallback: true)
            {
                FailedMode = MediaVideoPresentationMode.GpuComposition
            });
    }

    public void DetachGpuViewport()
    {
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTextureLocked();
            _surface = null;
            _interop = null;
            _dispatcher = null;
        }
    }

    public bool TryPresent(IMediaFrameLease frame)
    {
        if (_disposed ||
            _failureTracker.IsExhausted ||
            !frame.TryGetD3D11Texture(out _))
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
        _sizePolicy.Reset();
        _presentationNotified = false;
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTextureLocked();
            _compositionTexture?.Reset();
        }
    }

    public ValueTask ReleaseResourcesAsync()
    {
        Clear();
        lock (_stateSync)
        {
            _compositionTexture?.Dispose();
            _compositionTexture = null;
        }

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
        lock (_stateSync)
        {
            if (_surface is { IsDisposed: false })
            {
                _surface.Clear();
            }

            DisposeImportedTextureLocked();
            _compositionTexture?.Dispose();
            _compositionTexture = null;
            _surface = null;
            _interop = null;
            _dispatcher = null;
        }

        return ValueTask.CompletedTask;
    }

    private void SchedulePresentation()
    {
        IDispatcher? dispatcher;
        lock (_stateSync)
        {
            if (_disposed || _surface is null || _interop is null)
            {
                return;
            }

            dispatcher = _dispatcher;
        }

        try
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                _presentLatestFrame();
            }
            else
            {
                dispatcher.Post(_presentLatestFrame);
            }
        }
        catch
        {
            _frameSlot.Clear();
        }
    }

    private void PresentLatestFrame()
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
            if (_disposed || !frame.TryGetD3D11Texture(out var source))
            {
                return;
            }

            GpuSurface? surface;
            GpuInteropFeature? interop;
            PixelSize viewportSize;
            MediaVideoOptions options;
            WindowsD3D11CompositionSynchronization syncMode;
            WindowsD3D11CompositionTexture compositionTexture;

            lock (_stateSync)
            {
                surface = _surface;
                interop = _interop;
                viewportSize = _viewportPixelSize;
                options = _videoOptions;
                syncMode = _synchronization;
                if (surface is null || surface.IsDisposed || interop is null || !interop.IsAvailable)
                {
                    return;
                }

                compositionTexture = _compositionTexture ??= new WindowsD3D11CompositionTexture(
                    syncMode,
                    shareStagingTexture: options.HardwareMemoryProfile != MediaHardwareMemoryProfile.HighQuality);
            }

            var (outputWidth, outputHeight) = _sizePolicy.Resolve(
                frame.Width,
                frame.Height,
                viewportSize.Width,
                viewportSize.Height,
                _stretch.ToCompositionStretchKind(),
                options.ResolveCompositionScalingMode(),
                options.MaximumWidth,
                options.MaximumHeight);

            if (compositionTexture.RequiresReset(frame.Width, frame.Height, outputWidth, outputHeight, source))
            {
                lock (_stateSync)
                {
                    if (surface is { IsDisposed: false })
                    {
                        surface.Clear();
                    }

                    DisposeImportedTextureLocked();
                }

                compositionTexture.Reset();
            }

            if (!compositionTexture.TryPresent(
                    frame.Width,
                    frame.Height,
                    outputWidth,
                    outputHeight,
                    source,
                    out var output))
            {
                return;
            }

            ImportedGpuTexture imported;
            lock (_stateSync)
            {
                if (_disposed || surface.IsDisposed || !interop.IsAvailable)
                {
                    return;
                }

                if (_importedTexture is null ||
                    !_importedTexture.IsValid ||
                    _needsReimport ||
                    _importedGeneration != output.Generation)
                {
                    surface.Clear();
                    DisposeImportedTextureLocked();
                    _importedTexture = interop.ImportTexture(new ExternalGpuTextureDesc
                    {
                        HandleKind = ExternalGpuHandleKind.DxgiGlobalHandle,
                        Handle = output.SharedHandle,
                        Width = output.Width,
                        Height = output.Height,
                        Format = ExternalGpuPixelFormat.Bgra8Unorm,
                        TopLeftOrigin = true,
                        IsPremultiplied = true,
                        OwnsHandle = false
                    });
                    _importedGeneration = output.Generation;
                    _needsReimport = false;
                }

                imported = _importedTexture;
            }

            var frameSync = syncMode == WindowsD3D11CompositionSynchronization.KeyedMutexSameKey
                ? new ExternalGpuFrameSync
                {
                    Kind = ExternalGpuSyncKind.DxgiKeyedMutex,
                    AcquireKey = 0,
                    ReleaseKey = 0,
                    TimeoutMs = ExternalGpuFrameSync.DefaultTimeoutMs
                }
                : new ExternalGpuFrameSync
                {
                    Kind = ExternalGpuSyncKind.ImplicitSameQueue
                };

            surface.Present(imported, in frameSync);
            _failureTracker.ReportSuccess();

            if (!_presentationNotified)
            {
                _presentationNotified = true;
                FramePresented?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError("FrameFlux AwAUI Windows D3D11 GPU composition failed: {0}", exception);
            lock (_stateSync)
            {
                if (_surface is { IsDisposed: false })
                {
                    _surface.Clear();
                }

                DisposeImportedTextureLocked();
                _compositionTexture?.Reset();
            }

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

    private void DisposeImportedTextureLocked()
    {
        _importedTexture?.Dispose();
        _importedTexture = null;
        _importedGeneration = 0;
    }

    private static bool SupportsKeyedMutex(GpuInteropFeature? interop)
    {
        if (interop is null)
        {
            return false;
        }

        var syncKinds = interop.SupportedSyncKinds;
        for (var i = 0; i < syncKinds.Count; i++)
        {
            if (syncKinds[i] == ExternalGpuSyncKind.DxgiKeyedMutex)
            {
                return true;
            }
        }

        return false;
    }
}
