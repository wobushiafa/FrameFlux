using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class SharedWebRtcHardwareDevicePoolTests
{
    [Fact]
    public void SharedWebRtcHardwareDevicePool_SharesAndEvictsCleanly()
    {
        var pool = new SharedWebRtcHardwareDevicePool();
        var nextHandle = 500;
        var activeRefs = new Dictionary<IntPtr, int>();

        int Create(out IntPtr handle)
        {
            handle = new IntPtr(nextHandle++);
            activeRefs[handle] = 1;
            return 0;
        }

        IntPtr AddRef(IntPtr handle)
        {
            activeRefs[handle]++;
            return handle;
        }

        void Release(ref IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            activeRefs[handle]--;
            if (activeRefs[handle] == 0)
            {
                activeRefs.Remove(handle);
            }
            handle = IntPtr.Zero;
        }

        Assert.True(pool.TryAcquire("d3d11va", Create, AddRef, Release, out var lease1));
        Assert.True(pool.TryAcquire("d3d11va", Create, AddRef, Release, out var lease2));
        Assert.Equal(lease1!.DeviceContext, lease2!.DeviceContext);
        Assert.Equal(1, pool.ActiveEntryCount);

        lease1.ReportFailure();
        Assert.Equal(0, pool.ActiveEntryCount);

        Assert.True(pool.TryAcquire("d3d11va", Create, AddRef, Release, out var lease3));
        Assert.NotEqual(lease1.DeviceContext, lease3!.DeviceContext);

        lease1.Dispose();
        lease2.Dispose();
        Assert.Equal(1, pool.ActiveEntryCount);

        lease3.Dispose();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Empty(activeRefs);
    }

    [Fact]
    public void FfmpegWebRtcVideoDecoder_ExposesDefaultHardwareMemoryOptions()
    {
        using var decoder = new FfmpegWebRtcVideoDecoder();
        Assert.Equal(MediaHardwareMemoryProfile.Balanced, decoder.HardwareMemoryProfile);
        Assert.Equal(MediaHardwareDeviceSharing.Automatic, decoder.HardwareDeviceSharing);
        Assert.Null(decoder.ExtraHardwareFrames);
    }

    [Fact]
    public void FfmpegWebRtcVideoDecoder_ComputeAdaptivePoolSize_MatchesProfileAndSpsSafely()
    {
        // HighQuality keeps full conservative pool.
        var (hqSize, hqTrimmed) = FfmpegWebRtcVideoDecoder.ComputeAdaptivePoolSize(
            MediaHardwareMemoryProfile.HighQuality, 17, 6, codecRefs: 1, hasBFrames: 0);
        Assert.Equal(23, hqSize);
        Assert.False(hqTrimmed);

        // Balanced WebRTC IPPP (refs=1, has_b=0, extra=3) -> 10 surfaces.
        var (balSize, balTrimmed) = FfmpegWebRtcVideoDecoder.ComputeAdaptivePoolSize(
            MediaHardwareMemoryProfile.Balanced, 17, 3, codecRefs: 1, hasBFrames: 0);
        Assert.Equal(10, balSize);
        Assert.True(balTrimmed);

        // LowMemory WebRTC IPPP (refs=1, has_b=0, extra=2) -> 6 surfaces.
        var (lowSize, lowTrimmed) = FfmpegWebRtcVideoDecoder.ComputeAdaptivePoolSize(
            MediaHardwareMemoryProfile.LowMemory, 17, 2, codecRefs: 1, hasBFrames: 0);
        Assert.Equal(6, lowSize);
        Assert.True(lowTrimmed);

        // HEVC B-frame safety (refs=1, has_b=15) -> never starves even in LowMemory.
        var (hevcSize, hevcTrimmed) = FfmpegWebRtcVideoDecoder.ComputeAdaptivePoolSize(
            MediaHardwareMemoryProfile.LowMemory, 17, 2, codecRefs: 1, hasBFrames: 15);
        Assert.Equal(20, hevcSize);
        Assert.False(hevcTrimmed);

        // Recovery mode (allowAdaptiveTrim = false) -> expands back to full pool.
        var (recSize, recTrimmed) = FfmpegWebRtcVideoDecoder.ComputeAdaptivePoolSize(
            MediaHardwareMemoryProfile.LowMemory, 17, 2, codecRefs: 1, hasBFrames: 0, allowAdaptiveTrim: false);
        Assert.Equal(20, recSize);
        Assert.False(recTrimmed);
    }
}
