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
}
