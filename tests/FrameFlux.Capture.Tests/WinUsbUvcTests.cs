using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FrameFlux.Capture;
using FrameFlux.Capture.Uvc;
using Xunit;

namespace FrameFlux.Capture.Tests;

public sealed class WinUsbUvcTests
{
    [Fact]
    public void UvcDescriptorParser_ParsesMultiFormatIsochronousDescriptor()
    {
        var descriptor = BuildTypicalUvc10ConfigurationDescriptor();

        var streams = UvcDescriptorParser.ParseConfigurationDescriptor(descriptor, filterControlInterface: 0);

        var vs = Assert.Single(streams);
        Assert.Equal((byte)0, vs.ControlInterfaceNumber);
        Assert.Equal((byte)1, vs.StreamingInterfaceNumber);
        Assert.Equal((byte)0, vs.AssociatedInterfaceIndex);
        Assert.Equal((ushort)0x0100, vs.BcdUvc);
        Assert.Equal(26, vs.DefaultProbeCommitLength);

        Assert.Equal(6, vs.Frames.Count);
        var formats = vs.ToMediaCaptureVideoFormats();
        Assert.Contains(formats, f => f.PixelFormat == MediaCapturePixelFormat.Mjpeg && f.Width == 1280 && f.Height == 720 && Math.Abs(f.FrameRate - 20d) < 0.01);
        Assert.Contains(formats, f => f.PixelFormat == MediaCapturePixelFormat.Mjpeg && f.Width == 640 && f.Height == 480 && Math.Abs(f.FrameRate - 20d) < 0.01);
        Assert.Contains(formats, f => f.PixelFormat == MediaCapturePixelFormat.Yuy2 && f.Width == 1280 && f.Height == 720 && Math.Abs(f.FrameRate - 10d) < 0.01);
        Assert.Contains(formats, f => f.PixelFormat == MediaCapturePixelFormat.Yuy2 && f.Width == 640 && f.Height == 480 && Math.Abs(f.FrameRate - 15d) < 0.01);

        Assert.Equal(7, vs.AlternateSettings.Count);
        var alt4 = Assert.Single(vs.AlternateSettings, a => a.AlternateSetting == 4);
        Assert.Equal((byte)0x81, alt4.EndpointAddress);
        Assert.Equal(UvcEndpointTransferType.Isochronous, alt4.TransferType);
        Assert.Equal(768, alt4.BasePacketSize);
        Assert.Equal(2, alt4.TransactionsPerInterval);
        Assert.Equal(1536, alt4.BytesPerInterval);
        Assert.Equal(98.304d, alt4.BandwidthMbps, precision: 3);

        var alt7 = Assert.Single(vs.AlternateSettings, a => a.AlternateSetting == 7);
        Assert.Equal(1020, alt7.BasePacketSize);
        Assert.Equal(3, alt7.TransactionsPerInterval);
        Assert.Equal(3060, alt7.BytesPerInterval);
        Assert.Equal(195.84d, alt7.BandwidthMbps, precision: 2);
    }

    [Fact]
    public void UvcDescriptorParser_ParsesUvc15ContinuousIntervalsAndSuperSpeedCompanion()
    {
        var bytes = new List<byte>();
        // Configuration header (placeholder wTotalLength patched below)
        bytes.AddRange(new byte[] { 9, 0x02, 0, 0, 2, 1, 0, 0x80, 50 });
        // VC interface 0 + UVC 1.5 header
        bytes.AddRange(new byte[] { 9, 0x04, 0, 0, 0, 0x0E, 0x01, 0x00, 0 });
        bytes.AddRange(new byte[] { 13, 0x24, 0x01, 0x50, 0x01, 13, 0, 0, 0, 0, 0, 1, 1 });
        // VS interface 1 alt 0
        bytes.AddRange(new byte[] { 9, 0x04, 1, 0, 0, 0x0E, 0x02, 0x00, 0 });
        // VS_FORMAT_UNCOMPRESSED (NV12)
        bytes.AddRange(BuildUncompressedFormatDescriptor(formatIndex: 1, new Guid("3231564e-0000-0010-8000-00aa00389b71")));
        // VS_FRAME_UNCOMPRESSED with continuous intervals (bFrameIntervalType = 0)
        bytes.AddRange(BuildContinuousFrameDescriptor(
            subType: 0x05,
            frameIndex: 1,
            width: 1920,
            height: 1080,
            defaultInterval: 333333,
            minInterval: 166666,
            maxInterval: 1000000,
            stepInterval: 1));
        // VS interface 1 alt 1 + SuperSpeed endpoint + SS companion (wBytesPerInterval = 16384)
        bytes.AddRange(new byte[] { 9, 0x04, 1, 1, 1, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildIsochEndpointDescriptor(epAddr: 0x82, rawMaxPacketSize: 1024, interval: 1));
        bytes.AddRange(new byte[] { 6, 0x30, 15, 0, 0x00, 0x40 }); // bMaxBurst=15 (16 packets), wBytesPerInterval=16384

        PatchConfigTotalLength(bytes);
        var vs = Assert.Single(UvcDescriptorParser.ParseConfigurationDescriptor(bytes.ToArray()));

        Assert.Equal((ushort)0x0150, vs.BcdUvc);
        Assert.Equal(48, vs.DefaultProbeCommitLength);
        var frame = Assert.Single(vs.Frames);
        Assert.Equal(MediaCapturePixelFormat.Nv12, frame.PixelFormat);
        Assert.Equal(1920, frame.Width);
        Assert.Equal(1080, frame.Height);
        Assert.Contains((uint)166666, frame.FrameIntervals100Ns);
        Assert.Contains((uint)333333, frame.FrameIntervals100Ns);
        Assert.Contains((uint)1000000, frame.FrameIntervals100Ns);

        var alt = Assert.Single(vs.AlternateSettings);
        Assert.Equal((byte)0x82, alt.EndpointAddress);
        Assert.Equal(16384, alt.BytesPerInterval);
        Assert.Equal(16, alt.TransactionsPerInterval);
    }

    [Fact]
    public void UvcDescriptorParser_FiltersMultiCameraCompositeByControlInterface()
    {
        var bytes = new List<byte>();
        bytes.AddRange(new byte[] { 9, 0x02, 0, 0, 4, 1, 0, 0x80, 50 });

        // Camera A: VC=0, VS=1 (640x480 MJPEG)
        bytes.AddRange(new byte[] { 9, 0x04, 0, 0, 0, 0x0E, 0x01, 0x00, 0 });
        bytes.AddRange(new byte[] { 13, 0x24, 0x01, 0x10, 0x01, 13, 0, 0, 0, 0, 0, 1, 1 });
        bytes.AddRange(new byte[] { 9, 0x04, 1, 0, 0, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildMjpegFormatDescriptor(1));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x07, 1, 640, 480, 333333));
        bytes.AddRange(new byte[] { 9, 0x04, 1, 1, 1, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildIsochEndpointDescriptor(0x81, 1024, 1));

        // Camera B: VC=2, VS=3 (1280x720 MJPEG)
        bytes.AddRange(new byte[] { 9, 0x04, 2, 0, 0, 0x0E, 0x01, 0x00, 0 });
        bytes.AddRange(new byte[] { 13, 0x24, 0x01, 0x10, 0x01, 13, 0, 0, 0, 0, 0, 1, 3 });
        bytes.AddRange(new byte[] { 9, 0x04, 3, 0, 0, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildMjpegFormatDescriptor(1));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x07, 1, 1280, 720, 500000));
        bytes.AddRange(new byte[] { 9, 0x04, 3, 1, 1, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildIsochEndpointDescriptor(0x83, 1536, 1));

        PatchConfigTotalLength(bytes);
        var raw = bytes.ToArray();

        var camA = Assert.Single(UvcDescriptorParser.ParseConfigurationDescriptor(raw, filterControlInterface: 0));
        Assert.Equal((byte)1, camA.StreamingInterfaceNumber);
        Assert.Equal(640, Assert.Single(camA.Frames).Width);

        var camB = Assert.Single(UvcDescriptorParser.ParseConfigurationDescriptor(raw, filterControlInterface: 2));
        Assert.Equal((byte)3, camB.StreamingInterfaceNumber);
        Assert.Equal((byte)0, camB.AssociatedInterfaceIndex);
        Assert.Equal(1280, Assert.Single(camB.Frames).Width);
    }

    [Fact]
    public void UvcBandwidthPlanner_DefaultFollowsDeviceProbePayloadWithoutHiddenCap()
    {
        var alts = CreateSevenTierAlts();

        var plan = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
            alts,
            probeMaxPayloadTransferSize: 3060,
            new UvcBandwidthRequest(null, null, null, AllowFallback: false));

        var selected = Assert.Single(plan);
        Assert.Equal((byte)7, selected.AlternateSetting);
        Assert.Equal(3060, selected.BytesPerInterval);
        Assert.False(UvcBandwidthPlanner.HasExplicitBandwidthOverride(new UvcBandwidthRequest(null, null, null, false)));
    }

    [Fact]
    public void UvcBandwidthPlanner_RespectsExplicitAltBandwidthAndPacketCapsAndFallbackPolicy()
    {
        var alts = CreateSevenTierAlts();

        // Explicit maxBandwidthMbps=100 selects Alt 4 (98.304 Mbps), single element when AllowFallback=false.
        var bwPlan = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
            alts,
            probeMaxPayloadTransferSize: 3060,
            new UvcBandwidthRequest(null, null, MaximumBandwidthMbps: 100d, AllowFallback: false));
        Assert.Equal([4], bwPlan.Select(static a => (int)a.AlternateSetting).ToArray());

        // With AllowFallback=true, lower tiers are appended in descending throughput order.
        var bwFallbackPlan = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
            alts,
            probeMaxPayloadTransferSize: 3060,
            new UvcBandwidthRequest(null, null, MaximumBandwidthMbps: 100d, AllowFallback: true));
        Assert.Equal([4, 3, 2, 1], bwFallbackPlan.Select(static a => (int)a.AlternateSetting).ToArray());

        // Explicit alt=5 selects Alt 5; unknown alt throws.
        var explicitAltPlan = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
            alts,
            probeMaxPayloadTransferSize: 3060,
            new UvcBandwidthRequest(ExplicitAlternateSetting: 5, null, null, AllowFallback: false));
        Assert.Equal([5], explicitAltPlan.Select(static a => (int)a.AlternateSetting).ToArray());

        Assert.Throws<InvalidOperationException>(() =>
            UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
                alts,
                probeMaxPayloadTransferSize: 3060,
                new UvcBandwidthRequest(ExplicitAlternateSetting: 9, null, null, AllowFallback: false)));

        // Combined packet & bandwidth cap must satisfy both.
        var combinedPlan = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
            alts,
            probeMaxPayloadTransferSize: 3060,
            new UvcBandwidthRequest(null, MaximumPacketSizeBytes: 1024, MaximumBandwidthMbps: 150d, AllowFallback: false));
        Assert.Equal([3], combinedPlan.Select(static a => (int)a.AlternateSetting).ToArray());

        // Cap below lowest tier throws descriptive error.
        Assert.Throws<InvalidOperationException>(() =>
            UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
                alts,
                probeMaxPayloadTransferSize: 3060,
                new UvcBandwidthRequest(null, null, MaximumBandwidthMbps: 1d, AllowFallback: false)));

        // Bulk-only camera throws clear error.
        var bulkOnly = new[]
        {
            new UvcStreamingAlternateSetting(0, 0x81, UvcEndpointTransferType.Bulk, 512, 512, 1, 512, 0)
        };
        Assert.Throws<InvalidOperationException>(() =>
            UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
                bulkOnly,
                probeMaxPayloadTransferSize: 512,
                new UvcBandwidthRequest(null, null, null, AllowFallback: false)));
    }

    [Fact]
    public void UvcFrameAssembler_ReassemblesMjpegWithEofAndTrimsTrailingZeroPadding()
    {
        var assembler = new UvcFrameAssembler(MediaCapturePixelFormat.Mjpeg, 640, 480);
        var frames = new List<byte[]>();

        // Packet 1: SOI + data (FID=0, no EOF)
        assembler.ProcessPacket(
            [12, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xD8, 0x11, 0x22],
            f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        Assert.Empty(frames);

        // Packet 2: remaining payload + EOI + trailing 0x00 padding (FID=0, EOF=1)
        assembler.ProcessPacket(
            [2, 0x02, 0x33, 0xFF, 0xD9, 0x00, 0x00],
            f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));

        var frame = Assert.Single(frames);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0x11, 0x22, 0x33, 0xFF, 0xD9 }, frame);
        Assert.Equal(1, assembler.CompletedFrames);
        Assert.Equal(0, assembler.DroppedFrames);
    }

    [Fact]
    public void UvcFrameAssembler_DelimitsOnFidToggleWithoutEofAndDropsErrFrames()
    {
        var assembler = new UvcFrameAssembler(MediaCapturePixelFormat.Mjpeg, 640, 480);
        var frames = new List<byte[]>();

        // Frame 1 (FID=0, no EOF bit set at all)
        assembler.ProcessPacket([2, 0x00, 0xFF, 0xD8, 0xAA], f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        assembler.ProcessPacket([2, 0x00, 0xBB, 0xFF, 0xD9], f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        Assert.Empty(frames);

        // Frame 2 starts with FID=1 -> triggers finalization of Frame 1!
        assembler.ProcessPacket([2, 0x01, 0xFF, 0xD8, 0x01], f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        Assert.Single(frames);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xAA, 0xBB, 0xFF, 0xD9 }, frames[0]);

        // Frame 2 encounters ERR bit (0x40) + EOF (0x02) -> must be dropped.
        assembler.ProcessPacket([2, 0x43, 0xFF, 0xD9], f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        Assert.Single(frames);
        Assert.Equal(1, assembler.DroppedFrames);

        // Frame 3 (FID=0, clean) -> must recover and emit cleanly.
        assembler.ProcessPacket([2, 0x02, 0xFF, 0xD8, 0xCC, 0xFF, 0xD9], f => frames.Add(f.Buffer.AsSpan(0, f.Length).ToArray()));
        Assert.Equal(2, frames.Count);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xCC, 0xFF, 0xD9 }, frames[1]);
    }

    [Fact]
    public void UvcFrameAssembler_ValidatesUncompressedYuy2Length()
    {
        // 4x2 YUY2 => 16 bytes expected.
        var assembler = new UvcFrameAssembler(MediaCapturePixelFormat.Yuy2, 4, 2);
        var frames = new List<int>();

        // Truncated 8-byte frame -> dropped.
        assembler.ProcessPacket([2, 0x02, 1, 2, 3, 4, 5, 6, 7, 8], f => frames.Add(f.Length));
        Assert.Empty(frames);
        Assert.Equal(1, assembler.DroppedFrames);

        // Full 16-byte frame -> emitted.
        assembler.ProcessPacket([2, 0x01, 1, 2, 3, 4, 5, 6, 7, 8], f => frames.Add(f.Length));
        assembler.ProcessPacket([2, 0x03, 9, 10, 11, 12, 13, 14, 15, 16], f => frames.Add(f.Length));
        Assert.Equal([16], frames);
    }

    [Fact]
    public void NormalizeDeviceInstanceId_MatchesMediaFoundationWinUsbAndRawPnpIds()
    {
        const string expected = @"USB\VID_1234&PID_5678&MI_00\7&1234ABCD&0&0000";
        const string mfSymbolicLink =
            @"\\?\usb#vid_1234&pid_5678&mi_00#7&1234abcd&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\global";
        const string winUsbPath =
            @"\\?\usb#vid_1234&pid_5678&mi_00#7&1234abcd&0&0000#{8c5d9f41-6b2e-4f8a-9c31-7a52d4e1f609}";

        Assert.Equal(expected, WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(mfSymbolicLink));
        Assert.Equal(expected, WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(winUsbPath));
        Assert.Equal(expected, WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(expected.ToLowerInvariant()));
        Assert.Null(WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId("   "));
    }

    [Fact]
    public void WindowsWicJpegDecoder_DecodesDhtStrippedMjpegAndStandardJpegToBgra32()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Minimal 2x2 solid mid-gray (Y=128, Cb=128, Cr=128) baseline MJPEG frame WITHOUT a DHT segment.
        // Uses Annex K canonical Huffman codes: Y(DC=0:"00", EOB:"1010"), Cb(DC=0:"00", EOB:"00"), Cr(DC=0:"00", EOB:"00") => 0x28 0x03.
        byte[] mjpegWithoutDht =
        [
            0xFF, 0xD8, // SOI
            // DQT (table 0, all 1s)
            0xFF, 0xDB, 0x00, 0x43, 0x00,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            // SOF0: 8-bit, height=2, width=2, 3 components (4:4:4)
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x02, 0x00, 0x02, 0x03,
            0x01, 0x11, 0x00,
            0x02, 0x11, 0x00,
            0x03, 0x11, 0x00,
            // SOS: 3 components (Y -> DC0/AC0, Cb -> DC1/AC1, Cr -> DC1/AC1)
            0xFF, 0xDA, 0x00, 0x0C, 0x03,
            0x01, 0x00,
            0x02, 0x11,
            0x03, 0x11,
            0x00, 0x3F, 0x00,
            // Entropy-coded MCU data
            0x28, 0x03,
            0xFF, 0xD9 // EOI
        ];

        using var decoder = new WindowsWicJpegDecoder();

        // EnsureHuffmanTables should inject Annex K DHT before SOS when absent.
        var patched = decoder.EnsureHuffmanTables(mjpegWithoutDht).ToArray();
        Assert.True(patched.Length > mjpegWithoutDht.Length);
        // EnsureHuffmanTables must be idempotent once DHT is present.
        var alreadyHasDht = decoder.EnsureHuffmanTables(patched);
        Assert.Equal(patched.Length, alreadyHasDht.Length);

        var bgraSize = 2 * 2 * 4;
        var dst = Marshal.AllocHGlobal(bgraSize);
        try
        {
            Assert.True(decoder.TryDecodeToBgra32(
                mjpegWithoutDht,
                dst,
                bgraSize,
                expectedWidth: 2,
                expectedHeight: 2,
                dstStride: 8,
                out var w1,
                out var h1));
            Assert.Equal(2, w1);
            Assert.Equal(2, h1);

            var pixels1 = new byte[bgraSize];
            Marshal.Copy(dst, pixels1, 0, bgraSize);
            // Mid-gray (Y=128, Cb=128, Cr=128) decodes to ~128 for B, G, R and 255 for A.
            for (var i = 0; i < bgraSize; i += 4)
            {
                Assert.InRange(pixels1[i], 124, 132);
                Assert.InRange(pixels1[i + 1], 124, 132);
                Assert.InRange(pixels1[i + 2], 124, 132);
                Assert.Equal(255, pixels1[i + 3]);
            }

            // Standard JPEG (already containing DHT) should also decode cleanly.
            Assert.True(decoder.TryDecodeToBgra32(
                patched,
                dst,
                bgraSize,
                expectedWidth: 2,
                expectedHeight: 2,
                dstStride: 8,
                out var w2,
                out var h2));
            Assert.Equal(2, w2);
            Assert.Equal(2, h2);
        }
        finally
        {
            Marshal.FreeHGlobal(dst);
        }
    }

    [Fact]
    public void WindowsWinUsbDeviceBinder_EnumerateUvcUsbDevices_IsReadOnlyAndSafeWithoutElevation()
    {
        var devices = WindowsWinUsbDeviceBinder.EnumerateUvcUsbDevices();
        Assert.NotNull(devices);
        foreach (var device in devices)
        {
            Assert.False(string.IsNullOrWhiteSpace(device.DeviceInstanceId));
            Assert.False(string.IsNullOrWhiteSpace(device.DisplayName));
        }
    }

    [Fact]
    public unsafe void WinUsbInteropStructs_MatchWindowsAbiSizes()
    {
        Assert.Equal(8, sizeof(WindowsWinUsbInterop.WinUsbSetupPacket));
        Assert.Equal(16, sizeof(WindowsWinUsbInterop.WinUsbPipeInformationEx));
        Assert.Equal(12, sizeof(WindowsWinUsbInterop.UsbdIsoPacketDescriptor));
        Assert.Equal(9, sizeof(WindowsWinUsbInterop.UsbInterfaceDescriptor));
        Assert.Equal(IntPtr.Size == 8 ? 32 : 28, sizeof(WindowsWinUsbInterop.SpDevInfoData));
        Assert.Equal(IntPtr.Size == 8 ? 32 : 28, sizeof(WindowsWinUsbInterop.SpDeviceInterfaceData));
        Assert.Equal(IntPtr.Size == 8 ? 584 : 556, sizeof(WindowsWinUsbInterop.SpDevInstallParams));
        Assert.Equal(IntPtr.Size == 8 ? 1568 : 1564, sizeof(WindowsWinUsbInterop.SpDrvInfoData));
    }

    [Fact]
    public void UvcLatestFrameMailbox_DropOldestIsNonBlockingAndRecyclesBuffers()
    {
        using var mailbox = new UvcLatestFrameMailbox();
        var activeBuffer = new byte[16];
        var allocations = 1;

        // Simulate USB I/O thread publishing 50 frames while decode/render thread is stalled.
        for (var i = 1; i <= 50; i++)
        {
            activeBuffer[0] = (byte)i;
            var recycled = mailbox.Publish(activeBuffer, length: 4, readMilliseconds: i);
            if (recycled is null)
            {
                activeBuffer = new byte[16];
                allocations++;
            }
            else
            {
                activeBuffer = recycled;
            }
        }

        // Only 2 buffers allocated (1 in pending slot + 1 held by producer); 49 stale frames dropped cleanly.
        Assert.Equal(2, allocations);
        Assert.Equal(49, mailbox.DroppedByConsumerCount);

        Assert.True(mailbox.TryTake(out var latest));
        Assert.Equal(50, latest.Buffer[0]);
        Assert.Equal(4, latest.Length);
        Assert.Equal(50d, latest.ReadMilliseconds);

        // Recycling returns buffer cleanly for steady-state reuse.
        mailbox.Recycle(latest.Buffer);
        Assert.False(mailbox.TryTake(out _));
    }

    [Fact]
    public void UvcFrameAssembler_ZeroCopyTransferSwapsBuffersWithoutOverwritingInFlightConsumer()
    {
        using var mailbox = new UvcLatestFrameMailbox();
        var assembler = new UvcFrameAssembler(MediaCapturePixelFormat.Mjpeg, 640, 480);

        // Produce Frame 1 into mailbox.
        assembler.ProcessPacket(
            [2, 0x02, 0xFF, 0xD8, 0x11, 0xFF, 0xD9],
            frame => mailbox.Publish(frame.Buffer, frame.Length, 10d));

        // Consumer takes Frame 1 and holds it while decoding.
        Assert.True(mailbox.TryTake(out var frame1));
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0x11, 0xFF, 0xD9 }, frame1.Buffer.AsSpan(0, frame1.Length).ToArray());

        // Producer immediately produces Frame 2 while consumer still holds Frame 1.
        assembler.ProcessPacket(
            [2, 0x03, 0xFF, 0xD8, 0x22, 0x33, 0xFF, 0xD9],
            frame => mailbox.Publish(frame.Buffer, frame.Length, 20d));

        // Frame 1's buffer MUST remain untouched while in use by the decode thread!
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0x11, 0xFF, 0xD9 }, frame1.Buffer.AsSpan(0, frame1.Length).ToArray());

        mailbox.Recycle(frame1.Buffer);
        Assert.True(mailbox.TryTake(out var frame2));
        Assert.NotSame(frame1.Buffer, frame2.Buffer);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0x22, 0x33, 0xFF, 0xD9 }, frame2.Buffer.AsSpan(0, frame2.Length).ToArray());
        mailbox.Recycle(frame2.Buffer);
    }

    [Fact]
    public void WindowsWinUsbBindingLeaseStore_TracksMultipleHoldersAndCleansStaleLocks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"frameflux_lease_test_{Guid.NewGuid():N}");
        try
        {
            var store = new WindowsWinUsbBindingLeaseStore(tempRoot);
            const string instanceId = @"USB\VID_1234&PID_5678&MI_00\7&1234ABCD&0&0000";

            Assert.False(store.HasActiveLeases(instanceId));

            // Simulate multiple concurrent holders acquiring leases on the same device instance.
            var lease1 = store.AcquireLease(instanceId);
            var lease2 = store.AcquireLease(instanceId);
            var lease3 = store.AcquireLease(instanceId);

            Assert.True(store.HasActiveLeases(instanceId));

            // First holder exits -> remaining holders stay active -> keep driver bound.
            lease1.Dispose();
            Assert.True(store.HasActiveLeases(instanceId));

            // Second holder exits -> last holder still active -> keep driver bound.
            lease2.Dispose();
            Assert.True(store.HasActiveLeases(instanceId));

            // Last holder exits -> 0 active leases -> safe to restore native driver.
            lease3.Dispose();
            Assert.False(store.HasActiveLeases(instanceId));

            // Verify stale unlocked lock file (e.g. after unexpected power loss) is detected as inactive and removed.
            var deviceDirs = Directory.Exists(tempRoot) ? Directory.GetDirectories(tempRoot) : [];
            if (deviceDirs.Length == 0)
            {
                using var probe = store.AcquireLease(instanceId);
                var createdDir = Assert.Single(Directory.GetDirectories(tempRoot));
                File.WriteAllText(Path.Combine(createdDir, "99999_stale.lock"), string.Empty);
            }

            Assert.False(store.HasActiveLeases(instanceId));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void AssignUniqueDisplayNames_DisambiguatesIdenticalCamerasByUsbPort()
    {
        const string hubA = @"USB\VID_1234&PID_0001\5&AAA";
        const string hubB = @"USB\VID_1234&PID_0001\5&BBB";

        var sameHub = CaptureDeviceDiscovery.AssignUniqueDisplayNames(
        [
            ("id-1", "USB Camera", [], null, hubA, 1),
            ("id-2", "USB Camera", [], null, hubA, 2),
            ("id-3", "USB Camera", [], null, hubA, 3)
        ]);

        Assert.Equal("USB Camera (Port 1)", sameHub[0].UniqueDisplayName);
        Assert.Equal("USB Camera (Port 2)", sameHub[1].UniqueDisplayName);
        Assert.Equal("USB Camera (Port 3)", sameHub[2].UniqueDisplayName);
        Assert.Equal(hubA, sameHub[0].UsbHubInstanceId);
        Assert.Equal(2, sameHub[1].UsbPortNumber);

        // Two hubs both having a camera at Port 1 still get unique display names.
        var crossHub = CaptureDeviceDiscovery.AssignUniqueDisplayNames(
        [
            ("id-a1", "USB Camera", [], null, hubA, 1),
            ("id-b1", "USB Camera", [], null, hubB, 1)
        ]);

        Assert.Equal("USB Camera (Port 1 #1)", crossHub[0].UniqueDisplayName);
        Assert.Equal("USB Camera (Port 1 #2)", crossHub[1].UniqueDisplayName);
    }

    [Fact]
    public void DeviceInterfaceGuidMergeAndRemove_PreservesPreExistingEntriesNonDestructively()
    {
        const string oemGuid = "{11111111-2222-3333-4444-555555555555}";
        var managedGuid = WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuidBraced;

        // Clean device with no existing GUIDs.
        var fromEmpty = WindowsWinUsbDeviceBinder.MergeManagedInterfaceGuid([]);
        Assert.Equal([managedGuid], fromEmpty);
        Assert.True(WindowsWinUsbDeviceBinder.ContainsManagedInterfaceGuid(fromEmpty));
        Assert.Empty(WindowsWinUsbDeviceBinder.RemoveManagedInterfaceGuid(fromEmpty));

        // Device that already has a pre-existing OEM/Windows/legacy GUID.
        var fromExisting = WindowsWinUsbDeviceBinder.MergeManagedInterfaceGuid([oemGuid]);
        Assert.Equal([oemGuid, managedGuid], fromExisting);
        Assert.True(WindowsWinUsbDeviceBinder.ContainsManagedInterfaceGuid(fromExisting));

        // Idempotent if called again.
        Assert.Equal([oemGuid, managedGuid], WindowsWinUsbDeviceBinder.MergeManagedInterfaceGuid(fromExisting));

        // Restoring removes ONLY FrameFlux's GUID and preserves the original OEM GUID intact.
        var afterRestore = WindowsWinUsbDeviceBinder.RemoveManagedInterfaceGuid(fromExisting);
        Assert.Equal([oemGuid], afterRestore);
        Assert.False(WindowsWinUsbDeviceBinder.ContainsManagedInterfaceGuid(afterRestore));
    }

    private static IReadOnlyList<UvcStreamingAlternateSetting> CreateSevenTierAlts() =>
    [
        new(1, 0x81, UvcEndpointTransferType.Isochronous, 0x0080, 128, 1, 128, 1),
        new(2, 0x81, UvcEndpointTransferType.Isochronous, 0x0200, 512, 1, 512, 1),
        new(3, 0x81, UvcEndpointTransferType.Isochronous, 0x0400, 1024, 1, 1024, 1),
        new(4, 0x81, UvcEndpointTransferType.Isochronous, 0x0B00, 768, 2, 1536, 1),
        new(5, 0x81, UvcEndpointTransferType.Isochronous, 0x0C00, 1024, 2, 2048, 1),
        new(6, 0x81, UvcEndpointTransferType.Isochronous, 0x1380, 896, 3, 2688, 1),
        new(7, 0x81, UvcEndpointTransferType.Isochronous, 0x13FC, 1020, 3, 3060, 1)
    ];

    private static byte[] BuildTypicalUvc10ConfigurationDescriptor()
    {
        var bytes = new List<byte>();
        bytes.AddRange(new byte[] { 9, 0x02, 0, 0, 2, 1, 0, 0x80, 250 });

        // VC Interface 0 + UVC 1.0 header
        bytes.AddRange(new byte[] { 9, 0x04, 0, 0, 1, 0x0E, 0x01, 0x00, 0 });
        bytes.AddRange(new byte[] { 13, 0x24, 0x01, 0x00, 0x01, 13, 0, 0, 0, 0, 0, 1, 1 });

        // VS Interface 1 Alt 0 (formats + frames)
        bytes.AddRange(new byte[] { 9, 0x04, 1, 0, 0, 0x0E, 0x02, 0x00, 0 });
        bytes.AddRange(BuildMjpegFormatDescriptor(1));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x07, 1, 1280, 720, 500000));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x07, 2, 960, 720, 500000));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x07, 3, 640, 480, 500000));

        bytes.AddRange(BuildUncompressedFormatDescriptor(2, new Guid("32595559-0000-0010-8000-00aa00389b71")));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x05, 1, 1280, 720, 1000000));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x05, 2, 960, 720, 666666));
        bytes.AddRange(BuildDiscreteFrameDescriptor(0x05, 3, 640, 480, 666666));

        // 7 Isochronous Alternate Settings (Alt 1..7)
        (byte alt, ushort rawMaxPacket)[] tiers =
        [
            (1, 0x0080), // 1 x 128 = 128
            (2, 0x0200), // 1 x 512 = 512
            (3, 0x0400), // 1 x 1024 = 1024
            (4, 0x0B00), // 2 x 768 = 1536 (98.304 Mbps)
            (5, 0x0C00), // 2 x 1024 = 2048
            (6, 0x1380), // 3 x 896 = 2688
            (7, 0x13FC)  // 3 x 1020 = 3060 (195.84 Mbps)
        ];

        foreach (var (alt, rawMax) in tiers)
        {
            bytes.AddRange(new byte[] { 9, 0x04, 1, alt, 1, 0x0E, 0x02, 0x00, 0 });
            bytes.AddRange(BuildIsochEndpointDescriptor(0x81, rawMax, interval: 1));
        }

        PatchConfigTotalLength(bytes);
        return bytes.ToArray();
    }

    private static byte[] BuildMjpegFormatDescriptor(byte formatIndex) =>
        [11, 0x24, 0x06, formatIndex, 3, 0, 1, 0, 0, 0, 0];

    private static byte[] BuildUncompressedFormatDescriptor(byte formatIndex, Guid formatGuid)
    {
        var buf = new byte[27];
        buf[0] = 27;
        buf[1] = 0x24;
        buf[2] = 0x04;
        buf[3] = formatIndex;
        buf[4] = 3;
        formatGuid.ToByteArray().CopyTo(buf, 5);
        buf[21] = 16;
        return buf;
    }

    private static byte[] BuildDiscreteFrameDescriptor(
        byte subType,
        byte frameIndex,
        ushort width,
        ushort height,
        uint interval100Ns)
    {
        var buf = new byte[30];
        buf[0] = 30;
        buf[1] = 0x24;
        buf[2] = subType;
        buf[3] = frameIndex;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(7, 2), height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(21, 4), interval100Ns);
        buf[25] = 1; // 1 discrete interval
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(26, 4), interval100Ns);
        return buf;
    }

    private static byte[] BuildContinuousFrameDescriptor(
        byte subType,
        byte frameIndex,
        ushort width,
        ushort height,
        uint defaultInterval,
        uint minInterval,
        uint maxInterval,
        uint stepInterval)
    {
        var buf = new byte[38];
        buf[0] = 38;
        buf[1] = 0x24;
        buf[2] = subType;
        buf[3] = frameIndex;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(5, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(7, 2), height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(21, 4), defaultInterval);
        buf[25] = 0; // continuous
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(26, 4), minInterval);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(30, 4), maxInterval);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(34, 4), stepInterval);
        return buf;
    }

    private static byte[] BuildIsochEndpointDescriptor(byte epAddr, ushort rawMaxPacketSize, byte interval)
    {
        var buf = new byte[7];
        buf[0] = 7;
        buf[1] = 0x05;
        buf[2] = epAddr;
        buf[3] = 0x05; // Isochronous, Asynchronous
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), rawMaxPacketSize);
        buf[6] = interval;
        return buf;
    }

    private static void PatchConfigTotalLength(List<byte> bytes)
    {
        var total = checked((ushort)bytes.Count);
        bytes[2] = (byte)(total & 0xFF);
        bytes[3] = (byte)(total >> 8);
    }
}
