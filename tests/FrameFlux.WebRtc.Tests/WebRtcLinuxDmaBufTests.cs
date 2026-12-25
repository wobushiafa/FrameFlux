using System.Reflection;
using System.Runtime.InteropServices;
using FrameFlux;
using FrameFlux.WebRtc;
using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class WebRtcLinuxDmaBufTests
{
    private const uint DrmFormatNv12 = 0x3231564E;

    [Fact]
    public void WebRtcMediaFrameLease_ResetDmaBuf_ExposesBufferAndClearsOnDispose()
    {
        var released = false;
        var lease = new WebRtcMediaFrameLease(new IntPtr(0xCAFE), _ => released = true);
        var dmaBuf = CreateSampleDmaBuf(fd: 17);

        lease.ResetDmaBuf(1920, 1080, dmaBuf);

        Assert.Equal(1920, lease.Width);
        Assert.Equal(1080, lease.Height);
        Assert.Equal(MediaFrameStorageKind.DmaBuf, lease.StorageKind);
        Assert.Equal(MediaPixelFormat.Unknown, lease.PixelFormat);
        Assert.False(lease.TryGetCpuBuffer(out _));
        Assert.False(lease.TryGetD3D11Texture(out _));
        Assert.True(lease.TryGetDmaBuf(out var actual));
        Assert.Equal(1, actual.Objects.Length);
        Assert.Equal(17, actual.Objects.Span[0].FileDescriptor);
        Assert.Equal(1, actual.Layers.Length);
        Assert.Equal(DrmFormatNv12, actual.Layers.Span[0].Format);
        Assert.Equal(2, actual.Layers.Span[0].Planes.Length);

        lease.Dispose();

        Assert.True(released);
        Assert.True(lease.IsDisposed);
        Assert.False(lease.TryGetDmaBuf(out _));
    }

    [Fact]
    public unsafe void WebRtcDmaBufDescriptorReader_ReadsTwoPlaneNv12Descriptor()
    {
        var raw = new TestAvDrmFrameDescriptor
        {
            ObjectCount = 1,
            Object0 = new TestAvDrmObjectDescriptor
            {
                FileDescriptor = 42,
                Size = 3_133_440,
                FormatModifier = 0x0100000000000002UL
            },
            LayerCount = 1,
            Layer0 = new TestAvDrmLayerDescriptor
            {
                Format = DrmFormatNv12,
                PlaneCount = 2,
                Plane0 = new TestAvDrmPlaneDescriptor
                {
                    ObjectIndex = 0,
                    Offset = 0,
                    Pitch = 1920
                },
                Plane1 = new TestAvDrmPlaneDescriptor
                {
                    ObjectIndex = 0,
                    Offset = 1920 * 1080,
                    Pitch = 1920
                }
            }
        };

        var parsed = WebRtcDmaBufDescriptorReader.Read((IntPtr)(&raw));

        Assert.Equal(1, parsed.Objects.Length);
        Assert.Equal(42, parsed.Objects.Span[0].FileDescriptor);
        Assert.Equal(3_133_440L, parsed.Objects.Span[0].Size);
        Assert.Equal(0x0100000000000002UL, parsed.Objects.Span[0].FormatModifier);

        Assert.Equal(1, parsed.Layers.Length);
        var layer = parsed.Layers.Span[0];
        Assert.Equal(DrmFormatNv12, layer.Format);
        Assert.Equal(2, layer.Planes.Length);
        Assert.Equal(0, layer.Planes.Span[0].ObjectIndex);
        Assert.Equal(0, layer.Planes.Span[0].Offset);
        Assert.Equal(1920, layer.Planes.Span[0].Pitch);
        Assert.Equal(0, layer.Planes.Span[1].ObjectIndex);
        Assert.Equal(1920 * 1080, layer.Planes.Span[1].Offset);
        Assert.Equal(1920, layer.Planes.Span[1].Pitch);
    }

    [Fact]
    public unsafe void WebRtcDmaBufDescriptorReader_RejectsInvalidDescriptor()
    {
        Assert.Throws<InvalidOperationException>(() => WebRtcDmaBufDescriptorReader.Read(IntPtr.Zero));

        var invalid = new TestAvDrmFrameDescriptor
        {
            ObjectCount = 1,
            Object0 = new TestAvDrmObjectDescriptor { FileDescriptor = -1, Size = 1024 },
            LayerCount = 1,
            Layer0 = new TestAvDrmLayerDescriptor { Format = DrmFormatNv12, PlaneCount = 1 }
        };
        var invalidPtr = (IntPtr)(&invalid);
        Assert.Throws<InvalidOperationException>(() => WebRtcDmaBufDescriptorReader.Read(invalidPtr));
    }

    [Fact]
    public async Task WebRtcMediaPlayer_DmaBuf_DeliverFrame_PresentsDirectly_Or_FallsBackAfterThreeFailures()
    {
        await using var player = new WebRtcMediaPlayer();
        var acceptingOutput = new MockDmaBufVideoOutput(acceptFrames: true);
        player.VideoOutput = acceptingOutput;

        var decoder = player.GetType()
            .GetField("_decoder", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(player) as FfmpegWebRtcVideoDecoder;
        Assert.NotNull(decoder);
        decoder.CanOutputDmaBuf = true;

        player.GetType()
            .GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.SetValue(player, MediaPlaybackState.Playing);

        var okLease = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
        okLease.ResetDmaBuf(1280, 720, CreateSampleDmaBuf(fd: 9));
        player.DeliverFrame(okLease);

        Assert.Equal(1, acceptingOutput.PresentedFrameCount);
        Assert.True(decoder.CanOutputDmaBuf);

        var rejectingOutput = new MockDmaBufVideoOutput(acceptFrames: false);
        player.VideoOutput = rejectingOutput;
        decoder.CanOutputDmaBuf = true;

        for (var i = 0; i < 2; i++)
        {
            var failLease = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
            failLease.ResetDmaBuf(1280, 720, CreateSampleDmaBuf(fd: 10 + i));
            player.DeliverFrame(failLease);
            Assert.True(decoder.CanOutputDmaBuf);
            Assert.True(failLease.IsDisposed);
        }

        var thirdFail = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
        thirdFail.ResetDmaBuf(1280, 720, CreateSampleDmaBuf(fd: 12));
        player.DeliverFrame(thirdFail);
        Assert.False(decoder.CanOutputDmaBuf);
        Assert.True(thirdFail.IsDisposed);
    }

    private static MediaDmaBufFrameBuffer CreateSampleDmaBuf(int fd) =>
        new(
            new[] { new MediaDmaBufObject(fd, 1920 * 1080 * 3 / 2, 0) },
            new[]
            {
                new MediaDmaBufLayer(
                    DrmFormatNv12,
                    new[]
                    {
                        new MediaDmaBufPlane(0, 0, 1920),
                        new MediaDmaBufPlane(0, 1920 * 1080, 1920)
                    })
            });

    private sealed class MockDmaBufVideoOutput(bool acceptFrames) : IMediaVideoOutput
    {
        public int PresentedFrameCount { get; private set; }

        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.DmaBuf;

        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
            storageKind == MediaFrameStorageKind.DmaBuf;

        public bool TryPresent(IMediaFrameLease frame)
        {
            if (!acceptFrames)
            {
                return false;
            }

            PresentedFrameCount++;
            frame.Dispose();
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestAvDrmObjectDescriptor
    {
        public int FileDescriptor;
        public nuint Size;
        public ulong FormatModifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestAvDrmPlaneDescriptor
    {
        public int ObjectIndex;
        public nint Offset;
        public nint Pitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestAvDrmLayerDescriptor
    {
        public uint Format;
        public int PlaneCount;
        public TestAvDrmPlaneDescriptor Plane0;
        public TestAvDrmPlaneDescriptor Plane1;
        public TestAvDrmPlaneDescriptor Plane2;
        public TestAvDrmPlaneDescriptor Plane3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestAvDrmFrameDescriptor
    {
        public int ObjectCount;
        public TestAvDrmObjectDescriptor Object0;
        public TestAvDrmObjectDescriptor Object1;
        public TestAvDrmObjectDescriptor Object2;
        public TestAvDrmObjectDescriptor Object3;
        public int LayerCount;
        public TestAvDrmLayerDescriptor Layer0;
        public TestAvDrmLayerDescriptor Layer1;
        public TestAvDrmLayerDescriptor Layer2;
        public TestAvDrmLayerDescriptor Layer3;
    }
}
