using System.Buffers.Binary;
using System.IO.Compression;

namespace FrameFlux;

/// <summary>
/// Zero-dependency, NativeAOT-compatible image encoder for <see cref="MediaSnapshot"/>.
/// Supports PNG and BMP encoding from BGRA32, YUV420P, NV12, and NV21 frames.
/// </summary>
public static class MediaSnapshotEncoder
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodePng(MediaSnapshot snapshot)
    {
        RuntimeCompat.NotNull(snapshot, nameof(snapshot));
        ValidateSnapshot(snapshot);

        var (bgra, stride) = EnsureBgra32(snapshot);
        var width = snapshot.Width;
        var height = snapshot.Height;

        var rawRowBytes = checked(width * 4 + 1);
        var rawImage = RuntimeCompat.AllocateBytes(checked(rawRowBytes * height));
        var srcSpan = bgra.Span;

        for (var y = 0; y < height; y++)
        {
            var srcRowOffset = y * stride;
            var dstRowOffset = y * rawRowBytes;
            rawImage[dstRowOffset] = 0; // Filter type 0 (None)

            var dstIdx = dstRowOffset + 1;
            var srcIdx = srcRowOffset;
            for (var x = 0; x < width; x++)
            {
                // BGRA -> RGBA
                rawImage[dstIdx] = srcSpan[srcIdx + 2];
                rawImage[dstIdx + 1] = srcSpan[srcIdx + 1];
                rawImage[dstIdx + 2] = srcSpan[srcIdx];
                rawImage[dstIdx + 3] = srcSpan[srcIdx + 3];
                dstIdx += 4;
                srcIdx += 4;
            }
        }

        var zlibData = CompressZlib(rawImage);

        using var output = new MemoryStream(zlibData.Length + 64);
        output.Write(PngSignature, 0, PngSignature.Length);

        // IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;  // Bit depth: 8
        ihdr[9] = 6;  // Color type: Truecolor with alpha (RGBA)
        ihdr[10] = 0; // Compression: Deflate
        ihdr[11] = 0; // Filter: Adaptive
        ihdr[12] = 0; // Interlace: None
        WritePngChunk(output, "IHDR", ihdr);

        // IDAT
        WritePngChunk(output, "IDAT", zlibData);

        // IEND
        WritePngChunk(output, "IEND", ReadOnlySpan<byte>.Empty);

        return output.ToArray();
    }

    public static byte[] EncodeBmp(MediaSnapshot snapshot)
    {
        RuntimeCompat.NotNull(snapshot, nameof(snapshot));
        ValidateSnapshot(snapshot);

        var (bgra, stride) = EnsureBgra32(snapshot);
        var width = snapshot.Width;
        var height = snapshot.Height;
        var rowBytes = checked(width * 4);
        var pixelBytes = checked(rowBytes * height);
        const int headerSize = 54;
        var fileSize = checked(headerSize + pixelBytes);

        var buffer = RuntimeCompat.AllocateBytes(fileSize);
        var header = buffer.AsSpan(0, headerSize);
        header.Clear();

        // BITMAPFILEHEADER (14 bytes)
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(10, 4), headerSize);

        // BITMAPINFOHEADER (40 bytes), negative height = top-down BGRA
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(22, 4), -height);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(26, 2), 1);  // Planes
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(28, 2), 32); // 32 bpp BGRA
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(30, 4), 0);  // BI_RGB
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(34, 4), pixelBytes);

        var srcSpan = bgra.Span;
        for (var y = 0; y < height; y++)
        {
            srcSpan.Slice(y * stride, rowBytes)
                .CopyTo(buffer.AsSpan(headerSize + y * rowBytes, rowBytes));
        }

        return buffer;
    }

    public static async ValueTask SavePngAsync(
        MediaSnapshot snapshot,
        string path,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(snapshot, nameof(snapshot));
        RuntimeCompat.NotBlank(path, nameof(path));
        cancellationToken.ThrowIfCancellationRequested();

        var bytes = EncodePng(snapshot);
        await WriteFileAsync(path, bytes, cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask SaveBmpAsync(
        MediaSnapshot snapshot,
        string path,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(snapshot, nameof(snapshot));
        RuntimeCompat.NotBlank(path, nameof(path));
        cancellationToken.ThrowIfCancellationRequested();

        var bytes = EncodeBmp(snapshot);
        await WriteFileAsync(path, bytes, cancellationToken).ConfigureAwait(false);
    }

    public static ValueTask SaveAsync(
        MediaSnapshot snapshot,
        string path,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(snapshot, nameof(snapshot));
        RuntimeCompat.NotBlank(path, nameof(path));

        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
        {
            return SavePngAsync(snapshot, path, cancellationToken);
        }

        if (string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase))
        {
            return SaveBmpAsync(snapshot, path, cancellationToken);
        }

        throw new NotSupportedException(
            $"Unsupported snapshot image extension '{extension}'. Supported extensions are '.png' and '.bmp'.");
    }

    private static async Task WriteFileAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new FileStream(
            fullPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);
        await stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateSnapshot(MediaSnapshot snapshot)
    {
        if (snapshot.Width <= 0 || snapshot.Height <= 0)
        {
            throw new ArgumentException("Snapshot dimensions must be positive.", nameof(snapshot));
        }

        if (snapshot.Stride <= 0)
        {
            throw new ArgumentException("Snapshot stride must be positive.", nameof(snapshot));
        }

        if (snapshot.Data.IsEmpty)
        {
            throw new ArgumentException("Snapshot data cannot be empty.", nameof(snapshot));
        }
    }

    private static (ReadOnlyMemory<byte> Bgra, int Stride) EnsureBgra32(MediaSnapshot snapshot)
    {
        var width = snapshot.Width;
        var height = snapshot.Height;
        var stride = snapshot.Stride;

        if (snapshot.PixelFormat == MediaPixelFormat.Bgra32)
        {
            var required = checked((height - 1) * stride + width * 4);
            if (snapshot.Data.Length < required)
            {
                throw new ArgumentException(
                    $"Snapshot buffer length ({snapshot.Data.Length}) is smaller than required ({required}) for {width}x{height} BGRA32.",
                    nameof(snapshot));
            }

            return (snapshot.Data, stride);
        }

        if (snapshot.PixelFormat is MediaPixelFormat.Yuv420P or MediaPixelFormat.Nv12 or MediaPixelFormat.Nv21)
        {
            var bgraStride = checked(width * 4);
            var bgra = RuntimeCompat.AllocateBytes(checked(bgraStride * height));
            var src = snapshot.Data.Span;
            var ySize = checked(stride * height);
            var uvHeight = (height + 1) / 2;

            if (snapshot.PixelFormat == MediaPixelFormat.Yuv420P)
            {
                var uvStride = Math.Max(1, (stride + 1) / 2);
                var uvSize = checked(uvStride * uvHeight);
                if (src.Length < ySize + uvSize * 2)
                {
                    throw new ArgumentException("Snapshot buffer is too small for YUV420P data.", nameof(snapshot));
                }

                var uOffset = ySize;
                var vOffset = ySize + uvSize;
                for (var y = 0; y < height; y++)
                {
                    var yRow = y * stride;
                    var uvRow = (y >> 1) * uvStride;
                    var dstRow = y * bgraStride;
                    for (var x = 0; x < width; x++)
                    {
                        var uvX = x >> 1;
                        WriteYuvPixelBgra(
                            bgra,
                            dstRow + x * 4,
                            src[yRow + x],
                            src[uOffset + uvRow + uvX],
                            src[vOffset + uvRow + uvX]);
                    }
                }

                return (bgra, bgraStride);
            }
            else
            {
                var uvStride = stride;
                var uvSize = checked(uvStride * uvHeight);
                if (src.Length < ySize + uvSize)
                {
                    throw new ArgumentException($"Snapshot buffer is too small for {snapshot.PixelFormat} data.", nameof(snapshot));
                }

                var swapUv = snapshot.PixelFormat == MediaPixelFormat.Nv21;
                for (var y = 0; y < height; y++)
                {
                    var yRow = y * stride;
                    var uvRow = ySize + (y >> 1) * uvStride;
                    var dstRow = y * bgraStride;
                    for (var x = 0; x < width; x++)
                    {
                        var uvPair = uvRow + (x & ~1);
                        var first = src[uvPair];
                        var second = src[uvPair + 1];
                        WriteYuvPixelBgra(
                            bgra,
                            dstRow + x * 4,
                            src[yRow + x],
                            swapUv ? second : first,
                            swapUv ? first : second);
                    }
                }

                return (bgra, bgraStride);
            }
        }

        throw new NotSupportedException(
            $"Unsupported snapshot pixel format '{snapshot.PixelFormat}' for image encoding.");
    }

    private static void WriteYuvPixelBgra(byte[] dst, int offset, byte yVal, byte uVal, byte vVal)
    {
        var c = yVal - 16;
        if (c < 0) c = 0;
        var d = uVal - 128;
        var e = vVal - 128;

        var r = (298 * c + 409 * e + 128) >> 8;
        var g = (298 * c - 100 * d - 208 * e + 128) >> 8;
        var b = (298 * c + 516 * d + 128) >> 8;

        dst[offset] = (byte)Math.Clamp(b, 0, 255);
        dst[offset + 1] = (byte)Math.Clamp(g, 0, 255);
        dst[offset + 2] = (byte)Math.Clamp(r, 0, 255);
        dst[offset + 3] = 255;
    }

    private static byte[] CompressZlib(byte[] rawData)
    {
        using var buffer = new MemoryStream(rawData.Length / 2 + 16);
        // RFC 1950 zlib header: CMF=0x78 (deflate, 32K window), FLG=0x01 (no dict, FCHECK passes (0x7801 % 31 == 0))
        buffer.WriteByte(0x78);
        buffer.WriteByte(0x01);

        using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(rawData, 0, rawData.Length);
        }

        var adler = ComputeAdler32(rawData);
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
        buffer.Write(trailer);

        return buffer.ToArray();
    }

    private static uint ComputeAdler32(ReadOnlySpan<byte> data)
    {
        const uint modAdler = 65521;
        uint s1 = 1;
        uint s2 = 0;
        var index = 0;
        while (index < data.Length)
        {
            var chunkEnd = Math.Min(index + 5552, data.Length);
            for (; index < chunkEnd; index++)
            {
                s1 += data[index];
                s2 += s1;
            }

            s1 %= modAdler;
            s2 %= modAdler;
        }

        return (s2 << 16) | s1;
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, data.Length);
        stream.Write(lengthBytes);

        Span<byte> typeBytes = stackalloc byte[4];
        typeBytes[0] = (byte)type[0];
        typeBytes[1] = (byte)type[1];
        typeBytes[2] = (byte)type[2];
        typeBytes[3] = (byte)type[3];
        stream.Write(typeBytes);

        if (!data.IsEmpty)
        {
            stream.Write(data);
        }

        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        if (!data.IsEmpty)
        {
            crc = UpdateCrc(crc, data);
        }
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        var table = CrcTable;
        for (var i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
