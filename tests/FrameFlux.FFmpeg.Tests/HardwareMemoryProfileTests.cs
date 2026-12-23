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
