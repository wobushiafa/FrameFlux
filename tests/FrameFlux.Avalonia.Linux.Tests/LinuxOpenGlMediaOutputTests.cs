using Avalonia.Media;
using Xunit;

namespace FrameFlux.Avalonia.Linux.Tests;

public sealed class LinuxOpenGlMediaOutputTests
{
    [Fact]
    public void NativeSurface_PrefersDmaBufAndSupportsCpuBgraFrames()
    {
        using var output = new LinuxNativeSurfaceMediaOutput();

        Assert.Equal(MediaFrameStorageKind.DmaBuf, output.PreferredFrameStorage);
        Assert.True(output.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Nv12));
        Assert.True(output.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Unknown));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Bgra32));
        Assert.False(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Nv12));
        Assert.False(output.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Nv12));
    }

    [Fact]
    public void Uniform_PreservesSourceAspectRatio()
    {
        var vertices = LinuxOpenGlMediaOutput.BuildVertices(
            1920,
            1080,
            1000,
            1000,
            Stretch.Uniform);

        Assert.Equal(-1f, vertices[0]);
        Assert.Equal(0.5625f, vertices[1], 4);
        Assert.Equal(-0.5625f, vertices[5], 4);
        Assert.Equal(1f, vertices[8]);
    }

    [Fact]
    public void UniformToFill_CropsWideSourceCoordinates()
    {
        var vertices = LinuxOpenGlMediaOutput.BuildVertices(
            1920,
            1080,
            1000,
            1000,
            Stretch.UniformToFill);

        Assert.Equal(0.21875f, vertices[2], 4);
        Assert.Equal(0.78125f, vertices[10], 4);
        Assert.Equal(-1f, vertices[0]);
        Assert.Equal(1f, vertices[1]);
    }

    [Fact]
    public void None_UsesSourcePixelSizeRelativeToTarget()
    {
        var vertices = LinuxOpenGlMediaOutput.BuildVertices(
            640,
            360,
            1280,
            720,
            Stretch.None);

        Assert.Equal(-0.5f, vertices[0]);
        Assert.Equal(0.5f, vertices[1]);
        Assert.Equal(0.5f, vertices[8]);
        Assert.Equal(-0.5f, vertices[5]);
    }

    [Fact]
    public void SharedLinuxX11EglDisplayPool_SharesContextAndReleasesOnLastDispose()
    {
        var pool = new SharedLinuxX11EglDisplayPool();
        var nextId = 10;
        var created = 0;
        var destroyed = new List<IntPtr>();

        SharedLinuxX11EglResources Create()
        {
            created++;
            var id = new IntPtr(nextId++);
            return new SharedLinuxX11EglResources(id, id + 100, id + 200, id + 300, 0x21);
        }

        void Destroy(SharedLinuxX11EglResources resources) => destroyed.Add(resources.XDisplay);

        var lease1 = pool.Acquire(Create, Destroy);
        var lease2 = pool.Acquire(Create, Destroy);

        Assert.Equal(1, created);
        Assert.Equal(lease1.Resources, lease2.Resources);
        Assert.Equal(1, pool.ActiveEntryCount);

        lease1.Dispose();
        Assert.Empty(destroyed);
        Assert.Equal(1, pool.ActiveEntryCount);

        lease2.Dispose();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Single(destroyed);
        Assert.Equal(lease1.Resources.XDisplay, destroyed[0]);
    }

    [Fact]
    public void SharedLinuxX11EglDisplayPool_ReportFailureEvictsOnlyStaleGeneration()
    {
        var pool = new SharedLinuxX11EglDisplayPool();
        var nextId = 50;
        var destroyed = new List<IntPtr>();

        SharedLinuxX11EglResources Create()
        {
            var id = new IntPtr(nextId++);
            return new SharedLinuxX11EglResources(id, id + 100, id + 200, id + 300, 0x21);
        }

        void Destroy(SharedLinuxX11EglResources resources) => destroyed.Add(resources.XDisplay);

        var lease1 = pool.Acquire(Create, Destroy);
        var lease2 = pool.Acquire(Create, Destroy);

        lease1.ReportFailure();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Empty(destroyed); // Still held by lease1/lease2 until both dispose.

        var lease3 = pool.Acquire(Create, Destroy);
        Assert.NotEqual(lease1.Resources.XDisplay, lease3.Resources.XDisplay);
        Assert.Equal(1, pool.ActiveEntryCount);

        // Stale gen 1 failure/dispose must not evict gen 2.
        lease2.ReportFailure();
        lease1.Dispose();
        lease2.Dispose();
        Assert.Single(destroyed);
        Assert.Equal(lease1.Resources.XDisplay, destroyed[0]);
        Assert.Equal(1, pool.ActiveEntryCount);

        lease3.Dispose();
        Assert.Equal(0, pool.ActiveEntryCount);
        Assert.Equal(2, destroyed.Count);
    }

    [Fact]
    public void NativeSurface_ConfigureVideoOptionsControlsDisplayContextSharing()
    {
        using var output = new LinuxNativeSurfaceMediaOutput();
        Assert.True(output.SharesDisplayContext);

        output.ConfigureVideoOptions(new MediaVideoOptions
        {
            HardwareMemoryProfile = MediaHardwareMemoryProfile.HighQuality
        });
        Assert.True(output.SharesDisplayContext);

        output.ConfigureVideoOptions(new MediaVideoOptions
        {
            HardwareDeviceSharing = MediaHardwareDeviceSharing.Dedicated
        });
        Assert.False(output.SharesDisplayContext);

        output.ConfigureVideoOptions(new MediaVideoOptions
        {
            HardwareMemoryProfile = MediaHardwareMemoryProfile.LowMemory
        });
        Assert.True(output.SharesDisplayContext);
    }
}
