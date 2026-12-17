using System.Buffers.Binary;

namespace FrameFlux.Capture.Uvc;

internal enum UvcEndpointTransferType
{
    Isochronous = 1,
    Bulk = 2
}

internal sealed record UvcFrameDescriptor(
    byte FormatIndex,
    byte FrameIndex,
    MediaCapturePixelFormat PixelFormat,
    int Width,
    int Height,
    uint DefaultFrameInterval100Ns,
    IReadOnlyList<uint> FrameIntervals100Ns,
    uint MaxVideoFrameBufferSize,
    uint MaxBitRate);

internal sealed record UvcStreamingAlternateSetting(
    byte AlternateSetting,
    byte EndpointAddress,
    UvcEndpointTransferType TransferType,
    ushort RawMaxPacketSize,
    int BasePacketSize,
    int TransactionsPerInterval,
    int BytesPerInterval,
    byte Interval)
{
    internal double BandwidthMbps
    {
        get
        {
            if (TransferType != UvcEndpointTransferType.Isochronous || BytesPerInterval <= 0)
            {
                return 0d;
            }

            var shift = Math.Clamp(Interval > 0 ? Interval - 1 : 0, 0, 15);
            var intervalsPerSecond = 8000d / (1 << shift);
            return BytesPerInterval * intervalsPerSecond * 8d / 1_000_000d;
        }
    }
}

internal sealed record UvcVideoStreamingInterface(
    byte ControlInterfaceNumber,
    byte StreamingInterfaceNumber,
    byte AssociatedInterfaceIndex,
    ushort BcdUvc,
    IReadOnlyList<UvcFrameDescriptor> Frames,
    IReadOnlyList<UvcStreamingAlternateSetting> AlternateSettings)
{
    internal int DefaultProbeCommitLength =>
        BcdUvc >= 0x0150 ? 48 : BcdUvc >= 0x0110 ? 34 : 26;

    internal IReadOnlyList<MediaCaptureVideoFormat> ToMediaCaptureVideoFormats()
    {
        var list = new List<MediaCaptureVideoFormat>();
        var seen = new HashSet<MediaCaptureVideoFormat>();

        foreach (var frame in Frames)
        {
            if (frame.Width <= 0 || frame.Height <= 0 || frame.PixelFormat == MediaCapturePixelFormat.Unknown)
            {
                continue;
            }

            var intervals = frame.FrameIntervals100Ns.Count > 0
                ? frame.FrameIntervals100Ns
                : frame.DefaultFrameInterval100Ns > 0
                    ? [frame.DefaultFrameInterval100Ns]
                    : Array.Empty<uint>();

            if (intervals.Count == 0)
            {
                var fallback = new MediaCaptureVideoFormat(frame.Width, frame.Height, 0d, frame.PixelFormat);
                if (seen.Add(fallback))
                {
                    list.Add(fallback);
                }

                continue;
            }

            foreach (var interval in intervals)
            {
                var fps = interval > 0 ? Math.Round(10_000_000d / interval, 3) : 0d;
                var format = new MediaCaptureVideoFormat(frame.Width, frame.Height, fps, frame.PixelFormat);
                if (seen.Add(format))
                {
                    list.Add(format);
                }
            }
        }

        return list;
    }

    internal (UvcFrameDescriptor Frame, uint FrameInterval100Ns)? FindMatchingFrame(MediaCaptureVideoFormat target)
    {
        UvcFrameDescriptor? bestFrame = null;
        uint bestInterval = 0;
        var bestDiff = double.MaxValue;

        foreach (var frame in Frames)
        {
            if (frame.Width != target.Width ||
                frame.Height != target.Height ||
                frame.PixelFormat != target.PixelFormat)
            {
                continue;
            }

            var intervals = frame.FrameIntervals100Ns.Count > 0
                ? frame.FrameIntervals100Ns
                : frame.DefaultFrameInterval100Ns > 0
                    ? [frame.DefaultFrameInterval100Ns]
                    : Array.Empty<uint>();

            if (intervals.Count == 0)
            {
                bestFrame ??= frame;
                continue;
            }

            foreach (var interval in intervals)
            {
                if (interval == 0)
                {
                    continue;
                }

                var fps = 10_000_000d / interval;
                var diff = target.FrameRate > 0 ? Math.Abs(fps - target.FrameRate) : 0d;
                if (bestFrame is null || diff < bestDiff)
                {
                    bestFrame = frame;
                    bestInterval = interval;
                    bestDiff = diff;
                }
            }
        }

        if (bestFrame is null)
        {
            return null;
        }

        return (bestFrame, bestInterval > 0 ? bestInterval : bestFrame.DefaultFrameInterval100Ns);
    }
}

/// <summary>
/// Generic USB Video Class (UVC 1.0 / 1.1 / 1.5) configuration descriptor parser.
/// </summary>
internal static class UvcDescriptorParser
{
    private const byte DescriptorTypeInterface = 0x04;
    private const byte DescriptorTypeEndpoint = 0x05;
    private const byte DescriptorTypeCsInterface = 0x24;
    private const byte DescriptorTypeSsEndpointCompanion = 0x30;

    private const byte UsbClassVideo = 0x0E;
    private const byte UsbSubClassVideoControl = 0x01;
    private const byte UsbSubClassVideoStreaming = 0x02;

    private const byte VcSubTypeHeader = 0x01;
    private const byte VsSubTypeFormatUncompressed = 0x04;
    private const byte VsSubTypeFrameUncompressed = 0x05;
    private const byte VsSubTypeFormatMjpeg = 0x06;
    private const byte VsSubTypeFrameMjpeg = 0x07;
    private const byte VsSubTypeFormatFrameBased = 0x10;
    private const byte VsSubTypeFrameFrameBased = 0x11;

    private static readonly Guid GuidYuy2 = new("32595559-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidI420 = new("30323449-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidMjpg = new("47504a4d-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidH264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidHevc = new("43564548-0000-0010-8000-00aa00389b71");
    private static readonly Guid GuidRgb32 = new(22, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);
    private static readonly Guid GuidArgb32 = new(21, 0x0000, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

    internal static IReadOnlyList<UvcVideoStreamingInterface> ParseConfigurationDescriptor(
        ReadOnlySpan<byte> descriptor,
        byte? filterControlInterface = null)
    {
        var streams = new Dictionary<byte, MutableStreamBuilder>();
        var distinctInterfacesAfterControl = new HashSet<byte>();

        byte activeControlInterface = 0;
        var hasControlInterface = false;
        ushort activeBcdUvc = 0x0100;

        byte currentInterface = 0;
        byte currentAltSetting = 0;
        byte currentClass = 0;
        byte currentSubClass = 0;

        byte currentFormatIndex = 0;
        var currentFormatPixel = MediaCapturePixelFormat.Unknown;

        var offset = 0;
        while (offset + 2 <= descriptor.Length)
        {
            int length = descriptor[offset];
            if (length < 2 || offset + length > descriptor.Length)
            {
                break;
            }

            var slice = descriptor.Slice(offset, length);
            var descType = slice[1];

            if (descType == DescriptorTypeInterface && length >= 9)
            {
                currentInterface = slice[2];
                currentAltSetting = slice[3];
                currentClass = slice[5];
                currentSubClass = slice[6];

                if (currentClass == UsbClassVideo && currentSubClass == UsbSubClassVideoControl)
                {
                    if (!filterControlInterface.HasValue || filterControlInterface.Value == currentInterface)
                    {
                        activeControlInterface = currentInterface;
                        hasControlInterface = true;
                        distinctInterfacesAfterControl.Clear();
                    }
                    else
                    {
                        hasControlInterface = false;
                    }

                    currentFormatIndex = 0;
                    currentFormatPixel = MediaCapturePixelFormat.Unknown;
                }
                else if (currentClass == UsbClassVideo && currentSubClass == UsbSubClassVideoStreaming &&
                         (!filterControlInterface.HasValue || hasControlInterface))
                {
                    if (!streams.TryGetValue(currentInterface, out var builder))
                    {
                        byte associatedIdx = 0;
                        if (hasControlInterface && currentInterface != activeControlInterface)
                        {
                            associatedIdx = checked((byte)distinctInterfacesAfterControl.Count);
                            distinctInterfacesAfterControl.Add(currentInterface);
                        }

                        builder = new MutableStreamBuilder(
                            hasControlInterface ? activeControlInterface : (byte)0,
                            currentInterface,
                            associatedIdx,
                            activeBcdUvc);
                        streams.Add(currentInterface, builder);
                    }
                }
                else if (hasControlInterface && currentInterface != activeControlInterface)
                {
                    distinctInterfacesAfterControl.Add(currentInterface);
                }
            }
            else if (descType == DescriptorTypeCsInterface && length >= 3)
            {
                var subType = slice[2];
                if (currentClass == UsbClassVideo &&
                    currentSubClass == UsbSubClassVideoControl &&
                    subType == VcSubTypeHeader &&
                    length >= 5)
                {
                    activeBcdUvc = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(3, 2));
                }
                else if (currentClass == UsbClassVideo &&
                         currentSubClass == UsbSubClassVideoStreaming &&
                         streams.TryGetValue(currentInterface, out var builder))
                {
                    builder.BcdUvc = activeBcdUvc;
                    ParseVideoStreamingClassDescriptor(
                        slice,
                        subType,
                        builder,
                        ref currentFormatIndex,
                        ref currentFormatPixel);
                }
            }
            else if (descType == DescriptorTypeEndpoint &&
                     length >= 7 &&
                     currentClass == UsbClassVideo &&
                     currentSubClass == UsbSubClassVideoStreaming &&
                     streams.TryGetValue(currentInterface, out var streamBuilder))
            {
                var epAddr = slice[2];
                var attributes = slice[3];
                var xfer = attributes & 0x03;
                if ((epAddr & 0x80) != 0 && (xfer == 1 || xfer == 2))
                {
                    var rawMaxPacket = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(4, 2));
                    var basePacket = rawMaxPacket & 0x07FF;
                    var mult = xfer == 1 ? (((rawMaxPacket >> 11) & 0x03) + 1) : 1;
                    var bytesPerInterval = basePacket * mult;
                    var interval = slice[6];

                    if (bytesPerInterval > 0)
                    {
                        streamBuilder.AlternateSettings.Add(new UvcStreamingAlternateSetting(
                            currentAltSetting,
                            epAddr,
                            xfer == 1 ? UvcEndpointTransferType.Isochronous : UvcEndpointTransferType.Bulk,
                            rawMaxPacket,
                            basePacket,
                            mult,
                            bytesPerInterval,
                            interval));
                    }
                }
            }
            else if (descType == DescriptorTypeSsEndpointCompanion &&
                     length >= 6 &&
                     currentClass == UsbClassVideo &&
                     currentSubClass == UsbSubClassVideoStreaming &&
                     streams.TryGetValue(currentInterface, out var ssStreamBuilder) &&
                     ssStreamBuilder.AlternateSettings.Count > 0)
            {
                var lastIndex = ssStreamBuilder.AlternateSettings.Count - 1;
                var lastAlt = ssStreamBuilder.AlternateSettings[lastIndex];
                if (lastAlt.AlternateSetting == currentAltSetting &&
                    lastAlt.TransferType == UvcEndpointTransferType.Isochronous)
                {
                    var ssBytesPerInterval = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(4, 2));
                    if (ssBytesPerInterval > 0)
                    {
                        var burst = slice[2] + 1;
                        var mult = (slice[3] & 0x03) + 1;
                        ssStreamBuilder.AlternateSettings[lastIndex] = lastAlt with
                        {
                            TransactionsPerInterval = burst * mult,
                            BytesPerInterval = ssBytesPerInterval
                        };
                    }
                }
            }

            offset += length;
        }

        var result = new List<UvcVideoStreamingInterface>(streams.Count);
        foreach (var builder in streams.Values.OrderBy(static b => b.StreamingInterfaceNumber))
        {
            if (builder.Frames.Count == 0 && builder.AlternateSettings.Count == 0)
            {
                continue;
            }

            var orderedAlts = builder.AlternateSettings
                .OrderBy(static a => a.BytesPerInterval)
                .ThenBy(static a => a.AlternateSetting)
                .ToList();

            result.Add(new UvcVideoStreamingInterface(
                builder.ControlInterfaceNumber,
                builder.StreamingInterfaceNumber,
                builder.AssociatedInterfaceIndex,
                builder.BcdUvc,
                builder.Frames,
                orderedAlts));
        }

        return result;
    }

    private static void ParseVideoStreamingClassDescriptor(
        ReadOnlySpan<byte> slice,
        byte subType,
        MutableStreamBuilder builder,
        ref byte currentFormatIndex,
        ref MediaCapturePixelFormat currentFormatPixel)
    {
        switch (subType)
        {
            case VsSubTypeFormatUncompressed when slice.Length >= 21:
                currentFormatIndex = slice[3];
                currentFormatPixel = MapFormatGuid(slice.Slice(5, 16));
                break;

            case VsSubTypeFormatMjpeg when slice.Length >= 5:
                currentFormatIndex = slice[3];
                currentFormatPixel = MediaCapturePixelFormat.Mjpeg;
                break;

            case VsSubTypeFormatFrameBased when slice.Length >= 21:
                currentFormatIndex = slice[3];
                currentFormatPixel = MapFormatGuid(slice.Slice(5, 16));
                break;

            case VsSubTypeFrameUncompressed when slice.Length >= 26 && currentFormatIndex > 0:
            case VsSubTypeFrameMjpeg when slice.Length >= 26 && currentFormatIndex > 0:
            {
                var frameIndex = slice[3];
                var width = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(5, 2));
                var height = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(7, 2));
                var maxBitRate = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(13, 4));
                var maxBuf = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(17, 4));
                var defaultInterval = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(21, 4));
                var intervalType = slice[25];
                var intervals = ReadFrameIntervals(slice, 26, intervalType, defaultInterval);

                builder.Frames.Add(new UvcFrameDescriptor(
                    currentFormatIndex,
                    frameIndex,
                    currentFormatPixel,
                    width,
                    height,
                    defaultInterval,
                    intervals,
                    maxBuf,
                    maxBitRate));
                break;
            }

            case VsSubTypeFrameFrameBased when slice.Length >= 26 && currentFormatIndex > 0:
            {
                var frameIndex = slice[3];
                var width = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(5, 2));
                var height = BinaryPrimitives.ReadUInt16LittleEndian(slice.Slice(7, 2));
                var maxBitRate = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(13, 4));
                var defaultInterval = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(17, 4));
                var intervalType = slice[21];
                var intervals = ReadFrameIntervals(slice, 26, intervalType, defaultInterval);

                builder.Frames.Add(new UvcFrameDescriptor(
                    currentFormatIndex,
                    frameIndex,
                    currentFormatPixel,
                    width,
                    height,
                    defaultInterval,
                    intervals,
                    MaxVideoFrameBufferSize: 0,
                    maxBitRate));
                break;
            }
        }
    }

    private static List<uint> ReadFrameIntervals(
        ReadOnlySpan<byte> slice,
        int startOffset,
        byte intervalType,
        uint defaultInterval)
    {
        var intervals = new List<uint>();

        if (intervalType == 0)
        {
            // Continuous frame interval: dwMinFrameInterval, dwMaxFrameInterval, dwFrameIntervalStep
            if (startOffset + 12 <= slice.Length)
            {
                var min = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(startOffset, 4));
                var max = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(startOffset + 4, 4));
                if (min > 0) intervals.Add(min);
                if (defaultInterval > 0 && !intervals.Contains(defaultInterval)) intervals.Add(defaultInterval);
                if (max > 0 && !intervals.Contains(max)) intervals.Add(max);
            }
            else if (defaultInterval > 0)
            {
                intervals.Add(defaultInterval);
            }

            return intervals;
        }

        for (var i = 0; i < intervalType; i++)
        {
            var pos = startOffset + (i * 4);
            if (pos + 4 > slice.Length)
            {
                break;
            }

            var value = BinaryPrimitives.ReadUInt32LittleEndian(slice.Slice(pos, 4));
            if (value > 0 && !intervals.Contains(value))
            {
                intervals.Add(value);
            }
        }

        if (intervals.Count == 0 && defaultInterval > 0)
        {
            intervals.Add(defaultInterval);
        }

        return intervals;
    }

    private static MediaCapturePixelFormat MapFormatGuid(ReadOnlySpan<byte> guidBytes)
    {
        if (guidBytes.Length != 16)
        {
            return MediaCapturePixelFormat.Unknown;
        }

#if NET8_0_OR_GREATER
        var guid = new Guid(guidBytes);
#else
        var guid = new Guid(guidBytes.ToArray());
#endif
        if (guid == GuidYuy2) return MediaCapturePixelFormat.Yuy2;
        if (guid == GuidNv12) return MediaCapturePixelFormat.Nv12;
        if (guid == GuidI420) return MediaCapturePixelFormat.Yuv420P;
        if (guid == GuidMjpg) return MediaCapturePixelFormat.Mjpeg;
        if (guid == GuidH264) return MediaCapturePixelFormat.H264;
        if (guid == GuidHevc) return MediaCapturePixelFormat.Hevc;
        if (guid == GuidRgb32 || guid == GuidArgb32) return MediaCapturePixelFormat.Bgra32;
        return MediaCapturePixelFormat.Unknown;
    }

    private sealed class MutableStreamBuilder(
        byte controlInterfaceNumber,
        byte streamingInterfaceNumber,
        byte associatedInterfaceIndex,
        ushort bcdUvc)
    {
        public byte ControlInterfaceNumber { get; } = controlInterfaceNumber;
        public byte StreamingInterfaceNumber { get; } = streamingInterfaceNumber;
        public byte AssociatedInterfaceIndex { get; } = associatedInterfaceIndex;
        public ushort BcdUvc { get; set; } = bcdUvc;
        public List<UvcFrameDescriptor> Frames { get; } = [];
        public List<UvcStreamingAlternateSetting> AlternateSettings { get; } = [];
    }
}
