using Xunit;

namespace FrameFlux.Capture.Tests;

public sealed class CaptureSnapshotAndRecordingTests
{
    [Fact]
    public async Task OnDemandSnapshot_HasZeroIdleCpuCopyAndCapturesFreshFrames()
    {
        SyntheticCaptureBackend? backend = null;
        using var pool = new CaptureSessionPool();
        await using var player = new CaptureMediaPlayer(
            options: null,
            sessionPool: pool,
            backendFactory: framePool => backend = new SyntheticCaptureBackend(framePool),
            audioFactory: (_, _, _, _) => null);

        await player.OpenAsync(CaptureSource.FromDeviceId("test-cam"), new MediaOpenOptions
        {
            Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
        });
        await player.PlayAsync();
        Assert.NotNull(backend);

        // While idle (no FrameReceived, no recording, no active snapshot request), CPU copies must be skipped!
        Assert.Equal(0, backend.DeliveredCpuFrames);
        backend.PushFrame(32, 24, blue: 11);
        Assert.Equal(0, backend.DeliveredCpuFrames);

        // Request snapshot 1
        var snapTask1 = player.CaptureSnapshotAsync().AsTask();
        backend.PushFrame(32, 24, blue: 77);
        var snap1 = await snapTask1;
        Assert.NotNull(snap1);
        Assert.Equal(77, snap1.Data.Span[0]);
        Assert.Equal(1, backend.DeliveredCpuFrames);

        // Subsequent frames return immediately to zero-copy (no CPU frame copies!)
        backend.PushFrame(32, 24, blue: 88);
        Assert.Equal(1, backend.DeliveredCpuFrames);

        // Request snapshot 2 -> must get fresh frame 123, not stale 77!
        var snapTask2 = player.CaptureSnapshotAsync().AsTask();
        backend.PushFrame(32, 24, blue: 123);
        var snap2 = await snapTask2;
        Assert.NotNull(snap2);
        Assert.Equal(123, snap2.Data.Span[0]);
        Assert.Equal(2, backend.DeliveredCpuFrames);
    }

    [Fact]
    public async Task CaptureMediaPlayer_RecordsToMp4AndRestoresZeroCopyAfterStop()
    {
        if (!CaptureStreamRecorder.IsSupported)
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_CapRec_" + Guid.NewGuid().ToString("N"));
        try
        {
            SyntheticCaptureBackend? backend = null;
            using var pool = new CaptureSessionPool();
            await using var player = new CaptureMediaPlayer(
                options: null,
                sessionPool: pool,
                backendFactory: framePool => backend = new SyntheticCaptureBackend(framePool),
                audioFactory: (_, _, _, _) => null);

            await player.OpenAsync(CaptureSource.FromDeviceId("test-cam"), new MediaOpenOptions
            {
                Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
            });
            await player.PlayAsync();
            Assert.NotNull(backend);

            Assert.True(player.Capabilities.CanRecord);
            Assert.False(player.IsRecording);

            // Before recording: zero CPU copies
            backend.PushFrame(160, 120, blue: 10);
            Assert.Equal(0, backend.DeliveredCpuFrames);

            var outputPath = Path.Combine(tempDir, "camera.mp4");
            await player.StartRecordingAsync(new MediaRecordingOptions { OutputPath = outputPath });
            Assert.True(player.IsRecording);

            for (var i = 0; i < 12; i++)
            {
                backend.PushFrame(160, 120, blue: (byte)(20 + i * 15));
                await Task.Delay(25);
            }

            var stats = await player.StopRecordingAsync();
            Assert.False(player.IsRecording);
            Assert.False(stats.IsRecording);
            Assert.True(stats.VideoFramesWritten > 0, "Expected recorded video frames > 0.");
            Assert.True(stats.BytesWritten > 0, "Expected recorded bytes > 0.");
            Assert.True(File.Exists(outputPath));
            var bytes = await File.ReadAllBytesAsync(outputPath);
            Assert.True(bytes.Length > 100);
            Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(bytes, 4, 4));

            // After recording stops: zero CPU copies restored immediately!
            var countAtStop = backend.DeliveredCpuFrames;
            backend.PushFrame(160, 120, blue: 200);
            Assert.Equal(countAtStop, backend.DeliveredCpuFrames);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class SyntheticCaptureBackend(CaptureFrameBufferPool pool) : ICaptureBackend
    {
        private Func<bool>? _needsCpuFrame;
        private Action<CaptureDeliveredFrame>? _onFrame;

        public int DeliveredCpuFrames { get; private set; }

        public CaptureOpenResult Open(
            ParsedCaptureUri parsedUri,
            MediaOpenOptions openOptions,
            CapturePlayerOptions playerOptions) =>
            new(
                "test-cam",
                "Synthetic USB Camera",
                PairedAudioDeviceId: null,
                new MediaCaptureVideoFormat(160, 120, 30d, MediaCapturePixelFormat.Bgra32),
                MediaCapturePixelFormat.Bgra32,
                "SyntheticBackend",
                IsHardwareVideoActive: true);

        public void Start(
            Func<bool> prefersHardwareFrame,
            Func<bool> needsCpuFrame,
            Action<CaptureDeliveredFrame> onFrame,
            Action<Exception, bool> onError)
        {
            _needsCpuFrame = needsCpuFrame;
            _onFrame = onFrame;
        }

        public void PushFrame(int width, int height, byte blue)
        {
            if (_needsCpuFrame?.Invoke() != true)
            {
                return;
            }

            DeliveredCpuFrames++;
            var stride = width * 4;
            var size = stride * height;
            var buffer = pool.Rent(size);
            unsafe
            {
                var ptr = (byte*)buffer;
                for (var i = 0; i < size; i += 4)
                {
                    ptr[i] = blue;
                    ptr[i + 1] = 100;
                    ptr[i + 2] = 50;
                    ptr[i + 3] = 255;
                }
            }

            var lease = CaptureMediaFrameLease.CreateBgraCpu(width, height, stride, buffer, size, pool);
            _onFrame?.Invoke(new CaptureDeliveredFrame(null, lease, width, height, 0.5, 0.5));
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }
}
