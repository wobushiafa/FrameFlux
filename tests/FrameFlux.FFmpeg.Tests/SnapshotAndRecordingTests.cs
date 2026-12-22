using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class SnapshotAndRecordingTests
{
    [Fact]
    public void MediaSnapshotEncoder_EncodesValidPngAndBmpFromBgra32()
    {
        const int width = 4;
        const int height = 3;
        const int stride = width * 4;
        var pixels = new byte[stride * height];

        // Pixel (0,0): BGRA = (10, 20, 30, 255) -> RGBA = (30, 20, 10, 255)
        pixels[0] = 10;
        pixels[1] = 20;
        pixels[2] = 30;
        pixels[3] = 255;

        // Pixel (3,2): BGRA = (200, 150, 100, 128) -> RGBA = (100, 150, 200, 128)
        var lastOffset = (height - 1) * stride + (width - 1) * 4;
        pixels[lastOffset] = 200;
        pixels[lastOffset + 1] = 150;
        pixels[lastOffset + 2] = 100;
        pixels[lastOffset + 3] = 128;

        var snapshot = new MediaSnapshot(
            pixels,
            width,
            height,
            stride,
            MediaPixelFormat.Bgra32,
            DateTimeOffset.UtcNow);

        // PNG verification
        var png = snapshot.EncodePng();
        Assert.True(png.Length > 50);
        Assert.Equal([137, 80, 78, 71, 13, 10, 26, 10], png[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal(8, png[24]); // 8-bit
        Assert.Equal(6, png[25]); // RGBA

        // Extract IDAT chunk and verify zlib decompression back to exact RGBA scanlines
        var idatStart = 8 + 12 + 13; // signature + IHDR chunk (4 len + 4 type + 13 data + 4 crc)
        var idatLen = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idatStart, 4));
        Assert.Equal("IDAT", System.Text.Encoding.ASCII.GetString(png, idatStart + 4, 4));
        var zlib = png.AsSpan(idatStart + 8, idatLen);
        Assert.Equal(0x78, zlib[0]);
        Assert.Equal(0x01, zlib[1]);

        using var deflate = new DeflateStream(
            new MemoryStream(zlib.Slice(2, idatLen - 6).ToArray()),
            CompressionMode.Decompress);
        using var decompressed = new MemoryStream();
        deflate.CopyTo(decompressed);
        var raw = decompressed.ToArray();
        Assert.Equal(height * (width * 4 + 1), raw.Length);
        Assert.Equal(0, raw[0]); // filter byte
        Assert.Equal([30, 20, 10, 255], raw[1..5]);

        var lastRawRow = (height - 1) * (width * 4 + 1);
        var lastRawPixel = lastRawRow + 1 + (width - 1) * 4;
        Assert.Equal([100, 150, 200, 128], raw[lastRawPixel..(lastRawPixel + 4)]);

        // BMP verification
        var bmp = snapshot.EncodeBmp();
        Assert.Equal(54 + width * height * 4, bmp.Length);
        Assert.Equal((byte)'B', bmp[0]);
        Assert.Equal((byte)'M', bmp[1]);
        Assert.Equal(width, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18, 4)));
        Assert.Equal(-height, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22, 4)));
        Assert.Equal(32, BinaryPrimitives.ReadInt16LittleEndian(bmp.AsSpan(28, 2)));
        Assert.Equal([10, 20, 30, 255], bmp[54..58]);
    }

    [Fact]
    public void MediaSnapshotEncoder_ConvertsYuv420PAndNv12ToPng()
    {
        const int width = 4;
        const int height = 4;
        var yuv420 = new byte[width * height + (width / 2) * (height / 2) * 2];
        Array.Fill(yuv420, (byte)235, 0, width * height);
        Array.Fill(yuv420, (byte)128, width * height, yuv420.Length - width * height);

        var yuvSnap = new MediaSnapshot(yuv420, width, height, width, MediaPixelFormat.Yuv420P, DateTimeOffset.UtcNow);
        var yuvPng = yuvSnap.EncodePng();
        Assert.Equal([137, 80, 78, 71, 13, 10, 26, 10], yuvPng[..8]);

        var nv12 = new byte[width * height + width * (height / 2)];
        Array.Fill(nv12, (byte)235, 0, width * height);
        Array.Fill(nv12, (byte)128, width * height, nv12.Length - width * height);
        var nv12Snap = new MediaSnapshot(nv12, width, height, width, MediaPixelFormat.Nv12, DateTimeOffset.UtcNow);
        var nv12Bmp = nv12Snap.EncodeBmp();
        Assert.Equal((byte)'B', nv12Bmp[0]);
        Assert.True(nv12Bmp[54] >= 240); // White B
        Assert.True(nv12Bmp[55] >= 240); // White G
        Assert.True(nv12Bmp[56] >= 240); // White R
        Assert.Equal(255, nv12Bmp[57]);  // Alpha
    }

    [Fact]
    public async Task MediaSnapshot_SaveAsync_WritesPngAndBmpAndRejectsUnknownExtension()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_SnapTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = new byte[2 * 2 * 4];
            Array.Fill(data, (byte)255);
            var snapshot = new MediaSnapshot(data, 2, 2, 8, MediaPixelFormat.Bgra32, DateTimeOffset.UtcNow);

            var pngPath = Path.Combine(tempDir, "nested", "shot.png");
            var bmpPath = Path.Combine(tempDir, "shot.bmp");

            await snapshot.SaveAsync(pngPath);
            await snapshot.SaveAsync(bmpPath);

            Assert.True(File.Exists(pngPath));
            Assert.True(File.Exists(bmpPath));
            var pngBytes = await File.ReadAllBytesAsync(pngPath);
            var bmpBytes = await File.ReadAllBytesAsync(bmpPath);
            Assert.Equal([137, 80, 78, 71], pngBytes[..4]);
            Assert.Equal([(byte)'B', (byte)'M'], bmpBytes[..2]);

            await Assert.ThrowsAsync<NotSupportedException>(() =>
                snapshot.SaveAsync(Path.Combine(tempDir, "shot.webp")).AsTask());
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
    public void MediaRecordingOptions_Validate_RejectsInvalidValues()
    {
        Assert.Throws<ArgumentException>(() => new MediaRecordingOptions { OutputPath = "   " }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaRecordingOptions { OutputPath = "out.mp4", ContainerFormat = " " }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaRecordingOptions { OutputPath = "out.mp4", MaxDuration = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaRecordingOptions { OutputPath = "out.mp4", MaxFileSizeBytes = 0 }.Validate());

        new MediaRecordingOptions
        {
            OutputPath = "out.mp4",
            ContainerFormat = "mp4",
            MaxDuration = TimeSpan.FromSeconds(30),
            MaxFileSizeBytes = 1024 * 1024
        }.Validate();
    }

    [Fact]
    public async Task FfmpegMediaPlayer_OnDemandSnapshotPolicy_EnablesSnapshotsAndRecordingCapability()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await using var player = new FfmpegMediaPlayer(new FakeSessionFactory());

            await player.OpenAsync(MediaSource.FromFile(tempFile), new MediaOpenOptions
            {
                Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
            });
            Assert.True(player.Capabilities.CanCaptureSnapshots);
            Assert.True(player.Capabilities.CanRecord);
            Assert.False(player.IsRecording);
            Assert.Equal(MediaRecordingStatistics.Empty, player.RecordingStatistics);

            await player.OpenAsync(MediaSource.FromFile(tempFile), new MediaOpenOptions
            {
                Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.Disabled }
            });
            Assert.False(player.Capabilities.CanCaptureSnapshots);
            Assert.True(player.Capabilities.CanRecord);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task RoutingMediaPlayer_ForwardsRecordingLifecycle()
    {
        var inner = new RecordingStubPlayer();
        var factory = new RoutingMediaPlayerFactory(new FixedPlayerFactory(inner));
        await using var player = factory.Create();

        await player.OpenAsync(MediaSource.Parse("rtsp://127.0.0.1/live"));
        await player.PlayAsync();

        Assert.True(player.Capabilities.CanRecord);
        Assert.False(player.IsRecording);

        await player.StartRecordingAsync(new MediaRecordingOptions { OutputPath = "clip.mp4" });
        Assert.True(player.IsRecording);
        Assert.Equal("clip.mp4", player.RecordingStatistics.OutputPath);

        var finalStats = await player.StopRecordingAsync();
        Assert.False(player.IsRecording);
        Assert.False(finalStats.IsRecording);
        Assert.Equal(42, finalStats.VideoFramesWritten);
    }

    [Fact]
    public async Task MediaPlaybackController_SavesSnapshotAndForwardsRecording()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_CtrlRec_" + Guid.NewGuid().ToString("N"));
        try
        {
            var stub = new RecordingStubPlayer();
            await using var controller = new FrameFlux.Presentation.MediaPlaybackController();
            await controller.StartAsync(
                new FixedPlayerFactory(stub),
                MediaSource.Parse("rtsp://127.0.0.1/live"),
                new MediaOpenOptions
                {
                    Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
                },
                new NullVideoOutput());

            var pngPath = Path.Combine(tempDir, "frame.png");
            Assert.True(await controller.SaveSnapshotAsync(pngPath));
            var pngBytes = await File.ReadAllBytesAsync(pngPath);
            Assert.Equal([137, 80, 78, 71], pngBytes[..4]);

            Assert.False(controller.IsRecording);
            var mp4Path = Path.Combine(tempDir, "out.mp4");
            await controller.StartRecordingAsync(new MediaRecordingOptions { OutputPath = mp4Path });
            Assert.True(controller.IsRecording);
            Assert.Equal(mp4Path, controller.RecordingStatistics.OutputPath);

            var finalStats = await controller.StopRecordingAsync();
            Assert.False(controller.IsRecording);
            Assert.Equal(42, finalStats.VideoFramesWritten);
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
    public async Task FfmpegMediaPlayer_NativeRemuxRecordingAndOnDemandSnapshot_ProducesValidMp4AndPng()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var nativeDir = Path.Combine(repoRoot, "native", "artifacts", "runtimes", "win-x64", "native");
        var sampleMp4 = Path.Combine(repoRoot, ".verify", "direct-gpu-check", "motion-1080p.mp4");
        if (!OperatingSystem.IsWindows() || !Directory.Exists(nativeDir) || !File.Exists(sampleMp4))
        {
            return;
        }

        FFmpegHelper.RegisterFFmpeg(nativeDir);
        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_RealRemux_" + Guid.NewGuid().ToString("N"));
        try
        {
            var recordedMp4 = Path.Combine(tempDir, "remuxed.mp4");
            var snapshotPng = Path.Combine(tempDir, "ondemand.png");

            await using var player = new FfmpegMediaPlayer();
            player.VideoOutput = new NullVideoOutput();
            await player.OpenAsync(MediaSource.FromFile(sampleMp4), new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly,
                    SnapshotPolicy = MediaSnapshotPolicy.OnDemand
                },
                Audio = new MediaAudioOptions { IsEnabled = false }
            });
            await player.PlayAsync();

            // Wait until playback reaches Playing and at least one frame has decoded
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (player.State != MediaPlaybackState.Playing && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.Equal(MediaPlaybackState.Playing, player.State);

            // Start zero-reencode packet remux recording, then seek to 0 so keyframe #0 enters immediately
            await player.StartRecordingAsync(new MediaRecordingOptions
            {
                OutputPath = recordedMp4,
                IncludeAudio = true
            });
            Assert.True(player.IsRecording);
            await player.SeekAsync(TimeSpan.Zero);

            // Capture an OnDemand snapshot while playing & recording and save to PNG
            var snap = await player.CaptureSnapshotAsync();
            Assert.NotNull(snap);
            Assert.True(snap.Width > 0 && snap.Height > 0);
            await snap.SavePngAsync(snapshotPng);
            Assert.True(File.Exists(snapshotPng));
            var pngBytes = await File.ReadAllBytesAsync(snapshotPng);
            Assert.Equal([137, 80, 78, 71], pngBytes[..4]);

            // Let packets remux cleanly (Wait for at least a few recorded video frames)
            var recDeadline = DateTime.UtcNow.AddSeconds(3);
            while (player.RecordingStatistics.VideoFramesWritten < 5 && DateTime.UtcNow < recDeadline)
            {
                await Task.Delay(50);
            }

            var stats = await player.StopRecordingAsync();
            Assert.False(player.IsRecording);
            Assert.False(stats.IsRecording);
            Assert.True(stats.VideoFramesWritten > 0, "Expected remuxed video frames > 0.");
            Assert.True(stats.BytesWritten > 0, "Expected recorded MP4 size > 0.");
            Assert.True(File.Exists(recordedMp4));

            // Re-open the recorded MP4 with FfmpegDecoder and verify a real frame decodes!
            using var verifyDecoder = new FfmpegDecoder(recordedMp4, new FfmpegPlaybackOptions
            {
                VideoDecodingMode = FfmpegVideoDecodingMode.SoftwareOnly,
                EnableAudio = false
            });
            Assert.True(verifyDecoder.TryDecodeNextFrame(out var decodedFrame));
            Assert.NotNull(decodedFrame);
            Assert.True(decodedFrame.Info.Width > 0 && decodedFrame.Info.Height > 0);
            decodedFrame.Dispose();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeSessionFactory : IFfmpegMediaSessionFactory
    {
        public IFfmpegMediaSession Create(
            MediaSource source,
            MediaOpenOptions options,
            double volume,
            bool isMuted,
            IMediaVideoOutput? videoOutput) =>
            new FakeSession(source, options, volume, isMuted);
    }

    private sealed class FakeSession(
        MediaSource source,
        MediaOpenOptions options,
        double volume,
        bool isMuted) : IFfmpegMediaSession
    {
        public MediaSource Source { get; } = source;
        public MediaOpenOptions Options { get; } = options;
        public MediaPlaybackState State => MediaPlaybackState.Playing;
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public double Volume { get; set; } = volume;
        public bool IsMuted { get; set; } = isMuted;
        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error { add { } remove { } }
        public event EventHandler<MediaVideoFrame>? FrameReceived { add { } remove { } }
        public ValueTask StartAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask StopAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var data = new byte[4 * 4 * 4];
            Array.Fill(data, (byte)255);
            return ValueTask.FromResult<MediaSnapshot?>(
                new MediaSnapshot(data, 4, 4, 16, MediaPixelFormat.Bgra32, DateTimeOffset.UtcNow));
        }
        public ValueTask DisposeAsync() => default;
    }

    private sealed class FixedPlayerFactory(IMediaPlayer player) : IMediaPlayerFactory
    {
        public IMediaPlayer Create() => player;
    }

    private sealed class RecordingStubPlayer : IMediaPlayer
    {
        private bool _recording;
        private MediaRecordingStatistics _stats = MediaRecordingStatistics.Empty;

        public MediaSource? Source { get; private set; }
        public MediaOpenOptions Options { get; private set; } = new();
        public MediaPlaybackState State { get; private set; } = MediaPlaybackState.Idle;
        public MediaCapabilities Capabilities { get; } = new(true, false, false, false, true) { CanRecord = true };
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public bool IsRecording => _recording;
        public MediaRecordingStatistics RecordingStatistics => _stats;
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public IMediaVideoOutput? VideoOutput { get; set; }
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan? Duration => null;
        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error { add { } remove { } }
        public event EventHandler<MediaVideoFrame>? FrameReceived { add { } remove { } }

        public ValueTask OpenAsync(MediaSource source, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
        {
            Source = source;
            Options = options ?? new MediaOpenOptions();
            State = MediaPlaybackState.Ready;
            return default;
        }

        public ValueTask PlayAsync(CancellationToken cancellationToken = default)
        {
            State = MediaPlaybackState.Playing;
            return default;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            State = MediaPlaybackState.Stopped;
            _recording = false;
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
            _recording = true;
            _stats = new MediaRecordingStatistics(true, options.OutputPath, TimeSpan.FromSeconds(1), 4096, 42, 10);
            return default;
        }

        public ValueTask<MediaRecordingStatistics> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            _recording = false;
            _stats = _stats with { IsRecording = false };
            return ValueTask.FromResult(_stats);
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class NullVideoOutput : IMediaVideoOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;
        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) => true;
        public bool TryPresent(IMediaFrameLease frame)
        {
            frame.Dispose();
            return true;
        }
    }
}
