using FrameFlux;
using FrameFlux.FFmpeg;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class FfmpegMediaPlayerTests
{
    [Fact]
    public async Task GenericPlayer_TransitionsAndForwardsRuntimeControls()
    {
        var factory = new FakeMediaSessionFactory();
        await using var player = new FfmpegMediaPlayer(factory);
        var states = new List<MediaPlaybackState>();
        MediaVideoFrame? receivedFrame = null;
        player.StateChanged += (_, args) => states.Add(args.NewState);
        player.FrameReceived += (_, frame) => receivedFrame = frame;

        await player.OpenAsync(
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Shared,
                Network = new MediaNetworkOptions
                {
                    LatencyMode = MediaLatencyMode.Low,
                    Transport = MediaTransport.Tcp
                },
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
                }
            });

        player.Volume = 0.25d;
        player.IsMuted = true;
        await player.PlayAsync();

        var session = Assert.IsType<FakeMediaSession>(factory.LastSession);
        Assert.Equal(0.25d, factory.LastVolume);
        Assert.True(factory.LastIsMuted);
        Assert.Equal(MediaSessionSharingMode.Shared, factory.LastOptions?.SessionSharing);
        Assert.Equal(MediaPlaybackState.Playing, player.State);
        Assert.NotNull(receivedFrame);
        Assert.Equal(MediaPixelFormat.Bgra32, receivedFrame.PixelFormat);

        player.Volume = 0.5d;
        player.IsMuted = false;
        Assert.Equal(0.5d, session.Volume);
        Assert.False(session.IsMuted);
        Assert.NotNull(await player.CaptureSnapshotAsync());

        await player.StopAsync();
        Assert.True(session.Disposed);
        Assert.Contains(MediaPlaybackState.Opening, states);
        Assert.Contains(MediaPlaybackState.Playing, states);
        Assert.Contains(MediaPlaybackState.Stopping, states);
    }

    [Fact]
    public async Task GenericPlayer_RejectsUnsupportedOperationsForLiveSource()
    {
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory());
        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.PauseAsync().AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.SeekAsync(TimeSpan.FromSeconds(1)).AsTask());
        Assert.Throws<NotSupportedException>(() => player.PlaybackRate = 2d);
    }

    [Fact]
    public async Task GenericPlayer_OpensHlsUrlAsLiveSource()
    {
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory());

        await player.OpenAsync(
            MediaSource.Parse("http://173.208.212.130:8181/720p/cctv1.m3u8"));

        Assert.True(player.Capabilities.IsLive);
        Assert.False(player.Capabilities.CanPause);
        Assert.False(player.Capabilities.CanSeek);
        Assert.False(player.Capabilities.CanChangePlaybackRate);
    }

    [Fact]
    public async Task GenericPlayer_OpensHttpMediaFileAsSeekableSource()
    {
        var factory = new FakeMediaSessionFactory { SessionDuration = TimeSpan.FromMinutes(5) };
        await using var player = new FfmpegMediaPlayer(factory);

        await player.OpenAsync(
            MediaSource.Parse("http://example.com/videos/episode1.mp4"),
            new MediaOpenOptions
            {
                SessionSharing = MediaSessionSharingMode.Dedicated
            });

        Assert.False(player.Capabilities.IsLive);
        Assert.True(player.Capabilities.CanPause);
        Assert.True(player.Capabilities.CanSeek);
        Assert.True(player.Capabilities.CanChangePlaybackRate);

        player.PlaybackRate = 1.5d;
        await player.PlayAsync();
        Assert.Equal(1.5d, Assert.IsType<FakeMediaSession>(factory.LastSession).PlaybackRate);
        player.PlaybackRate = 2d;
        Assert.Equal(2d, Assert.IsType<FakeMediaSession>(factory.LastSession).PlaybackRate);
    }

    [Fact]
    public async Task GenericPlayer_DisablesHttpSeekingAfterSeekFailure()
    {
        var factory = new FakeMediaSessionFactory { SessionDuration = TimeSpan.FromMinutes(5) };
        await using var player = new FfmpegMediaPlayer(factory);
        MediaPlaybackError? reportedError = null;
        player.Error += (_, args) => reportedError = args.Error;

        await player.OpenAsync(MediaSource.Parse("https://example.com/video.mp4"));
        await player.PlayAsync();
        var session = Assert.IsType<FakeMediaSession>(factory.LastSession);
        session.SeekException = new ApplicationException("av_seek_frame failed");

        await Assert.ThrowsAsync<ApplicationException>(() =>
            player.SeekAsync(TimeSpan.FromSeconds(10)).AsTask());

        Assert.False(player.Capabilities.CanSeek);
        Assert.NotNull(reportedError);
        Assert.Equal("SeekFailed", reportedError.Code);
        Assert.Equal(TimeSpan.Zero, player.Position);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.SeekAsync(TimeSpan.FromSeconds(20)).AsTask());
    }

    [Fact]
    public async Task GenericPlayer_RejectsWebRtcSignalingEndpoint()
    {
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory());

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.OpenAsync(MediaSource.Parse("https://example.com/whep")).AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.OpenAsync(MediaSource.Parse("https://example.com/stream/whip")).AsTask());
    }

    [Fact]
    public async Task GenericPlayer_OpensAndSeeksLocalFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            var duration = TimeSpan.FromSeconds(10);
            var factory = new FakeMediaSessionFactory { SessionDuration = duration };
            await using var player = new FfmpegMediaPlayer(factory);
            await player.OpenAsync(
                MediaSource.FromFile(path),
                new MediaOpenOptions
                {
                    SessionSharing = MediaSessionSharingMode.Dedicated
                });

            Assert.False(player.Capabilities.IsLive);
            Assert.True(player.Capabilities.CanPause);
            Assert.True(player.Capabilities.CanSeek);
            Assert.True(player.Capabilities.CanChangePlaybackRate);
            Assert.Equal(TimeSpan.Zero, player.Position);
            Assert.Null(player.Duration);

            await player.PlayAsync();
            Assert.Equal(duration, player.Duration);

            var position = TimeSpan.FromSeconds(3);
            player.PlaybackRate = 2d;
            var activeSession = Assert.IsType<FakeMediaSession>(factory.LastSession);
            Assert.Equal(2d, activeSession.PlaybackRate);
            await player.PauseAsync();
            Assert.Equal(MediaPlaybackState.Paused, player.State);
            await player.PlayAsync();
            Assert.Same(activeSession, factory.LastSession);
            Assert.Equal(MediaPlaybackState.Playing, player.State);
            await player.SeekAsync(position);
            var firstSession = Assert.IsType<FakeMediaSession>(factory.LastSession);
            Assert.Equal(position, firstSession.LastSeekPosition);
            Assert.Equal(position, player.Position);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                player.SeekAsync(TimeSpan.FromSeconds(-1)).AsTask());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                player.SeekAsync(duration + TimeSpan.FromTicks(1)).AsTask());

            await player.StopAsync();
            Assert.Equal(position, player.Position);
            Assert.Equal(duration, player.Duration);

            await player.PlayAsync();
            var secondSession = Assert.IsType<FakeMediaSession>(factory.LastSession);
            Assert.NotSame(firstSession, secondSession);
            Assert.Equal(position, secondSession.LastSeekPosition);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GenericPlayer_RejectsMissingLocalFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4");
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory());

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            player.OpenAsync(MediaSource.FromFile(path)).AsTask());
    }

    [Fact]
    public async Task GenericPlayer_RejectsSharedLocalFileSession()
    {
        var path = Path.GetTempFileName();
        try
        {
            await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory());
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                player.OpenAsync(
                    MediaSource.FromFile(path),
                    new MediaOpenOptions
                    {
                        SessionSharing = MediaSessionSharingMode.Shared
                    }).AsTask());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GenericOptions_RejectNegativeLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                ReadTimeout = TimeSpan.FromMilliseconds(-1)
            }
        }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Video = new MediaVideoOptions { MaximumWidth = -1 }
        }.Validate());
    }

    [Fact]
    public async Task GenericPlayer_ForwardsConfiguredVideoOutput()
    {
        var factory = new FakeMediaSessionFactory();
        var output = new FakeVideoOutput();
        await using var player = new FfmpegMediaPlayer(factory) { VideoOutput = output };

        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        Assert.False(player.Capabilities.CanCaptureSnapshots);
        await player.PlayAsync();

        Assert.Same(output, factory.LastVideoOutput);
        Assert.Throws<InvalidOperationException>(() => player.VideoOutput = null);
    }

    [Fact]
    public async Task GenericPlayer_SubscribesToFramesOnlyWhileConsumersExist()
    {
        var factory = new FakeMediaSessionFactory();
        await using var player = new FfmpegMediaPlayer(factory)
        {
            VideoOutput = new FakeVideoOutput(MediaFrameStorageKind.CpuMemory)
        };

        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        await player.PlayAsync();

        var session = Assert.IsType<FakeMediaSession>(factory.LastSession);
        Assert.Equal(0, session.FrameSubscriberCount);

        MediaVideoFrame? receivedFrame = null;
        EventHandler<MediaVideoFrame> handler = (_, frame) => receivedFrame = frame;
        player.FrameReceived += handler;
        Assert.Equal(1, session.FrameSubscriberCount);

        session.EmitFrame();
        Assert.NotNull(receivedFrame);

        player.FrameReceived -= handler;
        Assert.Equal(0, session.FrameSubscriberCount);
    }

    [Fact]
    public async Task GenericPlayer_SupportsOnDemandSnapshotsForGpuCompositionWithoutPerFrameReadback()
    {
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory())
        {
            VideoOutput = new FakeVideoOutput(MediaFrameStorageKind.D3D11Texture)
        };

        await player.OpenAsync(
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
                }
            });

        Assert.True(player.Capabilities.CanCaptureSnapshots);

        await using var session = new FfmpegMediaSession(
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
                }
            },
            volume: 1d,
            isMuted: false,
            videoOutput: new FakeVideoOutput(MediaFrameStorageKind.D3D11Texture),
            openOperationSemaphore: null,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var createOptionsMethod = typeof(FfmpegMediaSession).GetMethod(
            "CreateEngineOptions",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(createOptionsMethod);
        var engineOptions = (FfmpegPlaybackOptions)createOptionsMethod.Invoke(session, null)!;
        Assert.False(engineOptions.CreateSnapshotFrames);

        await player.OpenAsync(
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = MediaSnapshotPolicy.Disabled
                }
            });

        Assert.False(player.Capabilities.CanCaptureSnapshots);
    }

    [Fact]
    public async Task RoutingMediaPlayerFactory_PropagatesPlaybackRate_ValidatesVolume_AndIsolatesSubscribers()
    {
        var vodPlayer = new ConfigurableStubPlayer(canChangePlaybackRate: true);
        var livePlayer = new ConfigurableStubPlayer(canChangePlaybackRate: false);
        var router = new RoutingMediaPlayerFactory(
            fallbackFactory: new DelegatePlayerFactory(() => vodPlayer),
            new MediaPlayerRoute(
                source => source.Uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase),
                new DelegatePlayerFactory(() => livePlayer)));

        await using var player = router.Create();

        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = 1.5d);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = -0.1d);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = double.NaN);

        player.Volume = 0.6d;
        player.IsMuted = true;
        player.PlaybackRate = 1.75d;

        var received = 0;
        player.FrameReceived += (_, _) => throw new InvalidOperationException("bad subscriber");
        player.FrameReceived += (_, _) => received++;

        await player.OpenAsync(MediaSource.Parse("file:///c:/video.mp4"));
        Assert.Equal(0.6d, vodPlayer.Volume);
        Assert.True(vodPlayer.IsMuted);
        Assert.Equal(1.75d, vodPlayer.PlaybackRate);

        vodPlayer.EmitFrame();
        Assert.Equal(1, received);

        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        Assert.Equal(0.6d, livePlayer.Volume);
        Assert.True(livePlayer.IsMuted);
        Assert.Equal(1d, player.PlaybackRate);
        Assert.Equal(1d, livePlayer.PlaybackRate);

        livePlayer.EmitFrame();
        Assert.Equal(2, received);
    }

    [Fact]
    public async Task MediaPlaybackController_ResetsPlaybackRateWhenOpeningLiveSource()
    {
        var livePlayer = new ConfigurableStubPlayer(canChangePlaybackRate: false);
        await using var controller = new FrameFlux.Presentation.MediaPlaybackController();
        controller.PlaybackRate = 2d;

        await controller.StartAsync(
            new DelegatePlayerFactory(() => livePlayer),
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions(),
            new FakeVideoOutput(MediaFrameStorageKind.CpuMemory));

        Assert.Equal(1d, controller.PlaybackRate);
        Assert.Equal(1d, livePlayer.PlaybackRate);
    }

    [Fact]
    public async Task FfmpegMediaPlayer_IsLooping_CompletedReplay_AndStreamInfo_WorkAsExpected()
    {
        var factory = new FakeMediaSessionFactory();
        await using var player = new FfmpegMediaPlayer(factory);

        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        Assert.False(player.Capabilities.CanLoop);
        Assert.Throws<NotSupportedException>(() => player.IsLooping = true);

        var tempFile = Path.GetTempFileName();
        try
        {
            await player.OpenAsync(MediaSource.FromFile(tempFile));
            Assert.True(player.Capabilities.CanLoop);
            player.IsLooping = true;
            Assert.True(player.IsLooping);

            await player.PlayAsync();
            var session = (FakeMediaSession)factory.LastSession!;
            Assert.True(session.IsLooping);
            Assert.Equal(1920, player.StreamInfo.VideoWidth);
            Assert.Equal(1080, player.StreamInfo.VideoHeight);

            session.EmitCompleted();
            Assert.Equal(MediaPlaybackState.Completed, player.State);

            await player.PlayAsync();
            Assert.Equal(TimeSpan.Zero, session.LastSeekPosition);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(0d, 0)]
    [InlineData(90d, 90)]
    [InlineData(-90d, 270)]
    [InlineData(180d, 180)]
    [InlineData(-180d, 180)]
    [InlineData(270d, 270)]
    [InlineData(360d, 0)]
    [InlineData(double.NaN, 0)]
    public void FFmpegAbi_NormalizeRotationDegrees_MapsAnglesToRightAngles(double input, int expected)
    {
        Assert.Equal(expected, FFmpegAbi.NormalizeRotationDegrees(input));
    }

    [Fact]
    public void MediaPresentationPolicy_NativeSurfaceWithVideoTransform_FallsBackToGpuComposition()
    {
        var plan = FrameFlux.Presentation.MediaPresentationPolicy.Resolve(
            MediaVideoPresentationMode.NativeSurface,
            new MediaOpenOptions(),
            gpuCompositionAvailable: true,
            nativeSurfaceAvailable: true,
            hasOverlay: false,
            nativeOverlaySupported: true,
            requiresVideoTransform: true);

        Assert.Equal(MediaVideoPresentationMode.GpuComposition, plan.EffectiveMode);
        Assert.True(plan.IsFallback);
        Assert.Contains("rotation/mirroring", plan.Diagnostics, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(90, FrameFlux.Presentation.MediaPresentationPolicy.ResolveEffectiveRotationDegrees(MediaVideoRotation.Auto, 90));
        Assert.Equal(270, FrameFlux.Presentation.MediaPresentationPolicy.ResolveEffectiveRotationDegrees(MediaVideoRotation.Degrees270, 90));
        Assert.Equal(0, FrameFlux.Presentation.MediaPresentationPolicy.ResolveEffectiveRotationDegrees(MediaVideoRotation.Degrees0, 180));
    }

    [Fact]
    public async Task GenericPlayer_KeepsSnapshotsWhenRequestedGpuModeFallsBackToSoftware()
    {
        await using var player = new FfmpegMediaPlayer(new FakeMediaSessionFactory())
        {
            VideoOutput = new FakeVideoOutput(MediaFrameStorageKind.CpuMemory)
        };

        await player.OpenAsync(
            MediaSource.Parse("rtsp://camera/live"),
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
                }
            });

        Assert.True(player.Capabilities.CanCaptureSnapshots);
    }

    [Fact]
    public async Task GenericPlayer_DisposesSessionWhenStopFails()
    {
        var factory = new FakeMediaSessionFactory();
        await using var player = new FfmpegMediaPlayer(factory);
        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        await player.PlayAsync();
        var session = Assert.IsType<FakeMediaSession>(factory.LastSession);
        var expected = new InvalidOperationException("Stop failed.");
        session.StopException = expected;

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => player.StopAsync().AsTask());

        Assert.Same(expected, actual);
        Assert.True(session.Disposed);
        Assert.Equal(MediaPlaybackState.Stopped, player.State);
    }

    [Fact]
    public async Task GenericPlayer_ContinuesNotifyingAfterSubscriberFailure()
    {
        var factory = new FakeMediaSessionFactory();
        await using var player = new FfmpegMediaPlayer(factory);
        var stateNotifications = 0;
        var frameNotifications = 0;
        var errorNotifications = 0;
        player.StateChanged += (_, _) => throw new InvalidOperationException("State subscriber failed.");
        player.StateChanged += (_, _) => stateNotifications++;
        player.FrameReceived += (_, _) => throw new InvalidOperationException("Frame subscriber failed.");
        player.FrameReceived += (_, _) => frameNotifications++;
        player.Error += (_, _) => throw new InvalidOperationException("Error subscriber failed.");
        player.Error += (_, _) => errorNotifications++;

        await player.OpenAsync(MediaSource.Parse("rtsp://camera/live"));
        await player.PlayAsync();
        var session = Assert.IsType<FakeMediaSession>(factory.LastSession);
        session.EmitError();

        Assert.True(stateNotifications > 0);
        Assert.Equal(1, frameNotifications);
        Assert.Equal(1, errorNotifications);
    }

    [Theory]
    [InlineData(MediaFrameStorageKind.D3D11Texture, true)]
    [InlineData(MediaFrameStorageKind.CpuMemory, false)]
    public void Session_ResolvesOutputStorageToFrameDeliveryMode(
        MediaFrameStorageKind storageKind,
        bool expectsD3D11Textures)
    {
        var deliveryMode = FfmpegMediaSession.ResolveFrameDeliveryMode(
            new FakeVideoOutput(storageKind));

        Assert.Equal(
            expectsD3D11Textures,
            deliveryMode == FfmpegFrameDeliveryMode.D3D11Texture);
    }

    [Fact]
    public void Session_ResolvesDmaBufOutputToDmaBufDelivery()
    {
        var deliveryMode = FfmpegMediaSession.ResolveFrameDeliveryMode(
            new FakeVideoOutput(MediaFrameStorageKind.DmaBuf));

        Assert.Equal(FfmpegFrameDeliveryMode.DmaBuf, deliveryMode);
    }

    private sealed class FakeMediaSessionFactory : IFfmpegMediaSessionFactory
    {
        internal IFfmpegMediaSession? LastSession { get; private set; }
        internal MediaOpenOptions? LastOptions { get; private set; }
        internal TimeSpan? SessionDuration { get; set; }
        internal double LastVolume { get; private set; }
        internal bool LastIsMuted { get; private set; }
        internal IMediaVideoOutput? LastVideoOutput { get; private set; }

        public IFfmpegMediaSession Create(
            MediaSource source,
            MediaOpenOptions options,
            double volume,
            bool isMuted,
            IMediaVideoOutput? videoOutput)
        {
            LastOptions = options;
            LastVolume = volume;
            LastIsMuted = isMuted;
            LastVideoOutput = videoOutput;
            LastSession = new FakeMediaSession(source, options, volume, isMuted)
            {
                Duration = SessionDuration
            };
            return LastSession;
        }
    }

    private sealed class FakeMediaSession(
        MediaSource source,
        MediaOpenOptions options,
        double volume,
        bool isMuted) : IFfmpegMediaSession
    {
        public MediaSource Source { get; } = source;
        public MediaOpenOptions Options { get; } = options;
        public MediaPlaybackState State { get; private set; } = MediaPlaybackState.Idle;
        public MediaDiagnostics Diagnostics { get; } = new(false, "Test", 1, 2, 3, null);
        public double Volume { get; set; } = volume;
        public double PlaybackRate { get; set; } = 1d;
        public bool IsMuted { get; set; } = isMuted;
        public TimeSpan Position { get; private set; }
        public TimeSpan? Duration { get; init; }
        internal TimeSpan? LastSeekPosition { get; private set; }
        internal bool Disposed { get; private set; }
        internal Exception? StopException { get; set; }
        internal Exception? SeekException { get; set; }
        internal int FrameSubscriberCount =>
            _frameReceived?.GetInvocationList().Length ?? 0;
        private EventHandler<MediaVideoFrame>? _frameReceived;

        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error;
        public event EventHandler<MediaVideoFrame>? FrameReceived
        {
            add
            {
                _frameReceived += value;
            }
            remove
            {
                _frameReceived -= value;
            }
        }

        public ValueTask StartAsync(CancellationToken cancellationToken = default)
        {
            TransitionTo(MediaPlaybackState.Opening);
            TransitionTo(MediaPlaybackState.Playing);
            EmitFrame();
            return ValueTask.CompletedTask;
        }

        internal void EmitFrame() =>
            _frameReceived?.Invoke(this, new MediaVideoFrame(
                new byte[16], 2, 2, 8, MediaPixelFormat.Bgra32, 1, DateTimeOffset.UtcNow));

        internal void EmitError() =>
            Error?.Invoke(this, new MediaPlaybackErrorEventArgs(new MediaPlaybackError(
                "Test",
                "Test error.",
                IsRecoverable: true,
                Exception: null)));

        public bool IsLooping { get; set; }

        public MediaStreamInfo StreamInfo => new(1920, 1080, 30d, "h264", "aac", 48000, 2, 0);

        internal void EmitCompleted() => TransitionTo(MediaPlaybackState.Completed);

        public ValueTask SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
        {
            TransitionTo(paused ? MediaPlaybackState.Paused : MediaPlaybackState.Playing);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            if (StopException is not null)
            {
                return ValueTask.FromException(StopException);
            }

            TransitionTo(MediaPlaybackState.Stopped);
            return ValueTask.CompletedTask;
        }

        public ValueTask SeekAsync(
            TimeSpan position,
            CancellationToken cancellationToken = default)
        {
            if (SeekException is not null)
            {
                return ValueTask.FromException(SeekException);
            }
            Position = position;
            LastSeekPosition = position;
            return ValueTask.CompletedTask;
        }

        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<MediaSnapshot?>(new MediaSnapshot(
                new byte[16], 2, 2, 8, MediaPixelFormat.Bgra32, DateTimeOffset.UtcNow));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private void TransitionTo(MediaPlaybackState state)
        {
            var oldState = State;
            State = state;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(oldState, state));
        }
    }

    private sealed class FakeVideoOutput : IMediaVideoOutput
    {
        internal FakeVideoOutput(
            MediaFrameStorageKind preferredFrameStorage = MediaFrameStorageKind.D3D11Texture)
        {
            PreferredFrameStorage = preferredFrameStorage;
        }

        public MediaFrameStorageKind PreferredFrameStorage { get; }
        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) => true;
        public bool TryPresent(IMediaFrameLease frame)
        {
            frame.Dispose();
            return true;
        }
    }

    private sealed class DelegatePlayerFactory : IMediaPlayerFactory
    {
        private readonly Func<IMediaPlayer> _create;

        internal DelegatePlayerFactory(Func<IMediaPlayer> create) => _create = create;

        public IMediaPlayer Create() => _create();
    }

    private sealed class ConfigurableStubPlayer : IMediaPlayer
    {
        private double _playbackRate = 1d;

        internal ConfigurableStubPlayer(bool canChangePlaybackRate)
        {
            Capabilities = new MediaCapabilities(
                IsLive: !canChangePlaybackRate,
                CanPause: canChangePlaybackRate,
                CanSeek: canChangePlaybackRate,
                CanChangePlaybackRate: canChangePlaybackRate,
                CanCaptureSnapshots: true);
        }

        public MediaSource? Source { get; private set; }
        public MediaOpenOptions Options { get; private set; } = new();
        public MediaPlaybackState State { get; private set; } = MediaPlaybackState.Idle;
        public MediaCapabilities Capabilities { get; }
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public double PlaybackRate
        {
            get => _playbackRate;
            set
            {
                if (!Capabilities.CanChangePlaybackRate && Math.Abs(value - 1d) > 0.0001d)
                {
                    throw new NotSupportedException("Playback rate changes are not supported.");
                }

                _playbackRate = value;
            }
        }
        public IMediaVideoOutput? VideoOutput { get; set; }
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan? Duration => null;
        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error
        {
            add { }
            remove { }
        }
        public event EventHandler<MediaVideoFrame>? FrameReceived;

        public ValueTask OpenAsync(MediaSource source, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
        {
            Source = source;
            Options = options ?? new MediaOpenOptions();
            SetState(MediaPlaybackState.Ready);
            return ValueTask.CompletedTask;
        }

        public ValueTask PlayAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Playing);
            return ValueTask.CompletedTask;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Paused);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Stopped);
            return ValueTask.CompletedTask;
        }

        public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<MediaSnapshot?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal void EmitFrame() =>
            FrameReceived?.Invoke(this, new MediaVideoFrame(
                new byte[16], 2, 2, 8, MediaPixelFormat.Bgra32, 1, DateTimeOffset.UtcNow));

        private void SetState(MediaPlaybackState next)
        {
            var prev = State;
            State = next;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(prev, next));
        }
    }
}
