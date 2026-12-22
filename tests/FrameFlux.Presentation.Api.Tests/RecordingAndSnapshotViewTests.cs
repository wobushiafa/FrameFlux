using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using AvaloniaMediaView = FrameFlux.Avalonia.MediaView;
using WpfMediaView = FrameFlux.Wpf.MediaView;

namespace FrameFlux.Presentation.Api.Tests;

public sealed class RecordingAndSnapshotViewTests
{
    [Fact]
    public void WpfMediaView_SavesSnapshotAndTracksRecordingState()
    {
        Exception? failure = null;
        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_WpfViewRec_" + Guid.NewGuid().ToString("N"));
        var thread = new Thread(() =>
        {
            try
            {
                var stub = new StubRecordingPlayer();
                var view = new WpfMediaView
                {
                    AutoPlay = false,
                    PlayerFactory = new StubPlayerFactory(stub),
                    Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                    OpenOptions = new MediaOpenOptions
                    {
                        Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
                    }
                };

                Assert.False(view.IsRecording);
                Assert.Equal(MediaRecordingStatistics.Empty, view.RecordingStatistics);
                Assert.False(view.SaveSnapshotAsync(Path.Combine(tempDir, "before.png")).AsTask().GetAwaiter().GetResult());

                view.StartAsync().AsTask().GetAwaiter().GetResult();

                var pngPath = Path.Combine(tempDir, "shot.png");
                Assert.True(view.SaveSnapshotAsync(pngPath).AsTask().GetAwaiter().GetResult());
                Assert.True(File.Exists(pngPath));
                Assert.Equal([137, 80, 78, 71], File.ReadAllBytes(pngPath)[..4]);

                var mp4Path = Path.Combine(tempDir, "clip.mp4");
                view.StartRecordingAsync(new MediaRecordingOptions { OutputPath = mp4Path }).AsTask().GetAwaiter().GetResult();
                Assert.True(view.IsRecording);
                Assert.Equal(mp4Path, view.RecordingStatistics.OutputPath);

                var finalStats = view.StopRecordingAsync().AsTask().GetAwaiter().GetResult();
                Assert.False(view.IsRecording);
                Assert.False(finalStats.IsRecording);
                Assert.Equal(15, finalStats.VideoFramesWritten);

                view.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try
        {
            if (failure is not null)
            {
                throw failure;
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AvaloniaMediaView_DeclaresRecordingPropertiesAndMethods()
    {
        Assert.NotNull(AvaloniaMediaView.IsRecordingProperty);
        Assert.NotNull(AvaloniaMediaView.RecordingStatisticsProperty);
        Assert.NotNull(typeof(AvaloniaMediaView).GetMethod(nameof(AvaloniaMediaView.StartRecordingAsync)));
        Assert.NotNull(typeof(AvaloniaMediaView).GetMethod(nameof(AvaloniaMediaView.StopRecordingAsync)));
        Assert.NotNull(typeof(AvaloniaMediaView).GetMethod(nameof(AvaloniaMediaView.SaveSnapshotAsync)));
    }

    private sealed class StubPlayerFactory(IMediaPlayer player) : IMediaPlayerFactory
    {
        public IMediaPlayer Create() => player;
    }

    private sealed class StubRecordingPlayer : IMediaPlayer
    {
        private bool _isRecording;
        private MediaRecordingStatistics _stats = MediaRecordingStatistics.Empty;

        public MediaSource? Source { get; private set; }
        public MediaOpenOptions Options { get; private set; } = new();
        public MediaPlaybackState State { get; private set; } = MediaPlaybackState.Idle;
        public MediaCapabilities Capabilities { get; } = new(true, false, false, false, true) { CanRecord = true };
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public bool IsRecording => _isRecording;
        public MediaRecordingStatistics RecordingStatistics => _stats;
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public IMediaVideoOutput? VideoOutput { get; set; }
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan? Duration => null;
        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error { add { } remove { } }
        public event EventHandler<MediaVideoFrame>? FrameReceived { add { } remove { } }

        public ValueTask OpenAsync(MediaSource source, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
        {
            Source = source;
            Options = options ?? new MediaOpenOptions();
            State = MediaPlaybackState.Ready;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(MediaPlaybackState.Idle, MediaPlaybackState.Ready));
            return default;
        }

        public ValueTask PlayAsync(CancellationToken cancellationToken = default)
        {
            var old = State;
            State = MediaPlaybackState.Playing;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(old, MediaPlaybackState.Playing));
            return default;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            _isRecording = false;
            State = MediaPlaybackState.Stopped;
            return default;
        }
        public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => default;

        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var data = new byte[4 * 4 * 4];
            Array.Fill(data, (byte)255);
            return ValueTask.FromResult<MediaSnapshot?>(
                new MediaSnapshot(data, 4, 4, 16, MediaPixelFormat.Bgra32, DateTimeOffset.UtcNow));
        }

        public ValueTask StartRecordingAsync(MediaRecordingOptions options, CancellationToken cancellationToken = default)
        {
            options.Validate();
            _isRecording = true;
            _stats = new MediaRecordingStatistics(true, options.OutputPath, TimeSpan.FromSeconds(1), 2048, 15, 0);
            return default;
        }

        public ValueTask<MediaRecordingStatistics> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            _isRecording = false;
            _stats = _stats with { IsRecording = false };
            return ValueTask.FromResult(_stats);
        }

        public ValueTask DisposeAsync() => default;
    }
}
