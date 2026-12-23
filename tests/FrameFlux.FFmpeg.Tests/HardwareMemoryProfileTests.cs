using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class HardwareMemoryProfileTests
{
    [Fact]
    public void MediaVideoOptions_DefaultsAreBackwardCompatibleAndBalanced()
    {
        var options = new MediaOpenOptions();
        options.Validate();

        Assert.Equal(MediaHardwareMemoryProfile.Balanced, options.Video.HardwareMemoryProfile);
        Assert.Equal(MediaHardwareDeviceSharing.Automatic, options.Video.HardwareDeviceSharing);
        Assert.Equal(MediaCompositionScalingMode.Automatic, options.Video.CompositionScalingMode);
        Assert.Null(options.Video.ExtraHardwareFrames);

        Assert.Equal(MediaHardwareDeviceSharing.Shared, options.Video.ResolveHardwareDeviceSharing());
        Assert.Equal(MediaCompositionScalingMode.SourceResolution, options.Video.ResolveCompositionScalingMode());
        Assert.Equal(3, options.Video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Dedicated));
        Assert.Equal(8, options.Video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Shared));
    }

    [Fact]
    public void MediaVideoOptions_HighQualityProfileKeepsSharedDeviceWithHighHeadroom()
    {
        var video = new MediaVideoOptions
        {
            HardwareMemoryProfile = MediaHardwareMemoryProfile.HighQuality
        };
        new MediaOpenOptions { Video = video }.Validate();

        Assert.Equal(MediaHardwareDeviceSharing.Shared, video.ResolveHardwareDeviceSharing());
        Assert.Equal(MediaCompositionScalingMode.SourceResolution, video.ResolveCompositionScalingMode());
        Assert.Equal(8, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Dedicated));
        Assert.Equal(8, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Shared));
    }

    [Fact]
    public void MediaVideoOptions_LowMemoryProfileFavorsSharingAndViewportScaling()
    {
        var video = new MediaVideoOptions
        {
            HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory
        };
        new MediaOpenOptions { Video = video }.Validate();

        Assert.Equal(MediaHardwareDeviceSharing.Shared, video.ResolveHardwareDeviceSharing());
        Assert.Equal(MediaCompositionScalingMode.ViewportAdaptive, video.ResolveCompositionScalingMode());
        Assert.Equal(2, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Dedicated));
        Assert.Equal(4, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Shared));
    }

    [Fact]
    public void MediaVideoOptions_ExplicitOverridesTakePrecedenceOverProfile()
    {
        var video = new MediaVideoOptions
        {
            HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory,
            HardwareDeviceSharing = MediaHardwareDeviceSharing.Dedicated,
            CompositionScalingMode = MediaCompositionScalingMode.SourceResolution,
            ExtraHardwareFrames = 12
        };
        new MediaOpenOptions { Video = video }.Validate();

        Assert.Equal(MediaHardwareDeviceSharing.Dedicated, video.ResolveHardwareDeviceSharing());
        Assert.Equal(MediaCompositionScalingMode.SourceResolution, video.ResolveCompositionScalingMode());
        Assert.Equal(12, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Dedicated));
        Assert.Equal(12, video.ResolveExtraHardwareFrames(MediaSessionSharingMode.Shared));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(33)]
    public void MediaVideoOptions_RejectsOutOfRangeExtraHardwareFrames(int invalidExtraFrames)
    {
        var options = new MediaOpenOptions
        {
            Video = new MediaVideoOptions { ExtraHardwareFrames = invalidExtraFrames }
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }

    [Fact]
    public void MediaVideoOptions_RejectsUndefinedHardwareEnums()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Video = new MediaVideoOptions { HardwareMemoryProfile = (MediaHardwareMemoryProfile)99 }
        }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Video = new MediaVideoOptions { HardwareDeviceSharing = (MediaHardwareDeviceSharing)99 }
        }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Video = new MediaVideoOptions { CompositionScalingMode = (MediaCompositionScalingMode)99 }
        }.Validate());
    }

    [Fact]
    public void HardwareDeviceContextPool_SharesSingleDeviceAndReleasesOnLastDispose()
    {
        var pool = new HardwareDeviceContextPool();
        var nextDeviceId = 100;
        var createdCount = 0;
        var activeRefs = new Dictionary<IntPtr, int>();

        int CreateDevice(out IntPtr handle)
        {
            createdCount++;
            handle = new IntPtr(nextDeviceId++);
            activeRefs[handle] = 1;
            return 0;
        }

        IntPtr AddRef(IntPtr handle)
        {
            activeRefs[handle]++;
            return handle;
        }

        void ReleaseRef(ref IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            activeRefs[handle]--;
            if (activeRefs[handle] == 0)
            {
                activeRefs.Remove(handle);
            }
            handle = IntPtr.Zero;
        }

        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease1, out _));
        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease2, out _));

        Assert.NotNull(lease1);
        Assert.NotNull(lease2);
        Assert.Equal(1, createdCount);
        Assert.Equal(lease1!.DeviceContext, lease2!.DeviceContext);
        Assert.Equal(lease1.Generation, lease2.Generation);
        Assert.Equal(1, pool.ActiveEntryCount);
        // 1 master ref + 2 caller refs = 3
        Assert.Equal(3, activeRefs[lease1.DeviceContext]);

        lease1.Dispose();
        Assert.Equal(1, pool.ActiveEntryCount);
        Assert.Equal(2, activeRefs[lease2.DeviceContext]);

        lease2.Dispose();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Empty(activeRefs);
    }

    [Fact]
    public void HardwareDeviceContextPool_ReportFailureEvictsOnlyStaleGeneration()
    {
        var pool = new HardwareDeviceContextPool();
        var nextDeviceId = 200;
        var activeRefs = new Dictionary<IntPtr, int>();

        int CreateDevice(out IntPtr handle)
        {
            handle = new IntPtr(nextDeviceId++);
            activeRefs[handle] = 1;
            return 0;
        }

        IntPtr AddRef(IntPtr handle)
        {
            activeRefs[handle]++;
            return handle;
        }

        void ReleaseRef(ref IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            activeRefs[handle]--;
            if (activeRefs[handle] == 0)
            {
                activeRefs.Remove(handle);
            }
            handle = IntPtr.Zero;
        }

        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease1, out _));
        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease2, out _));
        var gen1Handle = lease1!.DeviceContext;

        // Stream 1 detects device loss and evicts gen 1 while Stream 2 is still alive.
        lease1.ReportFailure();
        Assert.Equal(0, pool.ActiveEntryCount);
        // Master ref was released, both caller refs remain valid so Stream 2 doesn't crash.
        Assert.Equal(2, activeRefs[gen1Handle]);

        // Stream 3 opens and receives fresh gen 2 device.
        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease3, out _));
        var gen2Handle = lease3!.DeviceContext;
        Assert.NotEqual(gen1Handle, gen2Handle);
        Assert.True(lease3.Generation > lease1.Generation);
        Assert.Equal(1, pool.ActiveEntryCount);

        // Stale gen 1 lease reporting failure or disposing MUST NOT evict healthy gen 2!
        lease2!.ReportFailure();
        lease1.Dispose();
        lease2.Dispose();
        Assert.False(activeRefs.ContainsKey(gen1Handle));
        Assert.Equal(1, pool.ActiveEntryCount);

        // Stream 4 still shares healthy gen 2 device.
        Assert.True(pool.TryAcquire("d3d11va", CreateDevice, AddRef, ReleaseRef, out var lease4, out _));
        Assert.Equal(gen2Handle, lease4!.DeviceContext);

        lease3.Dispose();
        lease4.Dispose();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Empty(activeRefs);
    }

    [Fact]
    public async Task SharedMediaSessionPool_SharesPhysicalSessionAcrossCompositionScalingModes()
    {
        var pool = new SharedMediaSessionPool();
        var source = MediaSource.Parse("rtsp://example.com/live/cam1");
        var physicalSessionsCreated = 0;

        IFfmpegMediaSession CreateFakeSession()
        {
            physicalSessionsCreated++;
            return new StubFfmpegMediaSession(source);
        }

        var thumbnailOptions = new MediaOpenOptions
        {
            SessionSharing = MediaSessionSharingMode.Shared,
            Video = new MediaVideoOptions
            {
                HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory,
                CompositionScalingMode = MediaCompositionScalingMode.ViewportAdaptive
            }
        };
        var fullscreenOptions = new MediaOpenOptions
        {
            SessionSharing = MediaSessionSharingMode.Shared,
            Video = new MediaVideoOptions
            {
                HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory,
                CompositionScalingMode = MediaCompositionScalingMode.SourceResolution
            }
        };

        await using var first = pool.Acquire(source, thumbnailOptions, 1d, false, CreateFakeSession);
        await using var second = pool.Acquire(source, fullscreenOptions, 1d, false, CreateFakeSession);

        Assert.Equal(1, physicalSessionsCreated);
    }

    [Fact]
    public void HardwareDecodeSurfacePoolPolicy_ComputesSafeProfileSizedPools()
    {
        // HighQuality never trims DPB below FFmpeg's conservative full pool.
        var hq = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.HighQuality,
            defaultPoolSize: 17,
            extraHardwareFrames: 8,
            codecRefs: 1,
            hasBFrames: 0);
        Assert.Equal(25, hq.TargetPoolSize);
        Assert.False(hq.IsTrimmed);

        // Balanced on IPPP (refs=1, has_b=0, extra=3) trims from 20 down to safe floor 10.
        var balancedIppp = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.Balanced,
            defaultPoolSize: 17,
            extraHardwareFrames: 3,
            codecRefs: 1,
            hasBFrames: 0);
        Assert.Equal(10, balancedIppp.TargetPoolSize);
        Assert.True(balancedIppp.IsTrimmed);

        // LowMemory on IPPP (refs=1, has_b=0, extra=2) trims from 20 down to 6.
        var lowMemIppp = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.LowMemory,
            defaultPoolSize: 17,
            extraHardwareFrames: 2,
            codecRefs: 1,
            hasBFrames: 0);
        Assert.Equal(6, lowMemIppp.TargetPoolSize);
        Assert.True(lowMemIppp.IsTrimmed);

        // LowMemory on typical movie (refs=4, has_b=2, extra=2) keeps 6 + 2 + 2 = 10 surfaces.
        var lowMemMovie = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.LowMemory,
            defaultPoolSize: 17,
            extraHardwareFrames: 2,
            codecRefs: 4,
            hasBFrames: 2);
        Assert.Equal(10, lowMemMovie.TargetPoolSize);
        Assert.True(lowMemMovie.IsTrimmed);

        // HEVC deep B-frame stream (refs=1, has_b=15): never starves even under LowMemory!
        var hevcBFrames = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.LowMemory,
            defaultPoolSize: 17,
            extraHardwareFrames: 2,
            codecRefs: 1,
            hasBFrames: 15);
        Assert.Equal(20, hevcBFrames.TargetPoolSize);
        Assert.False(hevcBFrames.IsTrimmed);

        // Unknown SPS metadata (refs=0, has_b=0, e.g. AV1/VP9): never shrinks.
        var unknownCodec = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.LowMemory,
            defaultPoolSize: 9,
            extraHardwareFrames: 2,
            codecRefs: 0,
            hasBFrames: 0);
        Assert.Equal(12, unknownCodec.TargetPoolSize);
        Assert.False(unknownCodec.IsTrimmed);

        // Recovery mode (allowAdaptiveTrim = false): always restores full conservative pool.
        var recovered = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
            MediaHardwareMemoryProfile.LowMemory,
            defaultPoolSize: 17,
            extraHardwareFrames: 2,
            codecRefs: 1,
            hasBFrames: 0,
            allowAdaptiveTrim: false);
        Assert.Equal(20, recovered.TargetPoolSize);
        Assert.False(recovered.IsTrimmed);
    }

    [Fact]
    public void HardwareDecodeSurfacePoolPolicy_ResolvesVerifiedFFmpeg789LayoutsOnly()
    {
        if (IntPtr.Size != 8)
        {
            return;
        }

        Assert.True(HardwareDecodeSurfacePoolPolicy.TryResolveFramesContextLayout(80, out var ff89));
        Assert.Equal(24, ff89.HwCtxOffset);
        Assert.Equal(56, ff89.InitialPoolSizeOffset);
        Assert.Equal(60, ff89.FormatOffset);

        Assert.True(HardwareDecodeSurfacePoolPolicy.TryResolveFramesContextLayout(88, out var ff7));
        Assert.Equal(32, ff7.HwCtxOffset);
        Assert.Equal(64, ff7.InitialPoolSizeOffset);
        Assert.Equal(68, ff7.FormatOffset);

        Assert.False(HardwareDecodeSurfacePoolPolicy.TryResolveFramesContextLayout(72, out _));
        Assert.False(HardwareDecodeSurfacePoolPolicy.TryResolveFramesContextLayout(96, out _));
    }

    [Fact]
    public void RealD3D11Va_AdaptivePoolSizeAndShaderResourceBind_VerifiedOnActualH264Stream()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
        {
            return;
        }

        var samplePath = TryGenerateSampleH264Mp4();
        if (samplePath is null)
        {
            return;
        }

        try
        {
            var lowMemDesc = DecodeFirstD3D11TextureDesc(samplePath, MediaHardwareMemoryProfile.LowMemory, extraFrames: 2);
            var balancedDesc = DecodeFirstD3D11TextureDesc(samplePath, MediaHardwareMemoryProfile.Balanced, extraFrames: 3);
            var highQualityDesc = DecodeFirstD3D11TextureDesc(samplePath, MediaHardwareMemoryProfile.HighQuality, extraFrames: 8);

            if (lowMemDesc is null || balancedDesc is null || highQualityDesc is null)
            {
                // Headless / no hardware D3D11VA adapter on this machine.
                return;
            }

            const uint d3d11BindShaderResource = 0x08;
            const uint d3d11BindDecoder = 0x200;

            // All 3 profiles must attach D3D11_BIND_SHADER_RESOURCE for zero-VEBOX shader rendering.
            Assert.NotEqual(0u, lowMemDesc.Value.BindFlags & d3d11BindDecoder);
            Assert.NotEqual(0u, lowMemDesc.Value.BindFlags & d3d11BindShaderResource);
            Assert.NotEqual(0u, balancedDesc.Value.BindFlags & d3d11BindShaderResource);
            Assert.NotEqual(0u, highQualityDesc.Value.BindFlags & d3d11BindShaderResource);

            // LowMemory breaks FFmpeg's 20-surface floor down to <= 8; Balanced stays compact (<= 12);
            // HighQuality retains FFmpeg's full conservative pool (>= 20).
            Assert.InRange(lowMemDesc.Value.ArraySize, 6u, 8u);
            Assert.InRange(balancedDesc.Value.ArraySize, 10u, 12u);
            Assert.True(highQualityDesc.Value.ArraySize >= 20u);
        }
        finally
        {
            try
            {
                var dir = Path.GetDirectoryName(samplePath);
                if (dir is not null)
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static D3D11Texture2DDesc? DecodeFirstD3D11TextureDesc(
        string mediaPath,
        MediaHardwareMemoryProfile profile,
        int extraFrames)
    {
        var options = new FfmpegPlaybackOptions
        {
            VideoDecodingMode = FfmpegVideoDecodingMode.HardwarePreferred,
            FrameDeliveryMode = FfmpegFrameDeliveryMode.D3D11Texture,
            ShareHardwareDevice = true,
            HardwareMemoryProfile = profile,
            ExtraHardwareFrames = extraFrames,
            EnableAudio = false
        };

        using var decoder = new FfmpegDecoder(mediaPath, options);
        if (!decoder.IsHardwareVideoDecodingActive)
        {
            return null;
        }

        if (!decoder.TryDecodeNextFrame(out var frame) || frame is null)
        {
            return null;
        }

        using (frame)
        {
            if (frame.Info.PixelFormat != NativePixelFormat.D3D11Texture ||
                frame.Info.Plane0 == IntPtr.Zero)
            {
                return null;
            }

            return ReadD3D11Texture2DDesc(frame.Info.Plane0);
        }
    }

    private static D3D11Texture2DDesc ReadD3D11Texture2DDesc(IntPtr texturePointer)
    {
        var vtable = Marshal.ReadIntPtr(texturePointer);
        // ID3D11Texture2D::GetDesc is COM vtable slot 10.
        var getDescPtr = Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size);
        var getDesc = Marshal.GetDelegateForFunctionPointer<D3D11GetDescDelegate>(getDescPtr);
        getDesc(texturePointer, out var desc);
        return desc;
    }

    private static string? TryGenerateSampleH264Mp4()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"frameflux_d3d11_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var outputPath = Path.Combine(tempDir, "ippp.mp4");

        foreach (var encoder in new[] { "libopenh264", "libx264", "h264_mf" })
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = $"-y -loglevel error -f lavfi -i testsrc2=size=640x360:rate=30:duration=0.4 -c:v {encoder} \"{outputPath}\"",
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (process is not null &&
                    process.WaitForExit(10000) &&
                    process.ExitCode == 0 &&
                    File.Exists(outputPath) &&
                    new FileInfo(outputPath).Length > 0)
                {
                    return outputPath;
                }
            }
            catch
            {
                break;
            }
        }

        try { Directory.Delete(tempDir, recursive: true); } catch { }
        return null;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void D3D11GetDescDelegate(IntPtr texture, out D3D11Texture2DDesc desc);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    private sealed class StubFfmpegMediaSession(MediaSource source) : IFfmpegMediaSession
    {
        public MediaSource Source { get; } = source;
        public MediaOpenOptions Options { get; } = new();
        public MediaPlaybackState State => MediaPlaybackState.Idle;
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged { add { } remove { } }
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error { add { } remove { } }
        public event EventHandler<MediaVideoFrame>? FrameReceived { add { } remove { } }
        public ValueTask StartAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask StopAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
            new((MediaSnapshot?)null);
        public ValueTask DisposeAsync() => default;
    }
}
