using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Threading;
using FrameFlux.Presentation;

namespace FrameFlux.Avalonia;

public sealed class MediaView : Control, IAsyncDisposable
{
    public static readonly StyledProperty<MediaSource?> SourceProperty =
        AvaloniaProperty.Register<MediaView, MediaSource?>(nameof(Source));

    public static readonly StyledProperty<MediaOpenOptions> OpenOptionsProperty =
        AvaloniaProperty.Register<MediaView, MediaOpenOptions>(nameof(OpenOptions), new MediaOpenOptions());

    public static readonly StyledProperty<MediaVideoPresentationMode> PresentationModeProperty =
        AvaloniaProperty.Register<MediaView, MediaVideoPresentationMode>(
            nameof(PresentationMode),
            MediaVideoPresentationMode.Automatic);

    public static readonly StyledProperty<IMediaPlayerFactory?> PlayerFactoryProperty =
        AvaloniaProperty.Register<MediaView, IMediaPlayerFactory?>(nameof(PlayerFactory));

    public static readonly StyledProperty<bool> AutoPlayProperty =
        AvaloniaProperty.Register<MediaView, bool>(nameof(AutoPlay), true);

    public static readonly StyledProperty<bool> KeepPlaybackAliveProperty =
        AvaloniaProperty.Register<MediaView, bool>(nameof(KeepPlaybackAlive));

    public static readonly StyledProperty<double> VolumeProperty =
        AvaloniaProperty.Register<MediaView, double>(
            nameof(Volume),
            1d,
            defaultBindingMode: BindingMode.TwoWay,
            coerce: static (_, value) => double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : 0d);

    public static readonly StyledProperty<bool> IsMutedProperty =
        AvaloniaProperty.Register<MediaView, bool>(
            nameof(IsMuted),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> PlaybackRateProperty =
        AvaloniaProperty.Register<MediaView, double>(
            nameof(PlaybackRate),
            1d,
            defaultBindingMode: BindingMode.TwoWay,
            validate: static value => double.IsFinite(value) && value is >= 0.25d and <= 4d);

    public static readonly StyledProperty<bool> IsLoopingProperty =
        AvaloniaProperty.Register<MediaView, bool>(
            nameof(IsLooping),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<MediaVideoRotation> VideoRotationProperty =
        AvaloniaProperty.Register<MediaView, MediaVideoRotation>(
            nameof(VideoRotation),
            MediaVideoRotation.Auto);

    public static readonly StyledProperty<bool> IsMirroredProperty =
        AvaloniaProperty.Register<MediaView, bool>(nameof(IsMirrored));

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<MediaView, Stretch>(nameof(Stretch), Stretch.Uniform);

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<MediaView, IBrush?>(nameof(Background));

    public static readonly StyledProperty<Control?> OverlayProperty =
        AvaloniaProperty.Register<MediaView, Control?>(nameof(Overlay));

    public static readonly DirectProperty<MediaView, TimeSpan> PositionProperty =
        AvaloniaProperty.RegisterDirect<MediaView, TimeSpan>(nameof(Position), view => view.Position);

    public static readonly DirectProperty<MediaView, TimeSpan?> DurationProperty =
        AvaloniaProperty.RegisterDirect<MediaView, TimeSpan?>(nameof(Duration), view => view.Duration);

    public static readonly DirectProperty<MediaView, MediaCapabilities> CapabilitiesProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaCapabilities>(
            nameof(Capabilities),
            view => view.Capabilities);

    public static readonly DirectProperty<MediaView, MediaDiagnostics> DiagnosticsProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaDiagnostics>(
            nameof(Diagnostics),
            view => view.Diagnostics);

    public static readonly DirectProperty<MediaView, MediaStreamInfo> StreamInfoProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaStreamInfo>(
            nameof(StreamInfo),
            view => view.StreamInfo);

    public static readonly DirectProperty<MediaView, bool> IsRecordingProperty =
        AvaloniaProperty.RegisterDirect<MediaView, bool>(
            nameof(IsRecording),
            view => view.IsRecording);

    public static readonly DirectProperty<MediaView, MediaRecordingStatistics> RecordingStatisticsProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaRecordingStatistics>(
            nameof(RecordingStatistics),
            view => view.RecordingStatistics);

    public static readonly DirectProperty<MediaView, int> NaturalVideoWidthProperty =
        AvaloniaProperty.RegisterDirect<MediaView, int>(
            nameof(NaturalVideoWidth),
            view => view.NaturalVideoWidth);

    public static readonly DirectProperty<MediaView, int> NaturalVideoHeightProperty =
        AvaloniaProperty.RegisterDirect<MediaView, int>(
            nameof(NaturalVideoHeight),
            view => view.NaturalVideoHeight);

    public static readonly DirectProperty<MediaView, MediaPlaybackState> StateProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaPlaybackState>(nameof(State), view => view.State);

    public static readonly DirectProperty<MediaView, MediaPlaybackError?> LastErrorProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaPlaybackError?>(nameof(LastError), view => view.LastError);

    public static readonly DirectProperty<MediaView, bool> IsHardwareVideoDecodingActiveProperty =
        AvaloniaProperty.RegisterDirect<MediaView, bool>(
            nameof(IsHardwareVideoDecodingActive),
            view => view.IsHardwareVideoDecodingActive);

    public static readonly DirectProperty<MediaView, string> VideoDecoderDiagnosticsProperty =
        AvaloniaProperty.RegisterDirect<MediaView, string>(
            nameof(VideoDecoderDiagnostics),
            view => view.VideoDecoderDiagnostics);

    public static readonly DirectProperty<MediaView, MediaVideoPresentationMode?> EffectivePresentationModeProperty =
        AvaloniaProperty.RegisterDirect<MediaView, MediaVideoPresentationMode?>(
            nameof(EffectivePresentationMode),
            view => view.EffectivePresentationMode);

    public static readonly DirectProperty<MediaView, string> PresentationDiagnosticsProperty =
        AvaloniaProperty.RegisterDirect<MediaView, string>(
            nameof(PresentationDiagnostics),
            view => view.PresentationDiagnostics);

    public static readonly DirectProperty<MediaView, bool> HasPresentedFrameProperty =
        AvaloniaProperty.RegisterDirect<MediaView, bool>(
            nameof(HasPresentedFrame),
            view => view.HasPresentedFrame);

    private readonly MediaPlaybackController _playback = new();
    private readonly Action _refreshSnapshotAction;
    private readonly MediaPresentationCoordinator _presentation;
    private EventHandler<MediaVideoFrame>? _frameReceived;
    private CancellationTokenSource? _restartCancellation;
    private TimeSpan _position;
    private TimeSpan? _duration;
    private MediaCapabilities _capabilities = MediaCapabilities.None;
    private MediaDiagnostics _diagnostics = MediaDiagnostics.Empty;
    private MediaStreamInfo _streamInfo = MediaStreamInfo.Empty;
    private bool _isRecording;
    private MediaRecordingStatistics _recordingStatistics = MediaRecordingStatistics.Empty;
    private int _naturalVideoWidth;
    private int _naturalVideoHeight;
    private MediaPlaybackState _state = MediaPlaybackState.Idle;
    private MediaPlaybackError? _lastError;
    private bool _isHardwareVideoDecodingActive;
    private string _videoDecoderDiagnostics = "Not started";
    private MediaVideoPresentationMode? _effectivePresentationMode;
    private string _presentationDiagnostics = MediaPresentationPolicy.DefaultDiagnostics;
    private bool _hasPresentedFrame;
    private bool _hasOverlay;
    private bool _syncingPlaybackRate;
    private bool _syncingIsLooping;
    private bool _attached;
    private bool _disposed;

    public MediaView()
    {
        _refreshSnapshotAction = RefreshPlaybackSnapshot;
        _presentation = new MediaPresentationCoordinator(
            this,
            mode => EffectivePresentationMode = mode,
            diagnostics => PresentationDiagnostics = diagnostics,
            OnPresentationFailed,
            OnFramePresented,
            OnNativeOverlayUnavailable);
        _playback.StateChanged += OnPlayerStateChanged;
        _playback.Error += OnPlayerError;
        _presentation.SetStretch(Stretch);
        LogicalChildren.Add(_presentation.Surface);
        VisualChildren.Add(_presentation.Surface);
    }

    public MediaSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public MediaOpenOptions OpenOptions
    {
        get => GetValue(OpenOptionsProperty);
        set => SetValue(OpenOptionsProperty, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public MediaVideoPresentationMode PresentationMode
    {
        get => GetValue(PresentationModeProperty);
        set => SetValue(PresentationModeProperty, value);
    }

    public IMediaPlayerFactory? PlayerFactory
    {
        get => GetValue(PlayerFactoryProperty);
        set => SetValue(PlayerFactoryProperty, value);
    }

    public bool AutoPlay
    {
        get => GetValue(AutoPlayProperty);
        set => SetValue(AutoPlayProperty, value);
    }

    public bool KeepPlaybackAlive
    {
        get => GetValue(KeepPlaybackAliveProperty);
        set => SetValue(KeepPlaybackAliveProperty, value);
    }

    public double Volume
    {
        get => GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, double.IsFinite(value) ? Math.Clamp(value, 0d, 1d) : 0d);
    }

    public bool IsMuted
    {
        get => GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public double PlaybackRate
    {
        get => GetValue(PlaybackRateProperty);
        set
        {
            if (!double.IsFinite(value) || value is < 0.25d or > 4d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "Playback rate must be between 0.25 and 4.0.");
            }

            SetValue(PlaybackRateProperty, value);
        }
    }

    public bool IsLooping
    {
        get => GetValue(IsLoopingProperty);
        set => SetValue(IsLoopingProperty, value);
    }

    public MediaVideoRotation VideoRotation
    {
        get => GetValue(VideoRotationProperty);
        set => SetValue(VideoRotationProperty, value);
    }

    public bool IsMirrored
    {
        get => GetValue(IsMirroredProperty);
        set => SetValue(IsMirroredProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public Control? Overlay
    {
        get => GetValue(OverlayProperty);
        set => SetValue(OverlayProperty, value);
    }

    public TimeSpan Position
    {
        get => _position;
        private set => SetAndRaise(PositionProperty, ref _position, value);
    }

    public TimeSpan? Duration
    {
        get => _duration;
        private set => SetAndRaise(DurationProperty, ref _duration, value);
    }

    public MediaCapabilities Capabilities
    {
        get => _capabilities;
        private set => SetAndRaise(CapabilitiesProperty, ref _capabilities, value);
    }

    public MediaDiagnostics Diagnostics
    {
        get => _diagnostics;
        private set => SetAndRaise(DiagnosticsProperty, ref _diagnostics, value);
    }

    public MediaStreamInfo StreamInfo
    {
        get => _streamInfo;
        private set => SetAndRaise(StreamInfoProperty, ref _streamInfo, value);
    }

    public bool IsRecording
    {
        get => _isRecording;
        private set => SetAndRaise(IsRecordingProperty, ref _isRecording, value);
    }

    public MediaRecordingStatistics RecordingStatistics
    {
        get => _recordingStatistics;
        private set => SetAndRaise(RecordingStatisticsProperty, ref _recordingStatistics, value);
    }

    public int NaturalVideoWidth
    {
        get => _naturalVideoWidth;
        private set => SetAndRaise(NaturalVideoWidthProperty, ref _naturalVideoWidth, value);
    }

    public int NaturalVideoHeight
    {
        get => _naturalVideoHeight;
        private set => SetAndRaise(NaturalVideoHeightProperty, ref _naturalVideoHeight, value);
    }

    public MediaPlaybackState State
    {
        get => _state;
        private set => SetAndRaise(StateProperty, ref _state, value);
    }

    public MediaPlaybackError? LastError
    {
        get => _lastError;
        private set => SetAndRaise(LastErrorProperty, ref _lastError, value);
    }

    public bool IsHardwareVideoDecodingActive
    {
        get => _isHardwareVideoDecodingActive;
        private set => SetAndRaise(
            IsHardwareVideoDecodingActiveProperty,
            ref _isHardwareVideoDecodingActive,
            value);
    }

    public string VideoDecoderDiagnostics
    {
        get => _videoDecoderDiagnostics;
        private set => SetAndRaise(
            VideoDecoderDiagnosticsProperty,
            ref _videoDecoderDiagnostics,
            value);
    }

    public MediaVideoPresentationMode? EffectivePresentationMode
    {
        get => _effectivePresentationMode;
        private set => SetAndRaise(
            EffectivePresentationModeProperty,
            ref _effectivePresentationMode,
            value);
    }

    public string PresentationDiagnostics
    {
        get => _presentationDiagnostics;
        private set => SetAndRaise(
            PresentationDiagnosticsProperty,
            ref _presentationDiagnostics,
            value);
    }

    public bool HasPresentedFrame
    {
        get => _hasPresentedFrame;
        private set => SetAndRaise(
            HasPresentedFrameProperty,
            ref _hasPresentedFrame,
            value);
    }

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

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        Dispatcher.UIThread.VerifyAccess();
        ThrowIfDisposed();
        CancelPendingRestart();
        await StartCoreAsync(cancellationToken);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        Dispatcher.UIThread.VerifyAccess();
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
        if (!_disposed && Dispatcher.UIThread.CheckAccess())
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
        if (!_disposed && Dispatcher.UIThread.CheckAccess())
        {
            RefreshPlaybackSnapshot();
        }
    }

    public async ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default)
    {
        var statistics = await _playback.StopRecordingAsync(cancellationToken);
        if (!_disposed && Dispatcher.UIThread.CheckAccess())
        {
            RefreshPlaybackSnapshot();
        }

        return statistics;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        _presentation.OnAttachedToVisualTree();
        if (AutoPlay && Source is not null && PlayerFactory is not null)
        {
            _ = StartSafelyAsync();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _presentation.OnDetachedFromVisualTree();
        if (!KeepPlaybackAlive)
        {
            _ = StopSafelyAsync();
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _presentation.Surface.Measure(availableSize);
        return _presentation.Surface.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _presentation.Surface.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_disposed)
        {
            return;
        }

        if (change.Property == VolumeProperty)
        {
            _playback.Volume = Volume;
        }
        else if (change.Property == IsMutedProperty)
        {
            _playback.IsMuted = IsMuted;
        }
        else if (change.Property == PlaybackRateProperty)
        {
            if (!_syncingPlaybackRate)
            {
                _playback.PlaybackRate = PlaybackRate;
            }
        }
        else if (change.Property == IsLoopingProperty)
        {
            if (!_syncingIsLooping)
            {
                _playback.IsLooping = IsLooping;
            }
        }
        else if (change.Property == VideoRotationProperty ||
                 change.Property == IsMirroredProperty)
        {
            ApplyVideoTransform(allowRestartForNativeSurface: true);
        }
        else if (change.Property == StretchProperty)
        {
            _presentation.SetStretch(Stretch);
        }
        else if (change.Property == BackgroundProperty)
        {
            _presentation.Surface.Background = Background;
        }
        else if (change.Property == OverlayProperty)
        {
            var hasOverlay = Overlay is not null;
            var overlayPresenceChanged = _hasOverlay != hasOverlay;
            _hasOverlay = hasOverlay;
            _presentation.SetOverlay(Overlay);
            if (overlayPresenceChanged &&
                MediaPresentationPolicy.RequiresOverlayReconfiguration(
                    PresentationMode,
                    EffectivePresentationMode,
                    _presentation.IsNativeOverlaySupported) &&
                _attached &&
                (AutoPlay || _playback.HasPlayer))
            {
                ScheduleRestart();
            }
        }
        else if (change.Property == AutoPlayProperty)
        {
            if (_attached && AutoPlay && Source is not null && PlayerFactory is not null)
            {
                _ = StartSafelyAsync();
            }
        }
        else if (change.Property == SourceProperty ||
                 change.Property == OpenOptionsProperty ||
                 change.Property == PresentationModeProperty ||
                 change.Property == PlayerFactoryProperty)
        {
            if (change.Property == OpenOptionsProperty &&
                Equals(change.OldValue, change.NewValue))
            {
                return;
            }

            _presentation.ClearSoftwareFallback();
            if (_attached && (AutoPlay || _playback.HasPlayer))
            {
                ScheduleRestart();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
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
            await _presentation.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    private async ValueTask StartCoreAsync(CancellationToken cancellationToken)
    {
        if (State is MediaPlaybackState.Paused or MediaPlaybackState.Completed)
        {
            await _playback.ResumeAsync(cancellationToken);
            RefreshPlaybackSnapshot();
            return;
        }

        HasPresentedFrame = false;
        _presentation.Reset();
        ApplyVideoTransform(allowRestartForNativeSurface: false);
        var options = OpenOptions;
        var output = _presentation.Configure(
            options,
            PresentationMode,
            Stretch);
        _playback.Volume = Volume;
        _playback.IsMuted = IsMuted;
        _playback.PlaybackRate = PlaybackRate;
        _playback.IsLooping = IsLooping;
        await _playback.StartAsync(
            PlayerFactory,
            Source,
            options,
            output,
            cancellationToken);
        RefreshPlaybackSnapshot();
    }

    private async ValueTask StopCoreAsync(CancellationToken cancellationToken)
    {
        await _playback.StopAsync(cancellationToken);
        await _presentation.ReleaseResourcesAsync();
        _presentation.ClearSoftwareFallback();
        HasPresentedFrame = false;
        RefreshPlaybackSnapshot();
    }

    private void CancelPendingRestart() =>
        Interlocked.Exchange(ref _restartCancellation, null)?.Cancel();

    private void OnPlayerStateChanged(object? sender, MediaPlaybackStateChangedEventArgs args) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_disposed)
                {
                    return;
                }
                SetState(args.NewState);
                RefreshPlaybackSnapshot();
                if (args.NewState is MediaPlaybackState.Playing or MediaPlaybackState.Paused or MediaPlaybackState.Buffering)
                {
                    MediaViewRefreshScheduler.Register(_refreshSnapshotAction);
                }
                else
                {
                    MediaViewRefreshScheduler.Unregister(_refreshSnapshotAction);
                }
            },
            DispatcherPriority.Normal);

    private void OnFramePresented()
    {
        if (_disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnFramePresented, DispatcherPriority.Render);
            return;
        }

        if (_disposed || !_playback.HasPlayer)
        {
            return;
        }

        RefreshPlaybackSnapshot();
        if (!HasPresentedFrame)
        {
            HasPresentedFrame = true;
            FirstFramePresented?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshPlaybackSnapshot()
    {
        var diagnostics = _playback.RefreshDiagnostics();
        Diagnostics = diagnostics;
        IsHardwareVideoDecodingActive = diagnostics.IsHardwareVideoDecodingActive;
        VideoDecoderDiagnostics = diagnostics.VideoDecoderDiagnostics;
        Position = _playback.Position;
        Duration = _playback.Duration;
        Capabilities = _playback.Capabilities;
        var streamInfo = _playback.StreamInfo;
        StreamInfo = streamInfo;
        IsRecording = _playback.IsRecording;
        RecordingStatistics = _playback.RecordingStatistics;
        NaturalVideoWidth = streamInfo.VideoWidth;
        NaturalVideoHeight = streamInfo.VideoHeight;
        ApplyVideoTransform(allowRestartForNativeSurface: true);
        var effectiveRate = _playback.PlaybackRate;
        if (Math.Abs(PlaybackRate - effectiveRate) > 0.0001d)
        {
            _syncingPlaybackRate = true;
            try
            {
                SetCurrentValue(PlaybackRateProperty, effectiveRate);
            }
            finally
            {
                _syncingPlaybackRate = false;
            }
        }

        var effectiveLooping = _playback.IsLooping;
        if (IsLooping != effectiveLooping)
        {
            _syncingIsLooping = true;
            try
            {
                SetCurrentValue(IsLoopingProperty, effectiveLooping);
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
            VideoRotation,
            _streamInfo.VideoRotationDegrees);
        var transformPresenceChanged = _presentation.SetVideoTransform(effectiveDegrees, IsMirrored);
        if (allowRestartForNativeSurface &&
            transformPresenceChanged &&
            _presentation.HasVideoTransform &&
            EffectivePresentationMode == MediaVideoPresentationMode.NativeSurface &&
            _attached &&
            (AutoPlay || _playback.HasPlayer))
        {
            ScheduleRestart();
        }
    }

    private void OnPlayerError(object? sender, MediaPlaybackErrorEventArgs args) =>
        Dispatcher.UIThread.Post(() => ReportError(args.Error), DispatcherPriority.Background);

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
                    "Avalonia MediaView FrameReceived subscriber failed: {0}",
                    exception);
            }
        }
    }

    private void OnPresentationFailed(MediaPresentationFailure failure)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(
                () => OnPresentationFailed(failure),
                DispatcherPriority.Normal);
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
            Dispatcher.UIThread.Post(
                () => _ = RestartForPresentationFallbackAsync(),
                DispatcherPriority.Normal);
        }
    }

    private void OnNativeOverlayUnavailable()
    {
        if (_disposed || !_attached || (!AutoPlay && !_playback.HasPlayer))
        {
            return;
        }

        ScheduleRestart();
    }

    private void SetState(MediaPlaybackState state)
    {
        var oldState = State;
        if (oldState == state)
        {
            return;
        }

        State = state;
        PlaybackStateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(oldState, state));
        if (state == MediaPlaybackState.Completed)
        {
            PlaybackCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ReportError(MediaPlaybackError error)
    {
        LastError = error;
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
        Dispatcher.UIThread.Post(
            () => _ = RestartSafelyAsync(request, request.Token),
            DispatcherPriority.Normal);
    }

    private async Task RestartSafelyAsync(
        CancellationTokenSource request,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await StopCoreAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if ((_attached || KeepPlaybackAlive) && Source is not null && PlayerFactory is not null)
            {
                await StartCoreAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReportLifecycleFailure("RestartFailed", exception);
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
            await _presentation.ReleaseResourcesAsync();
            HasPresentedFrame = false;
            if (_attached && Source is not null && PlayerFactory is not null)
            {
                await StartCoreAsync(CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            ReportError(new MediaPlaybackError(
                "PresentationFallbackFailed",
                exception.Message,
                IsRecoverable: false,
                exception));
        }
    }

    private async Task StartSafelyAsync()
    {
        if (_disposed || !_attached || Source is null || PlayerFactory is null)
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

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
