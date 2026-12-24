using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FrameFlux.Presentation;

namespace FrameFlux.Wpf;

public sealed class MediaView : Grid, IAsyncDisposable
{
    private static readonly DependencyPropertyKey PositionPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(Position),
            typeof(TimeSpan),
            typeof(MediaView),
            new FrameworkPropertyMetadata(TimeSpan.Zero));

    private static readonly DependencyPropertyKey DurationPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(Duration),
            typeof(TimeSpan?),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null));

    private static readonly DependencyPropertyKey CapabilitiesPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(Capabilities),
            typeof(MediaCapabilities),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaCapabilities.None));

    private static readonly DependencyPropertyKey DiagnosticsPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(Diagnostics),
            typeof(MediaDiagnostics),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaDiagnostics.Empty));

    private static readonly DependencyPropertyKey StreamInfoPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(StreamInfo),
            typeof(MediaStreamInfo),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaStreamInfo.Empty));

    private static readonly DependencyPropertyKey IsRecordingPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsRecording),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(false));

    private static readonly DependencyPropertyKey RecordingStatisticsPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(RecordingStatistics),
            typeof(MediaRecordingStatistics),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaRecordingStatistics.Empty));

    private static readonly DependencyPropertyKey NaturalVideoWidthPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(NaturalVideoWidth),
            typeof(int),
            typeof(MediaView),
            new FrameworkPropertyMetadata(0));

    private static readonly DependencyPropertyKey NaturalVideoHeightPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(NaturalVideoHeight),
            typeof(int),
            typeof(MediaView),
            new FrameworkPropertyMetadata(0));

    private static readonly DependencyPropertyKey StatePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(State),
            typeof(MediaPlaybackState),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaPlaybackState.Idle));

    private static readonly DependencyPropertyKey LastErrorPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(LastError),
            typeof(MediaPlaybackError),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null));

    private static readonly DependencyPropertyKey IsHardwareVideoDecodingActivePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsHardwareVideoDecodingActive),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(false));

    private static readonly DependencyPropertyKey VideoDecoderDiagnosticsPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(VideoDecoderDiagnostics),
            typeof(string),
            typeof(MediaView),
            new FrameworkPropertyMetadata("Not started"));

    private static readonly DependencyPropertyKey EffectivePresentationModePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(EffectivePresentationMode),
            typeof(MediaVideoPresentationMode?),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null));

    private static readonly DependencyPropertyKey PresentationDiagnosticsPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(PresentationDiagnostics),
            typeof(string),
            typeof(MediaView),
            new FrameworkPropertyMetadata(MediaPresentationPolicy.DefaultDiagnostics));

    private static readonly DependencyPropertyKey HasPresentedFramePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(HasPresentedFrame),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(
            nameof(Source),
            typeof(MediaSource),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null, OnRestartPropertyChanged));

    public static readonly DependencyProperty OpenOptionsProperty =
        DependencyProperty.Register(
            nameof(OpenOptions),
            typeof(MediaOpenOptions),
            typeof(MediaView),
            new FrameworkPropertyMetadata(new MediaOpenOptions(), OnRestartPropertyChanged),
            value => value is MediaOpenOptions);

    public static readonly DependencyProperty PresentationModeProperty =
        DependencyProperty.Register(
            nameof(PresentationMode),
            typeof(MediaVideoPresentationMode),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                MediaVideoPresentationMode.Automatic,
                OnRestartPropertyChanged));

    public static readonly DependencyProperty PlayerFactoryProperty =
        DependencyProperty.Register(
            nameof(PlayerFactory),
            typeof(IMediaPlayerFactory),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null, OnRestartPropertyChanged));

    public static readonly DependencyProperty AutoPlayProperty =
        DependencyProperty.Register(
            nameof(AutoPlay),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(true, OnAutoPlayChanged));

    public static readonly DependencyProperty KeepPlaybackAliveProperty =
        DependencyProperty.Register(
            nameof(KeepPlaybackAlive),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty VolumeProperty =
        DependencyProperty.Register(
            nameof(Volume),
            typeof(double),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                1d,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnVolumeChanged,
                CoerceVolume));

    public static readonly DependencyProperty IsMutedProperty =
        DependencyProperty.Register(
            nameof(IsMuted),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                false,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnIsMutedChanged));

    public static readonly DependencyProperty PlaybackRateProperty =
        DependencyProperty.Register(
            nameof(PlaybackRate),
            typeof(double),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                1d,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnPlaybackRateChanged),
            IsValidPlaybackRate);

    public static readonly DependencyProperty IsLoopingProperty =
        DependencyProperty.Register(
            nameof(IsLooping),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                false,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnIsLoopingChanged));

    public static readonly DependencyProperty VideoRotationProperty =
        DependencyProperty.Register(
            nameof(VideoRotation),
            typeof(MediaVideoRotation),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                MediaVideoRotation.Auto,
                OnVideoTransformChanged));

    public static readonly DependencyProperty IsMirroredProperty =
        DependencyProperty.Register(
            nameof(IsMirrored),
            typeof(bool),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                false,
                OnVideoTransformChanged));

    public static readonly DependencyProperty StretchProperty =
        DependencyProperty.Register(
            nameof(Stretch),
            typeof(Stretch),
            typeof(MediaView),
            new FrameworkPropertyMetadata(
                Stretch.Uniform,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnStretchChanged));

    public static readonly DependencyProperty OverlayProperty =
        DependencyProperty.Register(
            nameof(Overlay),
            typeof(UIElement),
            typeof(MediaView),
            new FrameworkPropertyMetadata(null, OnOverlayChanged));

    public static readonly DependencyProperty PositionProperty = PositionPropertyKey.DependencyProperty;

    public static readonly DependencyProperty DurationProperty = DurationPropertyKey.DependencyProperty;

    public static readonly DependencyProperty CapabilitiesProperty = CapabilitiesPropertyKey.DependencyProperty;

    public static readonly DependencyProperty DiagnosticsProperty = DiagnosticsPropertyKey.DependencyProperty;

    public static readonly DependencyProperty StreamInfoProperty = StreamInfoPropertyKey.DependencyProperty;

    public static readonly DependencyProperty IsRecordingProperty = IsRecordingPropertyKey.DependencyProperty;

    public static readonly DependencyProperty RecordingStatisticsProperty = RecordingStatisticsPropertyKey.DependencyProperty;

    public static readonly DependencyProperty NaturalVideoWidthProperty = NaturalVideoWidthPropertyKey.DependencyProperty;

    public static readonly DependencyProperty NaturalVideoHeightProperty = NaturalVideoHeightPropertyKey.DependencyProperty;

    public static readonly DependencyProperty StateProperty = StatePropertyKey.DependencyProperty;

    public static readonly DependencyProperty LastErrorProperty = LastErrorPropertyKey.DependencyProperty;

    public static readonly DependencyProperty IsHardwareVideoDecodingActiveProperty =
        IsHardwareVideoDecodingActivePropertyKey.DependencyProperty;

    public static readonly DependencyProperty VideoDecoderDiagnosticsProperty =
        VideoDecoderDiagnosticsPropertyKey.DependencyProperty;

    public static readonly DependencyProperty EffectivePresentationModeProperty =
        EffectivePresentationModePropertyKey.DependencyProperty;

    public static readonly DependencyProperty PresentationDiagnosticsProperty =
        PresentationDiagnosticsPropertyKey.DependencyProperty;

    public static readonly DependencyProperty HasPresentedFrameProperty =
        HasPresentedFramePropertyKey.DependencyProperty;

    private readonly MediaPlaybackController _playback = new();
    private readonly Grid _videoSurfaceHost = new();
    private readonly Action _refreshSnapshotAction;
    private readonly MediaPresentationCoordinator _presentation;
    private EventHandler<MediaVideoFrame>? _frameReceived;
    private CancellationTokenSource? _restartCancellation;
    private bool _presentationReady;
    private bool _hasOverlayChildren;
    private bool _syncingPlaybackRate;
    private bool _syncingIsLooping;
    private bool _isLoaded;
    private bool _disposed;

    public MediaView()
    {
        _refreshSnapshotAction = RefreshPlaybackSnapshot;
        _playback.StateChanged += OnPlayerStateChanged;
        _playback.Error += OnPlayerError;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SnapsToDevicePixels = true;
        Background = Brushes.Black;
        AddVisualChild(_videoSurfaceHost);
        _presentation = new MediaPresentationCoordinator(
            this,
            _videoSurfaceHost,
            mode => SetValue(EffectivePresentationModePropertyKey, mode),
            diagnostics => SetValue(PresentationDiagnosticsPropertyKey, diagnostics),
            OnPresentationFailed,
            OnFramePresented,
            OnNativeOverlayUnavailable);
        _presentation.SetStretch(Stretch);
        _hasOverlayChildren = _presentation.HasOverlayChildren();
        _presentationReady = true;
    }

    public MediaSource? Source
    {
        get => (MediaSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public MediaOpenOptions OpenOptions
    {
        get => (MediaOpenOptions)GetValue(OpenOptionsProperty);
        set => SetValue(OpenOptionsProperty, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public MediaVideoPresentationMode PresentationMode
    {
        get => (MediaVideoPresentationMode)GetValue(PresentationModeProperty);
        set => SetValue(PresentationModeProperty, value);
    }

    public IMediaPlayerFactory? PlayerFactory
    {
        get => (IMediaPlayerFactory?)GetValue(PlayerFactoryProperty);
        set => SetValue(PlayerFactoryProperty, value);
    }

    public bool AutoPlay
    {
        get => (bool)GetValue(AutoPlayProperty);
        set => SetValue(AutoPlayProperty, value);
    }

    public bool KeepPlaybackAlive
    {
        get => (bool)GetValue(KeepPlaybackAliveProperty);
        set => SetValue(KeepPlaybackAliveProperty, value);
    }

    public double Volume
    {
        get => (double)GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, value);
    }

    public bool IsMuted
    {
        get => (bool)GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public double PlaybackRate
    {
        get => (double)GetValue(PlaybackRateProperty);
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
        get => (bool)GetValue(IsLoopingProperty);
        set => SetValue(IsLoopingProperty, value);
    }

    public MediaVideoRotation VideoRotation
    {
        get => (MediaVideoRotation)GetValue(VideoRotationProperty);
        set => SetValue(VideoRotationProperty, value);
    }

    public bool IsMirrored
    {
        get => (bool)GetValue(IsMirroredProperty);
        set => SetValue(IsMirroredProperty, value);
    }

    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public UIElement? Overlay
    {
        get => (UIElement?)GetValue(OverlayProperty);
        set => SetValue(OverlayProperty, value);
    }

    public TimeSpan Position => (TimeSpan)GetValue(PositionProperty);

    public TimeSpan? Duration => (TimeSpan?)GetValue(DurationProperty);

    public MediaCapabilities Capabilities => (MediaCapabilities)GetValue(CapabilitiesProperty);

    public MediaDiagnostics Diagnostics => (MediaDiagnostics)GetValue(DiagnosticsProperty);

    public MediaStreamInfo StreamInfo => (MediaStreamInfo)GetValue(StreamInfoProperty);

    public bool IsRecording => (bool)GetValue(IsRecordingProperty);

    public MediaRecordingStatistics RecordingStatistics =>
        (MediaRecordingStatistics)GetValue(RecordingStatisticsProperty);

    public int NaturalVideoWidth => (int)GetValue(NaturalVideoWidthProperty);

    public int NaturalVideoHeight => (int)GetValue(NaturalVideoHeightProperty);

    public MediaPlaybackState State => (MediaPlaybackState)GetValue(StateProperty);

    public MediaPlaybackError? LastError => (MediaPlaybackError?)GetValue(LastErrorProperty);

    public bool IsHardwareVideoDecodingActive =>
        (bool)GetValue(IsHardwareVideoDecodingActiveProperty);

    public string VideoDecoderDiagnostics => (string)GetValue(VideoDecoderDiagnosticsProperty);

    public MediaVideoPresentationMode? EffectivePresentationMode =>
        (MediaVideoPresentationMode?)GetValue(EffectivePresentationModeProperty);

    public string PresentationDiagnostics => (string)GetValue(PresentationDiagnosticsProperty);

    public bool HasPresentedFrame => (bool)GetValue(HasPresentedFrameProperty);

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
        VerifyAccess();
        ThrowIfDisposed();
        CancelPendingRestart();
        await StartCoreAsync(cancellationToken);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        VerifyAccess();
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
        if (!_disposed && CheckAccess())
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
        if (!_disposed && CheckAccess())
        {
            RefreshPlaybackSnapshot();
        }
    }

    public async ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default)
    {
        var statistics = await _playback.StopRecordingAsync(cancellationToken);
        if (!_disposed && CheckAccess())
        {
            RefreshPlaybackSnapshot();
        }

        return statistics;
    }

    public async ValueTask DisposeAsync()
    {
        VerifyAccess();
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        MediaViewRefreshScheduler.Unregister(Dispatcher, _refreshSnapshotAction);
        CancelPendingRestart();
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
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
            try
            {
                _presentation.Reset();
            }
            finally
            {
                _presentation.Dispose();
            }
        }

        GC.SuppressFinalize(this);
    }

    protected override int VisualChildrenCount => base.VisualChildrenCount + 1;

    protected override Visual GetVisualChild(int index)
    {
        if (index == 0)
        {
            return _videoSurfaceHost;
        }

        return base.GetVisualChild(index - 1);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        _videoSurfaceHost.Measure(constraint);
        var baseDesired = base.MeasureOverride(constraint);
        return new Size(
            Math.Max(_videoSurfaceHost.DesiredSize.Width, baseDesired.Width),
            Math.Max(_videoSurfaceHost.DesiredSize.Height, baseDesired.Height));
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        _videoSurfaceHost.Arrange(new Rect(arrangeSize));
        return base.ArrangeOverride(arrangeSize);
    }

    protected override void OnVisualChildrenChanged(
        DependencyObject visualAdded,
        DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        if (!_presentationReady || _disposed || _presentation.IsReparentingOverlays)
        {
            return;
        }

        _presentation.SyncOverlayChildren();
        HandleOverlayPresenceChange();
    }

    private void HandleOverlayPresenceChange()
    {
        var hasOverlayChildren = _presentation.HasOverlayChildren();
        if (_hasOverlayChildren == hasOverlayChildren)
        {
            return;
        }

        _hasOverlayChildren = hasOverlayChildren;
        if (_isLoaded &&
            MediaPresentationPolicy.RequiresOverlayReconfiguration(
                PresentationMode,
                EffectivePresentationMode,
                _presentation.IsNativeOverlaySupported) &&
            (AutoPlay || _playback.HasPlayer))
        {
            _presentation.ClearSoftwareFallback();
            ScheduleRestart();
        }
    }

    private static void OnRestartPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (args.Property == OpenOptionsProperty && Equals(args.OldValue, args.NewValue))
        {
            return;
        }

        view._presentation.ClearSoftwareFallback();
        if (!view._disposed &&
            view._isLoaded &&
            (view.AutoPlay || view._playback.HasPlayer))
        {
            view.ScheduleRestart();
        }
    }

    private static void OnAutoPlayChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (!view._disposed &&
            view._isLoaded &&
            (bool)args.NewValue &&
            view.Source is not null &&
            view.PlayerFactory is not null)
        {
            _ = view.StartSafelyAsync();
        }
    }

    private static void OnVolumeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        view._playback.Volume = (double)args.NewValue;
    }

    private static object CoerceVolume(DependencyObject sender, object baseValue) =>
        baseValue is double volume && double.IsFinite(volume)
            ? Math.Clamp(volume, 0d, 1d)
            : 0d;

    private static void OnIsMutedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        view._playback.IsMuted = (bool)args.NewValue;
    }

    private static void OnPlaybackRateChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (!view._syncingPlaybackRate)
        {
            view._playback.PlaybackRate = (double)args.NewValue;
        }
    }

    private static void OnIsLoopingChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (!view._syncingIsLooping)
        {
            view._playback.IsLooping = (bool)args.NewValue;
        }
    }

    private static void OnVideoTransformChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (view._presentationReady && !view._disposed)
        {
            view.ApplyVideoTransform(allowRestartForNativeSurface: true);
        }
    }

    private static bool IsValidPlaybackRate(object value) =>
        value is double rate && double.IsFinite(rate) && rate is >= 0.25d and <= 4d;

    private static void OnStretchChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        view._presentation.SetStretch((Stretch)args.NewValue);
    }

    private static void OnOverlayChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MediaView)sender;
        if (!view._presentationReady || view._disposed)
        {
            return;
        }

        view._presentation.SetOverlay(args.NewValue as UIElement);
        view.HandleOverlayPresenceChange();
    }

    private async ValueTask StartCoreAsync(CancellationToken cancellationToken)
    {
        if (State is MediaPlaybackState.Paused or MediaPlaybackState.Completed)
        {
            await _playback.ResumeAsync(cancellationToken);
            RefreshPlaybackSnapshot();
            return;
        }

        SetValue(HasPresentedFramePropertyKey, false);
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
        _presentation.Reset();
        _presentation.ClearSoftwareFallback();
        SetValue(HasPresentedFramePropertyKey, false);
        RefreshPlaybackSnapshot();
    }

    private void CancelPendingRestart() =>
        Interlocked.Exchange(ref _restartCancellation, null)?.Cancel();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _isLoaded = true;
        _presentation.OnLoaded();
        if (AutoPlay && Source is not null && PlayerFactory is not null)
        {
            _ = StartSafelyAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _isLoaded = false;
        _presentation.OnUnloaded();
        if (!KeepPlaybackAlive)
        {
            _ = StopSafelyAsync();
        }
    }

    private void ScheduleRestart()
    {
        var request = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _restartCancellation, request);
        previous?.Cancel();
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Normal,
            new Action(() => _ = RestartSafelyAsync(request, request.Token)));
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
            if ((_isLoaded || KeepPlaybackAlive) && Source is not null && PlayerFactory is not null)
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

    private async Task StartSafelyAsync()
    {
        if (_disposed || !_isLoaded || Source is null || PlayerFactory is null)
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
            ReportError(new MediaPlaybackError(
                "StopFailed",
                exception.Message,
                IsRecoverable: true,
                exception));
        }
    }

    private void OnPlayerStateChanged(object? sender, MediaPlaybackStateChangedEventArgs args) =>
        Dispatcher.BeginInvoke(
            DispatcherPriority.DataBind,
            new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }
                RefreshPlaybackSnapshot();
                SetState(args.NewState);
                if (args.NewState is MediaPlaybackState.Playing or MediaPlaybackState.Paused or MediaPlaybackState.Buffering)
                {
                    MediaViewRefreshScheduler.Register(Dispatcher, _refreshSnapshotAction);
                }
                else
                {
                    MediaViewRefreshScheduler.Unregister(Dispatcher, _refreshSnapshotAction);
                }
            }));

    private void OnFramePresented()
    {
        if (_disposed)
        {
            return;
        }

        if (!CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Render,
                new Action(OnFramePresented));
            return;
        }

        if (_disposed || !_playback.HasPlayer)
        {
            return;
        }

        RefreshPlaybackSnapshot();
        if (!HasPresentedFrame)
        {
            SetValue(HasPresentedFramePropertyKey, true);
            FirstFramePresented?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshPlaybackSnapshot()
    {
        var diagnostics = _playback.RefreshDiagnostics();
        SetValue(DiagnosticsPropertyKey, diagnostics);
        SetValue(
            IsHardwareVideoDecodingActivePropertyKey,
            diagnostics.IsHardwareVideoDecodingActive);
        SetValue(
            VideoDecoderDiagnosticsPropertyKey,
            diagnostics.VideoDecoderDiagnostics);
        SetValue(PositionPropertyKey, _playback.Position);
        SetValue(DurationPropertyKey, _playback.Duration);
        SetValue(CapabilitiesPropertyKey, _playback.Capabilities);
        var streamInfo = _playback.StreamInfo;
        SetValue(StreamInfoPropertyKey, streamInfo);
        SetValue(IsRecordingPropertyKey, _playback.IsRecording);
        SetValue(RecordingStatisticsPropertyKey, _playback.RecordingStatistics);
        SetValue(NaturalVideoWidthPropertyKey, streamInfo.VideoWidth);
        SetValue(NaturalVideoHeightPropertyKey, streamInfo.VideoHeight);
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
            StreamInfo.VideoRotationDegrees);
        var transformPresenceChanged = _presentation.SetVideoTransform(effectiveDegrees, IsMirrored);
        if (allowRestartForNativeSurface &&
            transformPresenceChanged &&
            _presentation.HasVideoTransform &&
            EffectivePresentationMode == MediaVideoPresentationMode.NativeSurface &&
            _isLoaded &&
            (AutoPlay || _playback.HasPlayer))
        {
            ScheduleRestart();
        }
    }

    private void OnPlayerError(object? sender, MediaPlaybackErrorEventArgs args) =>
        Dispatcher.BeginInvoke(
            DispatcherPriority.DataBind,
            new Action(() =>
            {
                ReportError(args.Error);
            }));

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
                    "WPF MediaView FrameReceived subscriber failed: {0}",
                    exception);
            }
        }
    }

    private void OnPresentationFailed(MediaPresentationFailure failure)
    {
        if (!CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => OnPresentationFailed(failure)));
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
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => _ = RestartForPresentationFallbackAsync()));
        }
    }

    private void OnNativeOverlayUnavailable()
    {
        if (_disposed || !_isLoaded || (!AutoPlay && !_playback.HasPlayer))
        {
            return;
        }

        ScheduleRestart();
    }

    private async Task RestartForPresentationFallbackAsync()
    {
        try
        {
            await _playback.StopAsync();
            _presentation.Reset();
            SetValue(HasPresentedFramePropertyKey, false);
            if (_isLoaded && Source is not null && PlayerFactory is not null)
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

    private void SetState(MediaPlaybackState state)
    {
        var oldState = State;
        if (oldState == state)
        {
            return;
        }

        SetValue(StatePropertyKey, state);
        PlaybackStateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(oldState, state));
        if (state == MediaPlaybackState.Completed)
        {
            PlaybackCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ReportError(MediaPlaybackError error)
    {
        SetValue(LastErrorPropertyKey, error);
        if (!error.IsRecoverable)
        {
            SetState(MediaPlaybackState.Faulted);
        }

        PlaybackError?.Invoke(this, new MediaPlaybackErrorEventArgs(error));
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

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(MediaView));
        }
    }
}
