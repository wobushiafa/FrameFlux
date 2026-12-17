#if !ANDROID
using System.Runtime.InteropServices;

namespace FrameFlux.Capture;

/// <summary>
/// Lightweight, AOT-compatible Windows Imaging Component (WIC) JPEG/MJPEG decoder that writes
/// directly into unmanaged BGRA32 memory with zero GDI+ / System.Drawing dependency.
/// Automatically injects the standard MJPEG Annex K Huffman table when omitted by UVC cameras.
/// </summary>
internal sealed unsafe class WindowsWicJpegDecoder : IDisposable
{
    private const uint CLSCTX_INPROC_SERVER = 0x1u;
    private const uint COINIT_MULTITHREADED = 0x0u;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    private static readonly Guid CLSID_WICImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid GUID_WICPixelFormat32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    // Standard ITU-T T.81 Annex K MJPEG DHT (Define Huffman Table) segment for cameras that omit it.
    private static readonly byte[] StandardMjpegDhtSegment =
    [
        0xFF, 0xC4, 0x01, 0xA2,
        // Luminance DC (class 0, id 0)
        0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B,
        // Chrominance DC (class 0, id 1)
        0x01, 0x00, 0x03, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B,
        // Luminance AC (class 1, id 0)
        0x10, 0x00, 0x02, 0x01, 0x03, 0x03, 0x02, 0x04, 0x03, 0x05, 0x05, 0x04, 0x04, 0x00, 0x00, 0x01, 0x7D,
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
        0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
        0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA,
        // Chrominance AC (class 1, id 1)
        0x11, 0x00, 0x02, 0x01, 0x02, 0x04, 0x04, 0x03, 0x04, 0x07, 0x05, 0x04, 0x04, 0x00, 0x01, 0x02, 0x77,
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
        0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
        0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA
    ];

    private IntPtr _factory;
    private byte[] _patchedJpegBuffer = [];
    private bool _disposed;

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    internal WindowsWicJpegDecoder()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WIC JPEG decoding is only available on Windows.");
        }

        var coHr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        if (coHr < 0 && coHr != RPC_E_CHANGED_MODE)
        {
            Marshal.ThrowExceptionForHR(coHr);
        }

        var hr = CoCreateInstance(
            CLSID_WICImagingFactory,
            IntPtr.Zero,
            CLSCTX_INPROC_SERVER,
            IID_IWICImagingFactory,
            out _factory);
        if (hr < 0 || _factory == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to initialize Windows Imaging Component (0x{hr:X8}).");
        }
    }

    internal bool TryDecodeToBgra32(
        ReadOnlySpan<byte> jpegData,
        IntPtr dstBgra,
        int dstBufferSize,
        int expectedWidth,
        int expectedHeight,
        int dstStride,
        out int actualWidth,
        out int actualHeight)
    {
        actualWidth = 0;
        actualHeight = 0;

        if (_disposed || _factory == IntPtr.Zero || dstBgra == IntPtr.Zero || jpegData.Length < 4)
        {
            return false;
        }

        var sourceSpan = EnsureHuffmanTables(jpegData);
        IntPtr stream = IntPtr.Zero;
        IntPtr decoder = IntPtr.Zero;
        IntPtr frame = IntPtr.Zero;
        IntPtr converter = IntPtr.Zero;

        try
        {
            fixed (byte* pJpeg = sourceSpan)
            {
                // IWICImagingFactory::CreateStream (slot 14)
                var createStream = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(_factory)[14];
                if (createStream(_factory, &stream) < 0 || stream == IntPtr.Zero)
                {
                    return false;
                }

                // IWICStream::InitializeFromMemory (slot 16)
                var initMem = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, int>)GetVtable(stream)[16];
                if (initMem(stream, pJpeg, checked((uint)sourceSpan.Length)) < 0)
                {
                    return false;
                }

                // IWICImagingFactory::CreateDecoderFromStream (slot 4)
                var createDecoder = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, uint, IntPtr*, int>)GetVtable(_factory)[4];
                if (createDecoder(_factory, stream, null, 0u, &decoder) < 0 || decoder == IntPtr.Zero)
                {
                    return false;
                }

                // IWICBitmapDecoder::GetFrame (slot 13)
                var getFrame = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtable(decoder)[13];
                if (getFrame(decoder, 0u, &frame) < 0 || frame == IntPtr.Zero)
                {
                    return false;
                }

                // IWICBitmapSource::GetSize (slot 3)
                uint w = 0, h = 0;
                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)GetVtable(frame)[3];
                if (getSize(frame, &w, &h) < 0 || w == 0 || h == 0)
                {
                    return false;
                }

                actualWidth = checked((int)w);
                actualHeight = checked((int)h);

                if (expectedWidth > 0 && expectedHeight > 0 &&
                    (actualWidth != expectedWidth || actualHeight != expectedHeight))
                {
                    return false;
                }

                var requiredBytes = checked((long)dstStride * actualHeight);
                if (requiredBytes <= 0 || requiredBytes > dstBufferSize)
                {
                    return false;
                }

                // IWICBitmapSource::GetPixelFormat (slot 4)
                Guid pixelFormat = default;
                var getPixelFormat = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)GetVtable(frame)[4];
                if (getPixelFormat(frame, &pixelFormat) < 0)
                {
                    return false;
                }

                IntPtr bitmapSource = frame;
                if (pixelFormat != GUID_WICPixelFormat32bppBGRA)
                {
                    // IWICImagingFactory::CreateFormatConverter (slot 10)
                    var createConverter = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtable(_factory)[10];
                    if (createConverter(_factory, &converter) < 0 || converter == IntPtr.Zero)
                    {
                        return false;
                    }

                    // IWICFormatConverter::Initialize (slot 8)
                    var bgraGuid = GUID_WICPixelFormat32bppBGRA;
                    var initConverter = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, uint, IntPtr, double, uint, int>)GetVtable(converter)[8];
                    if (initConverter(converter, frame, &bgraGuid, 0u, IntPtr.Zero, 0d, 0u) < 0)
                    {
                        return false;
                    }

                    bitmapSource = converter;
                }

                // IWICBitmapSource::CopyPixels (slot 7)
                var copyPixels = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, byte*, int>)GetVtable(bitmapSource)[7];
                return copyPixels(
                    bitmapSource,
                    IntPtr.Zero,
                    checked((uint)dstStride),
                    checked((uint)dstBufferSize),
                    (byte*)dstBgra) >= 0;
            }
        }
        finally
        {
            SafeRelease(ref converter);
            SafeRelease(ref frame);
            SafeRelease(ref decoder);
            SafeRelease(ref stream);
        }
    }

    internal ReadOnlySpan<byte> EnsureHuffmanTables(ReadOnlySpan<byte> jpegData)
    {
        if (jpegData.Length < 4 || jpegData[0] != 0xFF || jpegData[1] != 0xD8)
        {
            return jpegData;
        }

        // Scan JPEG markers until SOS (0xFF 0xDA). If a DHT (0xFF 0xC4) is already present, return as-is.
        var pos = 2;
        var sosOffset = -1;
        while (pos + 1 < jpegData.Length)
        {
            if (jpegData[pos] != 0xFF)
            {
                break;
            }

            while (pos < jpegData.Length && jpegData[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= jpegData.Length)
            {
                break;
            }

            var marker = jpegData[pos++];
            if (marker == 0xC4)
            {
                // DHT already present.
                return jpegData;
            }

            if (marker == 0xDA)
            {
                sosOffset = pos - 2;
                break;
            }

            if (marker is 0xD8 or 0xD9 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue;
            }

            if (pos + 2 > jpegData.Length)
            {
                break;
            }

            var segmentLength = (jpegData[pos] << 8) | jpegData[pos + 1];
            if (segmentLength < 2 || pos + segmentLength > jpegData.Length)
            {
                break;
            }

            pos += segmentLength;
        }

        if (sosOffset < 2)
        {
            return jpegData;
        }

        var required = jpegData.Length + StandardMjpegDhtSegment.Length;
        if (_patchedJpegBuffer.Length < required)
        {
            _patchedJpegBuffer = new byte[Math.Max(required, _patchedJpegBuffer.Length * 2)];
        }

        jpegData[..sosOffset].CopyTo(_patchedJpegBuffer);
        StandardMjpegDhtSegment.CopyTo(_patchedJpegBuffer, sosOffset);
        jpegData[sosOffset..].CopyTo(_patchedJpegBuffer.AsSpan(sosOffset + StandardMjpegDhtSegment.Length));
        return _patchedJpegBuffer.AsSpan(0, required);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SafeRelease(ref _factory);
    }

    private static IntPtr* GetVtable(IntPtr comObject) => *(IntPtr**)comObject;

    private static void SafeRelease(ref IntPtr comObject)
    {
        if (comObject == IntPtr.Zero)
        {
            return;
        }

        var ptr = comObject;
        comObject = IntPtr.Zero;
        Marshal.Release(ptr);
    }
}
#endif
