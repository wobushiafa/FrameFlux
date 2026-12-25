using System;
using System.Collections.Generic;
using System.Diagnostics;
using FrameFlux.FFmpeg;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class FfmpegPlaybackComponentTests
{
    [Theory]
    [InlineData(1920, 1080, 1280, 720, 1280, 720)]
    [InlineData(1920, 1080, 640, 0, 640, 360)]
    [InlineData(1280, 720, 1920, 1080, 1280, 720)]
    [InlineData(0, -1, 1280, 720, 1, 1)]
    public void OutputSize_PreservesAspectRatioAndDoesNotUpscale(
        int sourceWidth,
        int sourceHeight,
        int maxWidth,
        int maxHeight,
        int expectedWidth,
        int expectedHeight)
    {
        var actual = FfmpegPlaybackPolicy.CalculateOutputSize(
            sourceWidth,
            sourceHeight,
            maxWidth,
            maxHeight);

        Assert.Equal((expectedWidth, expectedHeight), actual);
    }

    [Fact]
    public void HardwareFailure_FallsBackOnlyWhenPolicyAllowsIt()
    {
        var failure = new FfmpegDecoderRuntimeException(
            "Hardware decoder failed.",
            innerException: null,
            isHardwareVideoDecodingActive: true);

        Assert.True(FfmpegPlaybackPolicy.ShouldFallbackToSoftware(
            new FfmpegPlaybackOptions
            {
                VideoDecodingMode = FfmpegVideoDecodingMode.HardwarePreferred
            },
            failure));
        Assert.False(FfmpegPlaybackPolicy.ShouldFallbackToSoftware(
            new FfmpegPlaybackOptions
            {
                VideoDecodingMode = FfmpegVideoDecodingMode.HardwareRequired
            },
            failure));
    }

    [Fact]
    public void SoftwareFallback_PreservesPlaybackSettings()
    {
        var source = new FfmpegPlaybackOptions
        {
            AudioOutputFactory = (_, _) => throw new InvalidOperationException("Test audio factory"),
            FrameDeliveryMode = FfmpegFrameDeliveryMode.DmaBuf,
            Transport = "udp",
            MaxFramesPerSecond = 24,
            MaxVideoWidth = 1280,
            MaxVideoHeight = 720,
            InitialBufferDurationMilliseconds = 4500,
            RebufferDurationMilliseconds = 2500,
            EnableAudio = false,
            Volume = 0.4,
            IsMuted = true,
            ScaleQuality = FfmpegScaleQuality.Bicubic,
            InputOptions =
            [
                new KeyValuePair<string, string>("user_agent", "FallbackAgent/1.0"),
                new KeyValuePair<string, string>("decryption_key", "0123456789abcdef0123456789abcdef")
            ]
        };

        var fallback = FfmpegPlaybackPolicy.CreateSoftwareFallbackOptions(source);

        Assert.Equal(FfmpegVideoDecodingMode.SoftwareOnly, fallback.VideoDecodingMode);
        Assert.Same(source.AudioOutputFactory, fallback.AudioOutputFactory);
        Assert.Equal(source.FrameDeliveryMode, fallback.FrameDeliveryMode);
        Assert.Equal(source.Transport, fallback.Transport);
        Assert.Equal(source.MaxFramesPerSecond, fallback.MaxFramesPerSecond);
        Assert.Equal(source.MaxVideoWidth, fallback.MaxVideoWidth);
        Assert.Equal(source.MaxVideoHeight, fallback.MaxVideoHeight);
        Assert.Equal(source.InitialBufferDurationMilliseconds, fallback.InitialBufferDurationMilliseconds);
        Assert.Equal(source.RebufferDurationMilliseconds, fallback.RebufferDurationMilliseconds);
        Assert.Equal(source.EnableAudio, fallback.EnableAudio);
        Assert.Equal(source.Volume, fallback.Volume);
        Assert.Equal(source.IsMuted, fallback.IsMuted);
        Assert.Equal(source.ScaleQuality, fallback.ScaleQuality);
        Assert.Equal(source.InputOptions, fallback.InputOptions);
    }

    [Fact]
    public void PerformanceTracker_PublishesEveryThirtySamples()
    {
        var snapshots = new List<FfmpegPerformanceSnapshot>();
        var tracker = new FfmpegPerformanceTracker(snapshots.Add);

        for (var index = 0; index < 29; index++)
        {
            tracker.Record(
                Stopwatch.Frequency,
                Stopwatch.Frequency,
                Stopwatch.Frequency,
                Stopwatch.Frequency,
                Stopwatch.Frequency,
                Stopwatch.Frequency);
        }

        Assert.Empty(snapshots);

        tracker.Record(
            Stopwatch.Frequency,
            Stopwatch.Frequency,
            Stopwatch.Frequency,
            Stopwatch.Frequency,
            Stopwatch.Frequency,
            Stopwatch.Frequency);

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(30, snapshot.SampleCount);
        Assert.Equal(1000d, snapshot.ReadMilliseconds);
        Assert.Equal(1000d, snapshot.DecodeMilliseconds);
        Assert.Equal(1000d, snapshot.DispatchMilliseconds);
    }

    [Fact]
    public void PlatformDecodeLoop_TransitionsFromBufferingToConnectedOnFirstFrameAndUpdatesStreamInfo()
    {
        var client = new FfmpegPlaybackClient(
            "rtsp://127.0.0.1/live",
            new FfmpegPlaybackOptions { EnableAudio = false });
        var states = new List<PlaybackConnectionState>();
        client.ConnectionStateChanged += (_, args) => states.Add(args.NewState);

        var isRunningField = typeof(FfmpegPlaybackClient).GetField(
            "_isRunning",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var isBufferingField = typeof(FfmpegPlaybackClient).GetField(
            "_isBuffering",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var raiseStateMethod = typeof(FfmpegPlaybackClient).GetMethod(
            "RaiseConnectionStateChanged",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var runPlatformLoopMethod = typeof(FfmpegPlaybackClient).GetMethod(
            "RunPlatformDecodeLoop",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        isRunningField.SetValue(client, true);
        isBufferingField.SetValue(client, 1);
        raiseStateMethod.Invoke(client, [PlaybackConnectionState.Buffering]);

        Assert.Single(states);
        Assert.Equal(PlaybackConnectionState.Buffering, states[0]);
        Assert.True(client.IsBuffering);

        using var cts = new CancellationTokenSource();
        var presentedCount = 0;
        var stateDuringPresent = PlaybackConnectionState.Idle;
        using var decoder = new SingleFramePlatformDecoder(
            new MediaStreamInfo(1280, 720, 25d, "h264", null, 0, 0),
            onPresented: () =>
            {
                presentedCount++;
                stateDuringPresent = states[^1];
            },
            onEndOfStream: () =>
            {
                isRunningField.SetValue(client, false);
                cts.Cancel();
            });
        var tracker = new FfmpegPerformanceTracker(_ => { });

        runPlatformLoopMethod.Invoke(client, [decoder, null, tracker, TimeSpan.Zero, cts]);

        Assert.Equal(1, presentedCount);
        Assert.Equal(PlaybackConnectionState.Buffering, stateDuringPresent);
        Assert.Equal([PlaybackConnectionState.Buffering, PlaybackConnectionState.Connected], states);
        Assert.False(client.IsBuffering);
        Assert.Equal(1280, client.StreamInfo.VideoWidth);
        Assert.Equal(720, client.StreamInfo.VideoHeight);
        Assert.Equal("h264", client.StreamInfo.VideoCodec);
        client.Dispose();
    }

    private sealed class SingleFramePlatformDecoder(
        MediaStreamInfo streamInfo,
        Action onPresented,
        Action onEndOfStream) : IPlatformVideoDecoder
    {
        private bool _delivered;

        public bool HasAudio => false;
        public bool IsHardwareVideoDecodingActive => true;
        public string VideoDecoderDiagnostics => "Stub Platform Decoder";
        public MediaStreamInfo MediaStreamInfo => streamInfo;
        public long LastReadTicks => 1;
        public long LastCodecTicks => 1;

        public bool TryDecodeNextFrame(out IPlatformDecodedVideoFrame? frame)
        {
            if (_delivered)
            {
                onEndOfStream();
                frame = null;
                return false;
            }

            _delivered = true;
            frame = new StubPlatformFrame(streamInfo.VideoWidth, streamInfo.VideoHeight, onPresented);
            return true;
        }

        public bool TryDequeueAudioFrame(out NativeAudioFrame? frame)
        {
            frame = null;
            return false;
        }

        public void Dispose() { }

        private sealed class StubPlatformFrame(int width, int height, Action onPresented) : IPlatformDecodedVideoFrame
        {
            public int Width { get; } = width;
            public int Height { get; } = height;
            public double? PresentationSeconds => 0d;
            public void Present() => onPresented();
            public void Dispose() { }
        }
    }
}
