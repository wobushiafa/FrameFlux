using FrameFlux;
using FrameFlux.AwAUI.Rendering.Linux;
using Xunit;

namespace FrameFlux.AwAUI.Tests;

public sealed class LinuxGpuCompositionTests
{
    [Fact]
    public async Task LinuxDmaBufGpuCompositionOutput_SupportsCpuUploadFormatsAndMatchesPlatformProbe()
    {
        await using var output = new LinuxDmaBufGpuCompositionOutput();

        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Nv12));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Yuv420P));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Bgra32));
        Assert.False(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Unknown));
        Assert.False(output.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Unknown));
        Assert.Equal(
            LinuxDmaBufGpuCompositionOutput.IsDmaBufImportSupported,
            output.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Unknown));
        Assert.False(output.IsSupported(interop: null));
    }

    [Fact]
    public async Task LinuxX11NativeSurfaceOutput_SupportsDmaBufAndCpuGpuUploadFormats()
    {
        await using var output = new LinuxX11NativeSurfaceOutput();

        Assert.Equal(MediaFrameStorageKind.DmaBuf, output.PreferredFrameStorage);
        Assert.True(output.Supports(MediaFrameStorageKind.DmaBuf, MediaPixelFormat.Unknown));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Bgra32));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Nv12));
        Assert.True(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Yuv420P));
        Assert.False(output.Supports(MediaFrameStorageKind.CpuMemory, MediaPixelFormat.Unknown));
        Assert.False(output.Supports(MediaFrameStorageKind.D3D11Texture, MediaPixelFormat.Unknown));
    }
}
