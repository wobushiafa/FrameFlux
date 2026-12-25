using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Presentation;

namespace FrameFlux.AwAUI;

/// <summary>
/// Imperative and reactive playback controller for AwAUI <see cref="MediaView"/> components.
/// Status properties are backed by AwAUI <see cref="State{T}"/> cells so reading them inside
/// <c>.awaui</c> templates or <see cref="Component.Build"/> automatically subscribes to updates.
/// </summary>
public sealed class MediaViewController : IAsyncDisposable
{
    private readonly MediaPlaybackController _playback = new();
    private readonly AwAuiMediaPresentationCoordinator _presentation;
    private readonly Action _refreshSnapshotAction;

    // Reactive observable states (reading .Value inside Build() tracks dependencies automatically).
    private readonly State<TimeSpan> _positionState = new(TimeSpan.Zero);
    private readonly State<TimeSpan?> _durationState = new((TimeSpan?)null);
    private readonly State<MediaCapabilities> _capabilitiesState = new(MediaCapabilities.None);
    private readonly State<MediaDiagnostics> _diagnosticsState = new(MediaDiagnostics.Empty);
    private readonly State<MediaStreamInfo> _streamInfoState = new(MediaStreamInfo.Empty);
    private readonly State<bool> _isRecordingState = new(false);
    private readonly State<MediaRecordingStatistics> _recordingStatisticsState = new(MediaRecordingStatistics.Empty);
    private readonly State<int> _naturalVideoWidthState = new(0);
    private readonly State<int> _naturalVideoHeightState = new(0);
    private readonly State<MediaPlaybackState> _stateCell = new(MediaPlaybackState.Idle);
    private readonly State<MediaPlaybackError?> _lastErrorState = new((MediaPlaybackError?)null);
    private readonly State<bool> _isHardwareVideoDecodingActiveState = new(false);
    private readonly State<string> _videoDecoderDiagnosticsState = new("Not started");
    private readonly State<MediaVideoPresentationMode?> _effectivePresentationModeState = new((MediaVideoPresentationMode?)null);
    private readonly State<string> _presentationDiagnosticsState = new(MediaPresentationPolicy.DefaultDiagnostics);
    private readonly State<bool> _hasPresentedFrameState = new(false);
    private readonly State<int> _visualRevisionState = new(0);

    private EventHandler<MediaVideoFrame>? _frameReceived;
    private CancellationTokenSource? _restartCancellation;
    private IDispatcher? _dispatcher;

    // Configuration backing fields.
    private MediaSource? _source;
    private MediaOpenOptions _openOptions = new();
    private MediaVideoPresentationMode _presentationMode = MediaVideoPresentationMode.Automatic;
    private IMediaPlayerFactory? _playerFactory;
    private bool _autoPlay = true;
    private bool _keepPlaybackAlive;
    private double _volume = 1d;
    private bool _isMuted;
    private double _playbackRate = 1d;
    private bool _isLooping;
    private MediaVideoRotation _videoRotation = MediaVideoRotation.Auto;
    private bool _isMirrored;
    private MediaVideoStretch _stretch = MediaVideoStretch.Uniform;
    private bool _hasOverlay;

    // Plain backing fields kept in sync with State<T> so off-UI-thread and pre-mount reads stay consistent.
    private MediaPlaybackState _state = MediaPlaybackState.Idle;
    private MediaStreamInfo _streamInfo = MediaStreamInfo.Empty;
    private MediaVideoPresentationMode? _effectivePresentationMode;
    private bool _hasPresentedFrame;
    private bool _syncingPlaybackRate;
    private bool _syncingIsLooping;
    private bool _attached;
    private bool _disposed;

    public MediaViewController()
    {
        AwAuiPlatformMediaOutputRegistry.EnsureBuiltInPlatformsRegistered();
        _refreshSnapshotAction = RefreshPlaybackSnapshot;
        _presentation = new AwAuiMediaPresentationCoordinator(
            mode =>
            {
                _effectivePresentationMode = mode;
                WriteState(_effectivePresentationModeState, mode);
            },
            diagnostics => WriteState(_presentationDiagnosticsState, diagnostics),
            OnPresentationFailed,
            OnFramePresented,
            OnPresentationVisualStateChanged,
            OnPresentationReconfigureRequested);
        _playback.StateChanged += OnPlayerStateChanged;
        _playback.Error += OnPlayerError;
    }

    // ------------------------------------------------------------ Configuration properties

    public MediaSource? Source
    {
        get => _source;
        set
        {
            if (Equals(_source, value))
            {
                return;
            }

            _source = value;
            OnSourceOrPipelineConfigurationChanged();
        }
    }

    public MediaOpenOptions OpenOptions
    {
        get => _openOptions;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Equals(_openOptions, value))
            {
                return;
            }

            _openOptions = value;
            OnSourceOrPipelineConfigurationChanged();
        }
    }

    public MediaVideoPresentationMode PresentationMode
    {
        get => _presentationMode;
        set
        {
            if (_presentationMode == value)
            {
                return;
            }

            _presentationMode = value;
            OnSourceOrPipelineConfigurationChanged();
        }
    }

    public IMediaPlayerFactory? PlayerFactory
    {
        get => _playerFactory;
        set
        {
            if (ReferenceEquals(_playerFactory, value))
            {
                return;
            }

            _playerFactory = value;
            OnSourceOrPipelineConfigurationChanged();
        }
    }

    public bool AutoPlay
    {
        get => _autoPlay;
        set
        {
            if (_autoPlay == value)
            {
                return;
            }

            _autoPlay = value;
            if (!_disposed && _attached && _autoPlay && _source is not null && _playerFactory is not null && !_playback.HasPlayer)
            {
                PostToUi(() => _ = StartSafelyAsync());
            }
        }
    }

    public bool KeepPlaybackAlive
    {
        get => _keepPlaybackAlive;
        set => _keepPlaybackAlive = value;
    }

    public double Volume
    {
        get => _volume;
        set
        {
            var coerced = double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : 0d;
            if (_volume.Equals(coerced))
            {
                return;
            }

            _volume = coerced;
            _playback.Volume = coerced;
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value)
            {
                return;
            }

            _isMuted = value;
            _playback.IsMuted = value;
        }
    }

    public double PlaybackRate
    {
        get => _playbackRate;
        set
        {
            if (!double.IsFinite(value) || value is < 0.25d or > 4d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "Playback rate must be between 0.25 and 4.0.");
            }

            if (Math.Abs(_playbackRate - value) <= 0.0001d)
            {
                return;
            }

            _playbackRate = value;
            if (!_syncingPlaybackRate)
            {
                try
                {
                    _playback.PlaybackRate = value;
                }
                catch (NotSupportedException exception)
                {
                    _playbackRate = _playback.PlaybackRate;
                    ReportError(new MediaPlaybackError(
                        "PlaybackRateUnsupported",
                        exception.Message,
                        IsRecoverable: true,
                        exception));
                }
            }
        }
    }

    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            if (_isLooping == value)
            {
                return;
            }

            _isLooping = value;
            if (!_syncingIsLooping)
            {
                try
                {
                    _playback.IsLooping = value;
                }
                catch (NotSupportedException exception)
                {
                    _isLooping = _playback.IsLooping;
                    ReportError(new MediaPlaybackError(
                        "LoopingUnsupported",
                        exception.Message,
                        IsRecoverable: true,
                        exception));
                }
            }
        }
    }

    public MediaVideoRotation VideoRotation
    {
        get => _videoRotation;
        set
        {
            if (_videoRotation == value)
            {
                return;
            }

            _videoRotation = value;
            ApplyVideoTransform(allowRestartForNativeSurface: true);
        }
    }

    public bool IsMirrored
    {
        get => _isMirrored;
        set
        {
            if (_isMirrored == value)
            {
                return;
            }

            _isMirrored = value;
            ApplyVideoTransform(allowRestartForNativeSurface: true);
        }
    }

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
            _presentation.SetStretch(value);
        }
    }

    // ------------------------------------------------------------ Reactive status properties

    public TimeSpan Position => _positionState.Value;

    public TimeSpan? Duration => _durationState.Value;

    public MediaCapabilities Capabilities => _capabilitiesState.Value;

    public MediaDiagnostics Diagnostics => _diagnosticsState.Value;

    public MediaStreamInfo StreamInfo => _streamInfoState.Value;

    public bool IsRecording => _isRecordingState.Value;

    public MediaRecordingStatistics RecordingStatistics => _recordingStatisticsState.Value;

    public int NaturalVideoWidth => _naturalVideoWidthState.Value;

    public int NaturalVideoHeight => _naturalVideoHeightState.Value;

    public MediaPlaybackState State => _stateCell.Value;

    public MediaPlaybackError? LastError => _lastErrorState.Value;

    public bool IsHardwareVideoDecodingActive => _isHardwareVideoDecodingActiveState.Value;

    public string VideoDecoderDiagnostics => _videoDecoderDiagnosticsState.Value;

    public MediaVideoPresentationMode? EffectivePresentationMode => _effectivePresentationModeState.Value;

    public string PresentationDiagnostics => _presentationDiagnosticsState.Value;

    public bool HasPresentedFrame => _hasPresentedFrameState.Value;

    // ------------------------------------------------------------ Internal presentation state for MediaView.Build()

    internal int VisualRevision => _visualRevisionState.Value;

    internal bool UsesNativeSurface => _presentation.UsesNativeSurface;

    internal bool UsesNativeOverlayHost => _presentation.UsesNativeOverlayHost;

    internal bool UsesInlineNativeOverlay => _presentation.UsesInlineNativeOverlay;

    internal NativeViewHandle NativeHandle => _presentation.NativeHandle;

    internal int EffectiveRotationDegrees => _presentation.VideoRotationDegrees;

    internal bool EffectiveIsMirrored => _presentation.IsMirrored;

    // ------------------------------------------------------------ Events

    public event EventHandler<MediaPlaybackStateChangedEventArgs>? PlaybackStateChanged;

    public event EventHandler? FirstFramePresented;

    public event EventHandler? PlaybackCompleted;

    public event EventHandler<MediaPlaybackErrorEventArgs>? PlaybackError;

    public event EventHandler<MediaVideoFrame>? FrameReceived
    {
        add
        {
            if (_frameReceived is null)
            {
                _playback.FrameReceived += OnFrameReceived;
            }

            _frameReceived += value;
        }
        remove
        {
            _frameReceived -= value;
            if (_frameReceived is null)
            {
                _playback.FrameReceived -= OnFrameReceived;
            }
        }
    }

    // ------------------------------------------------------------ Playback commands

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        VerifyUiThreadIfBound();
        ThrowIfDisposed();
        CancelPendingRestart();
        await StartCoreAsync(cancellationToken);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        VerifyUiThreadIfBound();
        CancelPendingRestart();
        await StopCoreAsync(cancellationToken);
    }

    public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
        _playback.PauseAsync(cancellationToken);

    public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
        _playback.ResumeAsync(cancellationToken);

    public async ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        await _playback.SeekAsync(position, cancellationToken);
        await SwitchToUi();
        if (!_disposed)
        {
            RefreshPlaybackSnapshot();
        }
    }

    public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        _playback.CaptureSnapshotAsync(cancellationToken);

    public ValueTask<bool> SaveSnapshotAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        _playback.SaveSnapshotAsync(path, cancellationToken);

    public async ValueTask StartRecordingAsync(
        MediaRecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        await _playback.StartRecordingAsync(options, cancellationToken);
        await SwitchToUi();
        if (!_disposed)
        {
            RefreshPlaybackSnapshot();
        }
    }

    public async ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default)
    {
        var statistics = await _playback.StopRecordingAsync(cancellationToken);
        await SwitchToUi();
        if (!_disposed)
        {
            RefreshPlaybackSnapshot();
        }

        return statistics;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        MediaViewRefreshScheduler.Unregister(_refreshSnapshotAction);
        CancelPendingRestart();
        _playback.StateChanged -= OnPlayerStateChanged;
        _playback.Error -= OnPlayerError;
        if (_frameReceived is not null)
        {
            _playback.FrameReceived -= OnFrameReceived;
        }

        try
        {
            await _playback.DisposeAsync();
        }
        finally
        {
            await SwitchToUi();
            await _presentation.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------ Host lifecycle hooks (called by MediaView)

    internal void AttachView(UIRoot? root, Element? anchorElement, Element? overlayElement, Node? overlay)
    {
        if (_disposed)
        {
            return;
        }

        var wasAttached = _attached;
        _dispatcher = ResolveDispatcher(root);
        _presentation.SetDispatcher(_dispatcher);
        _presentation.AttachViewHost(root?.Host, anchorElement, overlayElement);
        _presentation.SetOverlayContent(overlay);
        _attached = true;
        UpdateOverlayPresence(overlay is not null, allowRestart: false);

        if (!wasAttached &&
            _autoPlay &&
            _source is not null &&
            _playerFactory is not null &&
            !_playback.HasPlayer &&
            Volatile.Read(ref _restartCancellation) is null)
        {
            PostToUi(() => _ = StartSafelyAsync());
        }
    }

    internal void DetachView()
    {
        _attached = false;
        _presentation.DetachGpuViewport();
        _presentation.DetachViewHost();
        if (!_keepPlaybackAlive && !_disposed)
        {
            _ = StopSafelyAsync();
        }
    }

    internal void UpdateOverlayPresence(bool hasOverlay, bool allowRestart)
    {
        var changed = _hasOverlay != hasOverlay;
        _hasOverlay = hasOverlay;
        _presentation.SetHasOverlay(hasOverlay);

        if (allowRestart &&
            changed &&
            MediaPresentationPolicy.RequiresOverlayReconfiguration(
                _presentationMode,
                _effectivePresentationMode,
                _presentation.IsNativeOverlaySupported) &&
            _attached &&
            (_autoPlay || _playback.HasPlayer))
        {
            ScheduleRestart();
        }
    }

    internal void HandleGpuInteropReady(GpuViewportReadyEventArgs args, UIRoot? root)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher ??= ResolveDispatcher(root);
        _presentation.AttachGpuViewport(args, _dispatcher);
    }

    internal void HandleViewportResize(PixelSize pixelSize) =>
        _presentation.UpdateViewportSize(pixelSize);

    internal void HandleGpuResourcesInvalidated() =>
        _presentation.OnGpuResourcesInvalidated();

    internal void HandleGpuContextLost() =>
        _presentation.OnGpuContextLost();

    internal void HandleNativeHostChanged(NativeViewHostElement element, UIHost? uiHost, UIRoot? root)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher ??= ResolveDispatcher(root);
        _presentation.AttachNativeHost(element, uiHost, _dispatcher);
    }

    internal void HandleNativeOverlayOcclusionChanged(NativeViewHostElement element, bool occluded) =>
        _presentation.OnNativeOverlayOcclusionChanged(element, occluded);

    internal void ApplyDeclarativeProps(
        MediaSource? source,
        bool hasSource,
        MediaOpenOptions? openOptions,
        MediaVideoPresentationMode? presentationMode,
        IMediaPlayerFactory? playerFactory,
        bool hasPlayerFactory,
        bool? autoPlay,
        bool? keepPlaybackAlive,
        double? volume,
        bool? isMuted,
        double? playbackRate,
        bool? isLooping,
        MediaVideoRotation? videoRotation,
        bool? isMirrored,
        MediaVideoStretch? stretch,
        Node? overlay,
        UIRoot? root,
        Element? anchorElement,
        Element? overlayElement)
    {
        if (_disposed)
        {
            return;
        }

        _presentation.AttachViewHost(root?.Host, anchorElement, overlayElement);

        if (keepPlaybackAlive.HasValue)
        {
            _keepPlaybackAlive = keepPlaybackAlive.Value;
        }

        if (volume.HasValue)
        {
            Volume = volume.Value;
        }

        if (isMuted.HasValue)
        {
            IsMuted = isMuted.Value;
        }

        if (playbackRate.HasValue)
        {
            PlaybackRate = playbackRate.Value;
        }

        if (isLooping.HasValue)
        {
            IsLooping = isLooping.Value;
        }

        if (stretch.HasValue)
        {
            Stretch = stretch.Value;
        }

        var transformChanged = false;
        if (videoRotation.HasValue && _videoRotation != videoRotation.Value)
        {
            _videoRotation = videoRotation.Value;
            transformChanged = true;
        }

        if (isMirrored.HasValue && _isMirrored != isMirrored.Value)
        {
            _isMirrored = isMirrored.Value;
            transformChanged = true;
        }

        if (transformChanged)
        {
            ApplyVideoTransform(allowRestartForNativeSurface: true);
        }

        _presentation.SetOverlayContent(overlay);
        UpdateOverlayPresence(overlay is not null, allowRestart: true);

        var pipelineChanged = false;
        if (hasSource && !Equals(_source, source))
        {
            _source = source;
            pipelineChanged = true;
        }

        if (openOptions is not null && !Equals(_openOptions, openOptions))
        {
            _openOptions = openOptions;
            pipelineChanged = true;
        }

        if (presentationMode.HasValue && _presentationMode != presentationMode.Value)
        {
            _presentationMode = presentationMode.Value;
            pipelineChanged = true;
        }

        if (hasPlayerFactory && !ReferenceEquals(_playerFactory, playerFactory))
        {
            _playerFactory = playerFactory;
            pipelineChanged = true;
        }

        var autoPlayEnabledNow = false;
        if (autoPlay.HasValue && _autoPlay != autoPlay.Value)
        {
            _autoPlay = autoPlay.Value;
            autoPlayEnabledNow = _autoPlay;
        }

        if (pipelineChanged)
        {
            OnSourceOrPipelineConfigurationChanged();
        }
        else if (autoPlayEnabledNow && _attached && _source is not null && _playerFactory is not null && !_playback.HasPlayer)
        {
            PostToUi(() => _ = StartSafelyAsync());
        }
    }

    // ------------------------------------------------------------ Core playback logic

    private async ValueTask StartCoreAsync(CancellationToken cancellationToken)
    {
        await SwitchToUi();
        if (_disposed)
        {
            return;
        }

        if (_state is MediaPlaybackState.Paused or MediaPlaybackState.Completed)
        {
            await _playback.ResumeAsync(cancellationToken);
            await SwitchToUi();
            if (!_disposed)
            {
                RefreshPlaybackSnapshot();
            }

            return;
        }

        SetHasPresentedFrame(false);
        _presentation.Reset();
        ApplyVideoTransform(allowRestartForNativeSurface: false);
        var options = _openOptions;
        var output = _presentation.Configure(
            options,
            _presentationMode,
            _stretch);
        _playback.Volume = _volume;
        _playback.IsMuted = _isMuted;
        _playback.PlaybackRate = _playbackRate;
        _playback.IsLooping = _isLooping;
        await _playback.StartAsync(
            _playerFactory,
            _source,
            options,
            output,
            cancellationToken);
        await SwitchToUi();
        if (!_disposed)
        {
            RefreshPlaybackSnapshot();
        }
    }

    private async ValueTask StopCoreAsync(CancellationToken cancellationToken)
    {
        MediaViewRefreshScheduler.Unregister(_refreshSnapshotAction);
        await _playback.StopAsync(cancellationToken);
        await SwitchToUi();
        if (_disposed)
        {
            return;
        }

        await _presentation.ReleaseResourcesAsync();
        _presentation.ClearSoftwareFallback();
        SetHasPresentedFrame(false);
        RefreshPlaybackSnapshot();
    }

    private void OnSourceOrPipelineConfigurationChanged()
    {
        if (_disposed)
        {
            return;
        }

        _presentation.ClearSoftwareFallback();
        if (_attached && (_autoPlay || _playback.HasPlayer))
        {
            ScheduleRestart();
        }
    }

    private void CancelPendingRestart() =>
        Interlocked.Exchange(ref _restartCancellation, null)?.Cancel();

    private void OnPlayerStateChanged(object? sender, MediaPlaybackStateChangedEventArgs args) =>
        PostToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SetState(args.NewState);
            RefreshPlaybackSnapshot();
            if (args.NewState is MediaPlaybackState.Playing or MediaPlaybackState.Paused or MediaPlaybackState.Buffering)
            {
                MediaViewRefreshScheduler.Register(_refreshSnapshotAction, _dispatcher);
            }
            else
            {
                MediaViewRefreshScheduler.Unregister(_refreshSnapshotAction);
            }
        });

    private void OnFramePresented()
    {
        if (_disposed)
        {
            return;
        }

        if (!IsOnUiThread())
        {
            PostToUi(OnFramePresented);
            return;
        }

        if (_disposed || !_playback.HasPlayer)
        {
            return;
        }

        RefreshPlaybackSnapshot();
        if (!_hasPresentedFrame)
        {
            SetHasPresentedFrame(true);
            FirstFramePresented?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnPresentationVisualStateChanged()
    {
        if (_disposed)
        {
            return;
        }

        PostToUi(() =>
        {
            if (!_disposed)
            {
                _visualRevisionState.Value++;
            }
        });
    }

    private void OnPresentationReconfigureRequested()
    {
        if (_disposed || !_attached || (!_autoPlay && !_playback.HasPlayer))
        {
            return;
        }

        PostToUi(() => _ = RestartForPresentationFallbackAsync());
    }

    private void RefreshPlaybackSnapshot()
    {
        if (_disposed)
        {
            return;
        }

        var diagnostics = _playback.RefreshDiagnostics();
        WriteState(_diagnosticsState, diagnostics);
        WriteState(_isHardwareVideoDecodingActiveState, diagnostics.IsHardwareVideoDecodingActive);
        WriteState(_videoDecoderDiagnosticsState, diagnostics.VideoDecoderDiagnostics);
        WriteState(_positionState, _playback.Position);
        WriteState(_durationState, _playback.Duration);
        WriteState(_capabilitiesState, _playback.Capabilities);

        var streamInfo = _playback.StreamInfo;
        _streamInfo = streamInfo;
        WriteState(_streamInfoState, streamInfo);
        WriteState(_isRecordingState, _playback.IsRecording);
        WriteState(_recordingStatisticsState, _playback.RecordingStatistics);
        WriteState(_naturalVideoWidthState, streamInfo.VideoWidth);
        WriteState(_naturalVideoHeightState, streamInfo.VideoHeight);
        ApplyVideoTransform(allowRestartForNativeSurface: true);

        var effectiveRate = _playback.PlaybackRate;
        if (Math.Abs(_playbackRate - effectiveRate) > 0.0001d)
        {
            _syncingPlaybackRate = true;
            try
            {
                _playbackRate = effectiveRate;
            }
            finally
            {
                _syncingPlaybackRate = false;
            }
        }

        var effectiveLooping = _playback.IsLooping;
        if (_isLooping != effectiveLooping)
        {
            _syncingIsLooping = true;
            try
            {
                _isLooping = effectiveLooping;
            }
            finally
            {
                _syncingIsLooping = false;
            }
        }
    }

    private void ApplyVideoTransform(bool allowRestartForNativeSurface)
    {
        var effectiveDegrees = MediaPresentationPolicy.ResolveEffectiveRotationDegrees(
            _videoRotation,
            _streamInfo.VideoRotationDegrees);
        var transformPresenceChanged = _presentation.SetVideoTransform(effectiveDegrees, _isMirrored);
        if (allowRestartForNativeSurface &&
            transformPresenceChanged &&
            _presentation.HasVideoTransform &&
            _effectivePresentationMode == MediaVideoPresentationMode.NativeSurface &&
            _attached &&
            (_autoPlay || _playback.HasPlayer))
        {
            ScheduleRestart();
        }
    }

    private void OnPlayerError(object? sender, MediaPlaybackErrorEventArgs args) =>
        PostToUi(() => ReportError(args.Error));

    private void OnFrameReceived(object? sender, MediaVideoFrame frame)
    {
        var handlers = _frameReceived;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<MediaVideoFrame> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, frame);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError(
                    "FrameFlux AwAUI MediaView FrameReceived subscriber failed: {0}",
                    exception);
            }
        }
    }

    internal void OnPresentationFailed(MediaPresentationFailure failure)
    {
        if (!IsOnUiThread())
        {
            PostToUi(() => OnPresentationFailed(failure));
            return;
        }

        if (_disposed)
        {
            return;
        }

        var code = failure.FailedMode == MediaVideoPresentationMode.NativeSurface
            ? "NativeSurfaceFailed"
            : "GpuCompositionFailed";
        ReportError(new MediaPlaybackError(
            code,
            failure.Exception.Message,
            IsRecoverable: true,
            failure.Exception));
        if (failure.RequiresSoftwareFallback)
        {
            PostToUi(() => _ = RestartForPresentationFallbackAsync());
        }
    }

    private void SetState(MediaPlaybackState state)
    {
        var oldState = _state;
        if (oldState == state)
        {
            return;
        }

        _state = state;
        WriteState(_stateCell, state);
        PlaybackStateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(oldState, state));
        if (state == MediaPlaybackState.Completed)
        {
            PlaybackCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetHasPresentedFrame(bool value)
    {
        _hasPresentedFrame = value;
        WriteState(_hasPresentedFrameState, value);
    }

    private void ReportError(MediaPlaybackError error)
    {
        WriteState(_lastErrorState, error);
        if (!error.IsRecoverable)
        {
            SetState(MediaPlaybackState.Faulted);
        }

        PlaybackError?.Invoke(this, new MediaPlaybackErrorEventArgs(error));
    }

    private void ScheduleRestart()
    {
        var request = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _restartCancellation, request);
        previous?.Cancel();
        PostToUi(() => _ = RestartSafelyAsync(request, request.Token));
    }

    private async Task RestartSafelyAsync(
        CancellationTokenSource request,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await StopCoreAsync(cancellationToken);
            await SwitchToUi();
            cancellationToken.ThrowIfCancellationRequested();
            if (!_disposed && (_attached || _keepPlaybackAlive) && _source is not null && _playerFactory is not null)
            {
                await StartCoreAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            PostToUi(() => ReportLifecycleFailure("RestartFailed", exception));
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _restartCancellation, null, request);
            request.Dispose();
        }
    }

    private async Task RestartForPresentationFallbackAsync()
    {
        try
        {
            await _playback.StopAsync();
            await SwitchToUi();
            if (_disposed)
            {
                return;
            }

            await _presentation.ReleaseResourcesAsync();
            SetHasPresentedFrame(false);
            if (_attached && _source is not null && _playerFactory is not null)
            {
                await StartCoreAsync(CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            PostToUi(() => ReportError(new MediaPlaybackError(
                "PresentationFallbackFailed",
                exception.Message,
                IsRecoverable: false,
                exception)));
        }
    }

    private async Task StartSafelyAsync()
    {
        if (_disposed ||
            !_attached ||
            _source is null ||
            _playerFactory is null ||
            _playback.HasPlayer ||
            Volatile.Read(ref _restartCancellation) is not null)
        {
            return;
        }

        try
        {
            await StartAsync();
        }
        catch (Exception exception)
        {
            ReportLifecycleFailure("StartFailed", exception);
        }
    }

    private async Task StopSafelyAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await StopAsync();
        }
        catch (Exception exception)
        {
            ReportError(new MediaPlaybackError("StopFailed", exception.Message, false, exception));
        }
    }

    private void ReportLifecycleFailure(string code, Exception exception)
    {
        if (_disposed || ReferenceEquals(_playback.LastError?.Exception, exception))
        {
            return;
        }

        ReportError(new MediaPlaybackError(
            code,
            exception.Message,
            IsRecoverable: false,
            exception));
    }

    private void VerifyUiThreadIfBound()
    {
        if (_dispatcher is not null)
        {
            _dispatcher.VerifyAccess();
        }
    }

    private bool IsOnUiThread() =>
        _dispatcher is null || _dispatcher.CheckAccess();

    private void PostToUi(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }

    private DispatcherSwitchAwaitable SwitchToUi() => new(_dispatcher);

    private readonly struct DispatcherSwitchAwaitable(IDispatcher? dispatcher) :
        System.Runtime.CompilerServices.ICriticalNotifyCompletion
    {
        public DispatcherSwitchAwaitable GetAwaiter() => this;

        public bool IsCompleted => dispatcher is null || dispatcher.CheckAccess();

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation)
        {
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                continuation();
                return;
            }

            try
            {
                dispatcher.Post(continuation);
            }
            catch
            {
            }
        }

        public void GetResult()
        {
        }
    }

    private static IDispatcher? ResolveDispatcher(UIRoot? root) =>
        root?.Host?.PlatformBackend?.Dispatcher
        ?? Reactive.CurrentThreadDispatcher
        ?? Reactive.DefaultDispatcher;

    private void WriteState<T>(State<T> cell, T value)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() => cell.Value = value);
            return;
        }

        cell.Value = value;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
