namespace FrameFlux.Capture.Uvc;

internal readonly record struct UvcAssembledFrame(
    byte[] Buffer,
    int Length);

/// <summary>
/// Reassembles complete video frames from UVC payload packets using standard FID toggle,
/// EOF bit, and ERR bit tracking with reusable internal buffering.
/// </summary>
internal sealed class UvcFrameAssembler
{
    private const byte FlagFid = 0x01;
    private const byte FlagEof = 0x02;
    private const byte FlagErr = 0x40;

    private readonly MediaCapturePixelFormat _pixelFormat;
    private readonly int _expectedUncompressedBytes;
    private readonly int _maxFrameBytes;
    private readonly int _initialCapacity;
    private byte[] _buffer;
    private int _length;
    private int _currentFid = -1;
    private bool _frameCorrupted;

    internal UvcFrameAssembler(
        MediaCapturePixelFormat pixelFormat,
        int width,
        int height,
        int maxFrameBytes = 8 * 1024 * 1024)
    {
        _pixelFormat = pixelFormat;
        _expectedUncompressedBytes = ComputeExpectedUncompressedBytes(pixelFormat, width, height);
        _maxFrameBytes = Math.Max(maxFrameBytes, Math.Max(65536, _expectedUncompressedBytes * 2));
        _initialCapacity = _expectedUncompressedBytes > 0
            ? Math.Min(_maxFrameBytes, _expectedUncompressedBytes + 4096)
            : 256 * 1024;
        _buffer = new byte[_initialCapacity];
    }

    internal long CompletedFrames { get; private set; }

    internal long DroppedFrames { get; private set; }

    internal void Reset()
    {
        _length = 0;
        _currentFid = -1;
        _frameCorrupted = false;
    }

    /// <summary>
    /// Feeds one UVC payload packet into the assembler and invokes <paramref name="onFrame"/>
    /// whenever a complete validated frame is finalized. The caller borrows the frame buffer
    /// synchronously for the duration of the callback.
    /// </summary>
    internal void ProcessPacket(ReadOnlySpan<byte> packet, Action<UvcAssembledFrame> onFrame) =>
        ProcessPacketCore(packet, onFrame, onFrameTransfer: null);

    /// <summary>
    /// Feeds one UVC payload packet into the assembler and transfers ownership of the completed
    /// frame buffer to <paramref name="onFrameTransfer"/> (zero-copy). The callback returns a
    /// recycled buffer for the assembler to reuse, or <c>null</c> to allocate a fresh one.
    /// </summary>
    internal void ProcessPacket(ReadOnlySpan<byte> packet, Func<UvcAssembledFrame, byte[]?> onFrameTransfer) =>
        ProcessPacketCore(packet, onFrame: null, onFrameTransfer);

    private void ProcessPacketCore(
        ReadOnlySpan<byte> packet,
        Action<UvcAssembledFrame>? onFrame,
        Func<UvcAssembledFrame, byte[]?>? onFrameTransfer)
    {
        if (packet.Length < 2)
        {
            return;
        }

        int headerLength = packet[0];
        var flags = packet[1];
        if (headerLength < 2 || headerLength > packet.Length)
        {
            MarkCurrentFrameCorrupted();
            return;
        }

        var fid = flags & FlagFid;
        var hasEof = (flags & FlagEof) != 0;
        var hasErr = (flags & FlagErr) != 0;

        // FID toggle indicates a new video frame has started.
        // Some cameras omit EOF and rely exclusively on FID transitions to delimit frames.
        if (_currentFid >= 0 && fid != _currentFid)
        {
            if (_length > 0 || _frameCorrupted)
            {
                FinalizeCurrentFrame(onFrame, onFrameTransfer);
            }

            _currentFid = fid;
            _frameCorrupted = false;
        }
        else if (_currentFid < 0)
        {
            _currentFid = fid;
        }

        if (hasErr)
        {
            MarkCurrentFrameCorrupted();
            if (hasEof)
            {
                FinalizeCurrentFrame(onFrame, onFrameTransfer);
            }

            return;
        }

        var payloadLength = packet.Length - headerLength;
        if (payloadLength > 0 && !_frameCorrupted)
        {
            if (_length + payloadLength > _maxFrameBytes)
            {
                MarkCurrentFrameCorrupted();
            }
            else
            {
                EnsureCapacity(_length + payloadLength);
                packet.Slice(headerLength, payloadLength).CopyTo(_buffer.AsSpan(_length));
                _length += payloadLength;
            }
        }

        if (hasEof)
        {
            FinalizeCurrentFrame(onFrame, onFrameTransfer);
        }
    }

    private void MarkCurrentFrameCorrupted()
    {
        _frameCorrupted = true;
        _length = 0;
    }

    private void FinalizeCurrentFrame(
        Action<UvcAssembledFrame>? onFrame,
        Func<UvcAssembledFrame, byte[]?>? onFrameTransfer)
    {
        var length = _length;
        var corrupted = _frameCorrupted;
        _length = 0;
        _frameCorrupted = false;

        if (corrupted || length <= 0)
        {
            DroppedFrames++;
            return;
        }

        if (_pixelFormat == MediaCapturePixelFormat.Mjpeg)
        {
            if (!TryTrimMjpegBounds(_buffer, ref length))
            {
                DroppedFrames++;
                return;
            }
        }
        else if (_expectedUncompressedBytes > 0 && length < _expectedUncompressedBytes)
        {
            DroppedFrames++;
            return;
        }

        CompletedFrames++;
        var completed = new UvcAssembledFrame(_buffer, length);
        if (onFrameTransfer is not null)
        {
            var recycled = onFrameTransfer(completed);
            _buffer = recycled is { Length: > 0 }
                ? recycled
                : new byte[Math.Max(_initialCapacity, Math.Min(_maxFrameBytes, length))];
        }
        else
        {
            onFrame?.Invoke(completed);
        }
    }

    private static bool TryTrimMjpegBounds(byte[] buffer, ref int length)
    {
        if (length < 4 || buffer[0] != 0xFF || buffer[1] != 0xD8)
        {
            return false;
        }

        // Some UVC cameras append trailing 0x00 padding bytes after the JPEG EOI marker (0xFF 0xD9).
        var trimmed = length;
        while (trimmed > 2 && buffer[trimmed - 1] == 0x00)
        {
            trimmed--;
        }

        if (trimmed >= 4 && buffer[trimmed - 2] == 0xFF && buffer[trimmed - 1] == 0xD9)
        {
            length = trimmed;
            return true;
        }

        return false;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
        {
            return;
        }

        var next = _buffer.Length;
        while (next < required)
        {
            next = Math.Min(_maxFrameBytes, checked(next * 2));
        }

        Array.Resize(ref _buffer, next);
    }

    private static int ComputeExpectedUncompressedBytes(MediaCapturePixelFormat format, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        return format switch
        {
            MediaCapturePixelFormat.Yuy2 => checked(width * height * 2),
            MediaCapturePixelFormat.Nv12 => checked(width * height * 3 / 2),
            MediaCapturePixelFormat.Yuv420P => checked(width * height * 3 / 2),
            MediaCapturePixelFormat.Bgra32 => checked(width * height * 4),
            _ => 0
        };
    }
}
