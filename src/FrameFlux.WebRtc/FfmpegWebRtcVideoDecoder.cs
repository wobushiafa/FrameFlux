using System.Runtime.InteropServices;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// High-performance video decoder that dynamically binds to native FFmpeg libraries (avcodec/avutil)
/// if available in the application runtime directory.
/// Supports H.264, H.265 (HEVC), VP8, VP9, and AV1, with D3D11VA hardware acceleration on Windows
/// and VAAPI + DRM PRIME DMA-BUF zero-copy hardware acceleration on Linux.
/// </summary>
public sealed class FfmpegWebRtcVideoDecoder : IWebRtcVideoDecoder
{
    private static readonly object NativeConfigurationSync = new();
    private static string? _nativeLibraryDirectory;
    private static bool _nativeProbeStarted;
    private static readonly Lazy<bool> NativeAvailable = new(() =>
    {
        lock (NativeConfigurationSync)
        {
            _nativeProbeStarted = true;
            return ProbeNativeLibraries();
        }
    });
    private static IntPtr _avUtilHandle;
    private static IntPtr _swResampleHandle;
    private static IntPtr _avCodecHandle;

    private static AvCodecFindDecoderByName? _findDecoderByName;
    private static AvCodecAllocContext3? _allocContext3;
    private static AvCodecOpen2? _open2;
    private static AvCodecSendPacket? _sendPacket;
    private static AvCodecReceiveFrame? _receiveFrame;
    private static AvCodecFlushBuffers? _flushBuffers;
    private static AvCodecFreeContext? _freeContext;
    private static AvPacketAlloc? _packetAlloc;
    private static AvPacketFree? _packetFree;
    private static AvFrameAlloc? _frameAlloc;
    private static AvFrameFree? _frameFree;
    private static AvFrameUnref? _frameUnref;
    private static AvCodecGetHardwareConfig? _codecGetHwConfig;

    // hwaccel
    private static AvHwdeviceFindTypeByName? _hwDeviceFindTypeByName;
    private static AvHwDeviceCtxCreate? _hwDeviceCtxCreate;
    private static AvBufferRef? _bufferRef;
    private static AvBufferUnref? _bufferUnref;
    private static AvHwFrameTransferData? _hwFrameTransferData;
    private static AvHwFrameMap? _hwFrameMap;
    private static AvGetPixFmt? _getPixFmt;
    private static AvFrameCopyProps? _frameCopyProps;
    private static AvCodecGetHwFramesParameters? _codecGetHwFramesParams;
    private static AvHwFrameCtxInit? _hwFrameCtxInit;
    private static AvOptFind? _optFind;
    private static AvOptSet? _optSet;
    private static AvOptSetInt? _optSetInt;
    private static readonly Action<IntPtr> ReleaseClonedFrameAction = static ptr =>
    {
        var p = ptr;
        if (p != IntPtr.Zero)
        {
            _frameFree!(ref p);
        }
    };

    private readonly object _sync = new();
    private IntPtr _hwDeviceCtx;
    private SharedWebRtcHardwareDevicePool.Lease? _sharedHwDeviceLease;
    private IntPtr _codecContext;
    private IntPtr _packet;
    private IntPtr _frame;
    private IntPtr _transferFrame;
    private int _currentHwPixelFormat = -1;
    private int _drmPrimePixelFormat = -1;
    private string _activeHardwareBackendName = OperatingSystem.IsLinux() ? "VAAPI" : "D3D11VA";
    private static readonly AvCodecGetFormat GetFormatHandler = SelectHardwareFormat;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, HardwareFormatState> HardwareFormats = new();
    private IntPtr _getFormatPointer;
    private VideoCodecsEnum? _currentCodec;
    private int _singleSnapshotRequested;
    private volatile bool _wasAdaptivePoolTrimmed;
    private volatile int _allocatedHardwarePoolSize;
    private volatile bool _shaderResourceBindEnabled;
    private bool _adaptiveDpbDisabled;
    private bool _disposed;

    internal event Action<MediaSnapshot>? OneShotSnapshotCaptured;

    internal void RequestSingleSnapshot() =>
        Interlocked.Exchange(ref _singleSnapshotRequested, 1);

    /// <summary>
    /// Gets a value indicating whether native FFmpeg libraries are available on this system.
    /// </summary>
    public static bool IsSupported => NativeAvailable.Value;

    internal static IntPtr NativeAvCodecHandle => IsSupported ? _avCodecHandle : IntPtr.Zero;

    internal static IntPtr NativeAvUtilHandle => IsSupported ? _avUtilHandle : IntPtr.Zero;

    internal static bool TryLoadNativeFormatLibrary(out IntPtr handle)
    {
        handle = IntPtr.Zero;
        if (!IsSupported)
        {
            return false;
        }

        var avformatNames = new[]
        {
            "avformat-63", "avformat-62", "avformat-61", "avformat-60", "avformat-59", "avformat",
            "libavformat.so.63", "libavformat.so.62", "libavformat.so.61", "libavformat.so.60", "libavformat.so", "libavformat_neon.so"
        };

        var searchDirs = BuildNativeSearchDirectories();
        foreach (var name in avformatNames)
        {
            foreach (var dir in searchDirs)
            {
                var file = Path.Combine(dir, OperatingSystem.IsWindows() ? $"{name}.dll" : name);
                if (File.Exists(file) && NativeLibrary.TryLoad(file, out handle))
                {
                    return true;
                }
            }

            if (NativeLibrary.TryLoad(name, typeof(FfmpegWebRtcVideoDecoder).Assembly, null, out handle))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> BuildNativeSearchDirectories()
    {
        var rid = RuntimeCompat.RuntimeIdentifier;
        var searchDirs = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "native", "artifacts", "runtimes", rid, "native")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "native", "artifacts", "runtimes", rid, "native"))
        };
        if (OperatingSystem.IsWindows() && !string.Equals(rid, "win-x64", StringComparison.OrdinalIgnoreCase))
        {
            searchDirs.Add(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"));
        }

        if (_nativeLibraryDirectory is not null)
        {
            searchDirs.Insert(0, _nativeLibraryDirectory);
        }

        return searchDirs;
    }

    /// <summary>Sets the native library directory before the first decoder is created or probed.</summary>
    public static void ConfigureNativeLibraryDirectory(string directory)
    {
        RuntimeCompat.NotBlank(directory, nameof(directory));
        var path = System.IO.Path.GetFullPath(directory);
        lock (NativeConfigurationSync)
        {
            if (_nativeProbeStarted && !string.Equals(path, _nativeLibraryDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("FFmpeg decoder libraries have already been probed.");
            _nativeLibraryDirectory = path;
        }
    }

    /// <summary>
    /// Gets or sets the decoding policy (SoftwareOnly, HardwarePreferred, HardwareRequired).
    /// </summary>
    public MediaVideoDecodingPolicy DecodingPolicy { get; set; } = MediaVideoDecodingPolicy.HardwarePreferred;

    /// <summary>
    /// Gets a value indicating whether hardware acceleration is actively being used.
    /// </summary>
    public bool IsHardwareAccelerated { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether D3D11 hardware texture output is preferred and supported by the current presenter.
    /// </summary>
    public bool CanOutputD3D11Texture { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether Linux DRM PRIME DMA-BUF hardware texture output is preferred and supported by the current presenter.
    /// </summary>
    internal bool CanOutputDmaBuf { get; set; } = true;

    internal string ActiveHardwareBackendName => _activeHardwareBackendName;

    /// <summary>
    /// Gets or sets the high-level hardware memory profile balancing single-stream fidelity
    /// and multi-stream density. Defaults to <see cref="MediaHardwareMemoryProfile.Balanced"/>.
    /// </summary>
    public MediaHardwareMemoryProfile HardwareMemoryProfile { get; set; } =
        MediaHardwareMemoryProfile.Balanced;

    /// <summary>
    /// Gets or sets whether the Windows D3D11VA hardware device is shared across WebRTC
    /// decoder instances or isolated per stream. Defaults to <see cref="MediaHardwareDeviceSharing.Automatic"/>.
    /// </summary>
    public MediaHardwareDeviceSharing HardwareDeviceSharing { get; set; } =
        MediaHardwareDeviceSharing.Automatic;

    /// <summary>
    /// Gets or sets an optional explicit extra hardware frame count (0..32) reserved for
    /// queued/presented D3D11 textures. When <c>null</c>, follows <see cref="HardwareMemoryProfile"/>.
    /// </summary>
    public int? ExtraHardwareFrames { get; set; }

    internal bool IsUsingSharedHardwareDevice
    {
        get
        {
            lock (_sync)
            {
                return _sharedHwDeviceLease is not null;
            }
        }
    }

    internal int AllocatedHardwarePoolSize => _allocatedHardwarePoolSize;

    internal bool WasAdaptivePoolTrimmed => _wasAdaptivePoolTrimmed;

    internal bool ShaderResourceBindEnabled => _shaderResourceBindEnabled;

    internal bool AdaptiveDpbDisabled => _adaptiveDpbDisabled;

    public FfmpegWebRtcVideoDecoder()
    {
        if (IsSupported)
        {
            _packet = _packetAlloc!();
            _frame = _frameAlloc!();
            _transferFrame = _frameAlloc!();
        }
    }

    public bool CanDecode(VideoFormat format)
    {
        if (!IsSupported)
        {
            return false;
        }

        return format.Codec is VideoCodecsEnum.H264
            or VideoCodecsEnum.H265
            or VideoCodecsEnum.JPEG
            or VideoCodecsEnum.VP8
            or VideoCodecsEnum.VP9
            or VideoCodecsEnum.AV1;
    }

    public bool TryDecode(
        ReadOnlySpan<byte> encodedPayload,
        VideoFormat format,
        WebRtcFrameBufferPool pool,
        out WebRtcMediaFrameLease? decodedFrame)
    {
        decodedFrame = null;

        if (!IsSupported || _disposed || encodedPayload.IsEmpty)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (!EnsureCodecContext(format.Codec))
            {
                return false;
            }

            unsafe
            {
                fixed (byte* pData = encodedPayload)
                {
                    // AVPacket layout in 64-bit FFmpeg (5.x, 6.x, 7.x):
                    // offset 24: uint8_t *data
                    // offset 32: int size
                    Marshal.WriteIntPtr(_packet, 24, (IntPtr)pData);
                    Marshal.WriteInt32(_packet, 32, encodedPayload.Length);

                    var sendResult = _sendPacket!(_codecContext, _packet);
                    if (sendResult is -11 or -35)
                    {
                        if (_receiveFrame!(_codecContext, _frame) == 0)
                        {
                            _frameUnref!(_frame);
                        }
                        sendResult = _sendPacket(_codecContext, _packet);
                    }
                    if (sendResult == -12 &&
                        IsHardwareAccelerated &&
                        _wasAdaptivePoolTrimmed &&
                        !_adaptiveDpbDisabled &&
                        TryExpandHardwareDecoderPool(format.Codec))
                    {
                        sendResult = _sendPacket(_codecContext, _packet);
                    }
                    if (sendResult < 0)
                    {
                        return false;
                    }

                    var recvResult = _receiveFrame!(_codecContext, _frame);
                    if (recvResult == -12 &&
                        IsHardwareAccelerated &&
                        _wasAdaptivePoolTrimmed &&
                        !_adaptiveDpbDisabled &&
                        TryExpandHardwareDecoderPool(format.Codec))
                    {
                        _ = _sendPacket(_codecContext, _packet);
                        recvResult = _receiveFrame(_codecContext, _frame);
                    }
                    if (recvResult != 0)
                    {
                        // Needs more packets (e.g. waiting for keyframe or B-frames)
                        return false;
                    }

                    // AVFrame layout in 64-bit FFmpeg:
                    // offset 0..31: uint8_t *data[4]
                    // offset 64..79: int linesize[4]
                    // offset 104: int width
                    // offset 108: int height
                    var sourceFrame = _frame;

                    var pixFmt = Marshal.ReadInt32(sourceFrame, 116);
                    var width = Marshal.ReadInt32(sourceFrame, 104);
                    var height = Marshal.ReadInt32(sourceFrame, 108);

                    var data0 = Marshal.ReadIntPtr(sourceFrame, 0);
                    var data1 = Marshal.ReadIntPtr(sourceFrame, IntPtr.Size);
                    var data2 = Marshal.ReadIntPtr(sourceFrame, IntPtr.Size * 2);

                    var lineSize0 = Marshal.ReadInt32(sourceFrame, 64);
                    var lineSize1 = Marshal.ReadInt32(sourceFrame, 68);
                    var lineSize2 = Marshal.ReadInt32(sourceFrame, 72);

                    // If hardware frame (Windows D3D11VA = 171/174, DXVA2 = 53; Linux VAAPI = _currentHwPixelFormat)
                    if (pixFmt == _currentHwPixelFormat ||
                        (OperatingSystem.IsWindows() && pixFmt is 171 or 174 or 53))
                    {
                        // Path A1: Windows presenter supports direct D3D11Texture (GpuComposition / NativeSurface)
                        if (OperatingSystem.IsWindows() &&
                            CanOutputD3D11Texture &&
                            _frameClone is not null &&
                            width > 0 &&
                            height > 0 &&
                            data0 != IntPtr.Zero)
                        {
                            if (Interlocked.Exchange(ref _singleSnapshotRequested, 0) != 0)
                            {
                                TryCaptureOneShotHardwareSnapshot(width, height);
                            }

                            var clone = _frameClone(_frame);
                            if (clone != IntPtr.Zero)
                            {
                                var lease = new WebRtcMediaFrameLease(clone, ReleaseClonedFrameAction);
                                lease.ResetD3D11(width, height, data0, (int)data1);
                                decodedFrame = lease;
                                _frameUnref!(_frame);
                                return true;
                            }
                        }

                        // Path A2: Linux presenter supports zero-copy DRM PRIME DMA-BUF (GpuComposition / NativeSurface)
                        if (OperatingSystem.IsLinux() &&
                            CanOutputDmaBuf &&
                            width > 0 &&
                            height > 0 &&
                            TryExportLinuxDmaBufFrame(width, height, out var dmaBufLease))
                        {
                            decodedFrame = dmaBufLease;
                            _frameUnref!(_frame);
                            return true;
                        }

                        // Path B: Presenter wants CPU memory (SoftwareBitmap), try transfer or fallback to software decoding
                        var transferred = false;
                        if (_hwFrameTransferData is not null)
                        {
                            _frameUnref!(_transferFrame);
                            var transferRes = _hwFrameTransferData(_transferFrame, _frame, 0);
                            if (transferRes >= 0)
                            {
                                sourceFrame = _transferFrame;
                                pixFmt = Marshal.ReadInt32(sourceFrame, 116);
                                lineSize0 = Marshal.ReadInt32(sourceFrame, 64);
                                lineSize1 = Marshal.ReadInt32(sourceFrame, 68);
                                lineSize2 = Marshal.ReadInt32(sourceFrame, 72);
                                data0 = Marshal.ReadIntPtr(sourceFrame, 0);
                                data1 = Marshal.ReadIntPtr(sourceFrame, IntPtr.Size);
                                data2 = Marshal.ReadIntPtr(sourceFrame, IntPtr.Size * 2);
                                transferred = true;
                            }
                        }

                        if (!transferred)
                        {
                            // Transfer failed or unavailable: smoothly fallback to software decoding
                            _frameUnref!(_frame);
                            FallbackToSoftware(format.Codec);
                            return false;
                        }
                    }

                    if (width <= 0 || height <= 0 || lineSize0 <= 0 || data0 == IntPtr.Zero)
                    {
                        _frameUnref!(_frame);
                        if (sourceFrame != _frame)
                        {
                            _frameUnref!(_transferFrame);
                        }
                        return false;
                    }

                    // Expose YUV420P / YUVJ420P planes (zero-copy AVFrame clone when available)
                    if (pixFmt is 0 or 12) // AV_PIX_FMT_YUV420P (0) or AV_PIX_FMT_YUVJ420P (12)
                    {
                        if (lineSize1 <= 0 || lineSize2 <= 0 || data1 == IntPtr.Zero || data2 == IntPtr.Zero)
                        {
                            _frameUnref!(_frame);
                            if (sourceFrame != _frame)
                            {
                                _frameUnref!(_transferFrame);
                            }
                            return false;
                        }

                        if (_frameClone is not null)
                        {
                            var clone = _frameClone(sourceFrame);
                            if (clone != IntPtr.Zero)
                            {
                                var cloneData0 = Marshal.ReadIntPtr(clone, 0);
                                var cloneData1 = Marshal.ReadIntPtr(clone, IntPtr.Size);
                                var cloneData2 = Marshal.ReadIntPtr(clone, IntPtr.Size * 2);
                                var cloneStride0 = Marshal.ReadInt32(clone, 64);
                                var cloneStride1 = Marshal.ReadInt32(clone, 68);
                                var cloneStride2 = Marshal.ReadInt32(clone, 72);
                                var lease = new WebRtcMediaFrameLease(clone, ReleaseClonedFrameAction);
                                lease.ResetExternalYuv420P(width, height, cloneData0, cloneData1, cloneData2, cloneStride0, cloneStride1, cloneStride2);
                                lease.IsFullRange = (pixFmt == 12);
                                decodedFrame = lease;

                                _frameUnref!(_frame);
                                if (sourceFrame != _frame)
                                {
                                    _frameUnref!(_transferFrame);
                                }
                                return true;
                            }
                        }

                        var ySize = lineSize0 * height;
                        var uSize = lineSize1 * (height / 2);
                        var vSize = lineSize2 * (height / 2);
                        var totalSize = ySize + uSize + vSize;
                        if (totalSize <= 0)
                        {
                            _frameUnref!(_frame);
                            if (sourceFrame != _frame)
                            {
                                _frameUnref!(_transferFrame);
                            }
                            return false;
                        }

                        var buffer = pool.Rent(totalSize);
                        var fallbackLease = new WebRtcMediaFrameLease(buffer, totalSize, pool);

                        var dstY = buffer;
                        var dstU = buffer + ySize;
                        var dstV = buffer + ySize + uSize;

                        Buffer.MemoryCopy((void*)data0, (void*)dstY, ySize, ySize);
                        Buffer.MemoryCopy((void*)data1, (void*)dstU, uSize, uSize);
                        Buffer.MemoryCopy((void*)data2, (void*)dstV, vSize, vSize);

                        fallbackLease.ResetYuv420P(width, height, lineSize0, lineSize1);
                        fallbackLease.IsFullRange = (pixFmt == 12);
                        decodedFrame = fallbackLease;

                        _frameUnref!(_frame);
                        if (sourceFrame != _frame)
                        {
                            _frameUnref!(_transferFrame);
                        }
                        return true;
                    }
                    else if (pixFmt == 23) // AV_PIX_FMT_NV12 (standard D3D11VA transfer output)
                    {
                        if (lineSize1 <= 0 || data1 == IntPtr.Zero)
                        {
                            _frameUnref!(_frame);
                            if (sourceFrame != _frame)
                            {
                                _frameUnref!(_transferFrame);
                            }
                            return false;
                        }

                        if (_frameClone is not null)
                        {
                            var clone = _frameClone(sourceFrame);
                            if (clone != IntPtr.Zero)
                            {
                                var cloneData0 = Marshal.ReadIntPtr(clone, 0);
                                var cloneData1 = Marshal.ReadIntPtr(clone, IntPtr.Size);
                                var cloneStride0 = Marshal.ReadInt32(clone, 64);
                                var cloneStride1 = Marshal.ReadInt32(clone, 68);
                                var lease = new WebRtcMediaFrameLease(clone, ReleaseClonedFrameAction);
                                lease.ResetExternalNv12(width, height, cloneData0, cloneData1, cloneStride0, cloneStride1);
                                decodedFrame = lease;

                                _frameUnref!(_frame);
                                if (sourceFrame != _frame)
                                {
                                    _frameUnref!(_transferFrame);
                                }
                                return true;
                            }
                        }

                        var ySize = lineSize0 * height;
                        var uvSize = lineSize1 * (height / 2);
                        var totalSize = ySize + uvSize;
                        if (totalSize <= 0)
                        {
                            _frameUnref!(_frame);
                            if (sourceFrame != _frame)
                            {
                                _frameUnref!(_transferFrame);
                            }
                            return false;
                        }

                        var buffer = pool.Rent(totalSize);
                        var fallbackLease = new WebRtcMediaFrameLease(buffer, totalSize, pool);

                        Buffer.MemoryCopy((void*)data0, (void*)buffer, ySize, ySize);
                        Buffer.MemoryCopy((void*)data1, (void*)(buffer + ySize), uvSize, uvSize);

                        fallbackLease.ResetNv12(width, height, lineSize0, lineSize1);
                        decodedFrame = fallbackLease;

                        _frameUnref!(_frame);
                        if (sourceFrame != _frame)
                        {
                            _frameUnref!(_transferFrame);
                        }
                        return true;
                    }
                    else if (pixFmt is 28 or 30 or 32) // BGRA / BGR0
                    {
                        var size = lineSize0 * height;
                        if (size <= 0)
                        {
                            _frameUnref!(_frame);
                            if (sourceFrame != _frame)
                            {
                                _frameUnref!(_transferFrame);
                            }
                            return false;
                        }

                        if (_frameClone is not null)
                        {
                            var clone = _frameClone(sourceFrame);
                            if (clone != IntPtr.Zero)
                            {
                                var cloneData0 = Marshal.ReadIntPtr(clone, 0);
                                var cloneStride0 = Marshal.ReadInt32(clone, 64);
                                var lease = new WebRtcMediaFrameLease(clone, ReleaseClonedFrameAction);
                                lease.ResetExternalBgra(width, height, cloneData0, cloneStride0);
                                decodedFrame = lease;

                                _frameUnref!(_frame);
                                if (sourceFrame != _frame)
                                {
                                    _frameUnref!(_transferFrame);
                                }
                                return true;
                            }
                        }

                        var buffer = pool.Rent(size);
                        var fallbackLease = new WebRtcMediaFrameLease(buffer, size, pool);
                        Buffer.MemoryCopy((void*)data0, (void*)buffer, size, size);
                        fallbackLease.ResetBgra(width, height, lineSize0);
                        decodedFrame = fallbackLease;

                        _frameUnref!(_frame);
                        if (sourceFrame != _frame)
                        {
                            _frameUnref!(_transferFrame);
                        }
                        return true;
                    }
                    else
                    {
                        // Unrecognized format or un-transferable hardware frame
                        _frameUnref!(_frame);
                        if (sourceFrame != _frame)
                        {
                            _frameUnref!(_transferFrame);
                        }
                        return false;
                    }
                }
            }
        }
    }

    private unsafe void TryCaptureOneShotHardwareSnapshot(int width, int height)
    {
        var handler = OneShotSnapshotCaptured;
        if (handler is null || _hwFrameTransferData is null || width <= 0 || height <= 0)
        {
            return;
        }

        try
        {
            _frameUnref!(_transferFrame);
            if (_hwFrameTransferData(_transferFrame, _frame, 0) < 0)
            {
                return;
            }

            var pixFmt = Marshal.ReadInt32(_transferFrame, 116);
            var data0 = Marshal.ReadIntPtr(_transferFrame, 0);
            var data1 = Marshal.ReadIntPtr(_transferFrame, IntPtr.Size);
            var data2 = Marshal.ReadIntPtr(_transferFrame, IntPtr.Size * 2);
            var lineSize0 = Marshal.ReadInt32(_transferFrame, 64);
            var lineSize1 = Marshal.ReadInt32(_transferFrame, 68);
            var lineSize2 = Marshal.ReadInt32(_transferFrame, 72);
            if (data0 == IntPtr.Zero || lineSize0 <= 0)
            {
                return;
            }

            var bgraStride = checked(width * 4);
            var bgraBytes = RuntimeCompat.AllocateBytes(checked(bgraStride * height));
            fixed (byte* dst = bgraBytes)
            {
                if (pixFmt == 23 && data1 != IntPtr.Zero && lineSize1 > 0) // NV12
                {
                    WebRtcPixelConverter.Nv12ToBgra32(
                        data0, lineSize0, data1, lineSize1, (IntPtr)dst, width, height, bgraStride);
                }
                else if (pixFmt is 0 or 12 && data1 != IntPtr.Zero && data2 != IntPtr.Zero && lineSize1 > 0 && lineSize2 > 0) // YUV420P/YUVJ420P
                {
                    WebRtcPixelConverter.Yuv420PToBgra32(
                        data0, lineSize0, data1, lineSize1, data2, lineSize2, (IntPtr)dst, width, height, bgraStride, pixFmt == 12);
                }
                else if (pixFmt is 28 or 30 or 32) // BGRA/BGR0
                {
                    var src = (byte*)data0;
                    for (var row = 0; row < height; row++)
                    {
                        Buffer.MemoryCopy(
                            src + ((long)row * lineSize0),
                            dst + ((long)row * bgraStride),
                            bgraStride,
                            bgraStride);
                    }
                }
                else
                {
                    return;
                }
            }

            handler(new MediaSnapshot(
                bgraBytes,
                width,
                height,
                bgraStride,
                MediaPixelFormat.Bgra32,
                DateTimeOffset.UtcNow));
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning(
                "WebRTC hardware snapshot transfer failed: {0}",
                exception.Message);
        }
        finally
        {
            _frameUnref!(_transferFrame);
        }
    }

    private bool TryExportLinuxDmaBufFrame(
        int width,
        int height,
        out WebRtcMediaFrameLease? lease)
    {
        lease = null;
        if (_hwFrameMap is null || _getPixFmt is null)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _singleSnapshotRequested, 0) != 0)
        {
            TryCaptureOneShotHardwareSnapshot(width, height);
        }

        var drmPrimeFormat = _drmPrimePixelFormat;
        if (drmPrimeFormat < 0)
        {
            drmPrimeFormat = _getPixFmt("drm_prime");
            if (drmPrimeFormat < 0)
            {
                return false;
            }

            _drmPrimePixelFormat = drmPrimeFormat;
        }

        var drmFrame = _frameAlloc!();
        if (drmFrame == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            // AVFrame.format offset = 116 on 64-bit FFmpeg 7/8/9; AV_HWFRAME_MAP_READ = 1.
            Marshal.WriteInt32(drmFrame, 116, drmPrimeFormat);
            if (_hwFrameMap(drmFrame, _frame, 1) < 0)
            {
                _frameFree!(ref drmFrame);
                return false;
            }

            _frameCopyProps?.Invoke(drmFrame, _frame);
            var descriptorPointer = Marshal.ReadIntPtr(drmFrame, 0);
            var dmaBuf = WebRtcDmaBufDescriptorReader.Read(descriptorPointer);
            var exportedLease = new WebRtcMediaFrameLease(drmFrame, ReleaseClonedFrameAction);
            exportedLease.ResetDmaBuf(width, height, dmaBuf);
            lease = exportedLease;
            return true;
        }
        catch
        {
            if (drmFrame != IntPtr.Zero)
            {
                _frameFree!(ref drmFrame);
            }

            return false;
        }
    }

    private bool EnsureCodecContext(VideoCodecsEnum codec)
    {
        var isWindows = OperatingSystem.IsWindows();
        var isLinux = OperatingSystem.IsLinux();
        if (DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired && !isWindows && !isLinux)
        {
            throw new NotSupportedException("WebRTC hardware decoding is currently supported only on Windows and Linux.");
        }

        var backendDisplayName = isWindows ? "D3D11VA" : "VAAPI";
        var backendDeviceTypeName = isWindows ? "d3d11va" : "vaapi";
        var fallbackDeviceType = isWindows ? 7 : 3;

        if (!IsSupported)
        {
            if (DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired)
            {
                throw new InvalidOperationException(
                    $"Hardware decoding ({backendDisplayName}) is required by policy, but native FFmpeg libraries are not available.");
            }

            return false;
        }

        if (_codecContext != IntPtr.Zero && _currentCodec == codec)
        {
            if (DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired && !IsHardwareAccelerated)
            {
                throw new InvalidOperationException("Hardware decoding is required by policy, but is not active.");
            }

            return true;
        }

        if (_codecContext != IntPtr.Zero)
        {
            FreeCodecContext(ref _codecContext);
            _codecContext = IntPtr.Zero;
        }

        IsHardwareAccelerated = false;

        var codecName = codec switch
        {
            VideoCodecsEnum.H264 => "h264",
            VideoCodecsEnum.H265 => "hevc",
            VideoCodecsEnum.JPEG => "mjpeg",
            VideoCodecsEnum.VP8 => "vp8",
            VideoCodecsEnum.VP9 => "vp9",
            VideoCodecsEnum.AV1 => "av1",
            _ => null
        };

        if (codecName is null)
        {
            return false;
        }

        var pCodec = _findDecoderByName!(codecName);
        if (pCodec == IntPtr.Zero)
        {
            return false;
        }

        var useSharedHardwareDevice = ResolveUseSharedHardwareDevice();
        var extraHardwareFrames = ResolveExtraHardwareFrames();
        var maxHardwareAttempts = useSharedHardwareDevice ? 2 : 1;

        for (var attempt = 0; attempt < maxHardwareAttempts; attempt++)
        {
            var ctx = _allocContext3!(pCodec);
            if (ctx == IntPtr.Zero)
            {
                return false;
            }

            IsHardwareAccelerated = false;

            // Configure platform hardware acceleration (Windows D3D11VA / Linux VAAPI) if requested
            if (DecodingPolicy != MediaVideoDecodingPolicy.SoftwareOnly &&
                (isWindows || isLinux) &&
                _hwDeviceCtxCreate is not null &&
                _codecGetHwConfig is not null &&
                _bufferRef is not null &&
                _bufferUnref is not null)
            {
                try
                {
                    var devType = _hwDeviceFindTypeByName?.Invoke(backendDeviceTypeName) ?? fallbackDeviceType;
                    var hwPixFmt = devType >= 0 ? FindHardwarePixelFormat(pCodec, devType) : -1;
                    if (hwPixFmt >= 0)
                    {
                        var activeHwDevice = AcquireHardwareDeviceLocked(backendDeviceTypeName, devType, useSharedHardwareDevice);
                        if (activeHwDevice != IntPtr.Zero)
                        {
                            var devRef = _bufferRef(activeHwDevice);
                            if (devRef != IntPtr.Zero)
                            {
                                _currentHwPixelFormat = hwPixFmt;
                                _activeHardwareBackendName = backendDisplayName;
                                _wasAdaptivePoolTrimmed = false;
                                _allocatedHardwarePoolSize = 0;
                                _shaderResourceBindEnabled = false;
                                var wantDirectHwFrames = isWindows ? CanOutputD3D11Texture : CanOutputDmaBuf;
                                HardwareFormats[ctx] = new HardwareFormatState(
                                    this,
                                    activeHwDevice,
                                    _currentHwPixelFormat,
                                    isD3D11Va: isWindows,
                                    HardwareMemoryProfile,
                                    extraHardwareFrames,
                                    allowAdaptiveTrim: !_adaptiveDpbDisabled,
                                    wantShaderResourceBind: isWindows && CanOutputD3D11Texture);
                                _getFormatPointer = Marshal.GetFunctionPointerForDelegate(GetFormatHandler);

                                // FFmpeg 7/8/9 x64: offset 192 = get_format, offset 560 = hw_device_ctx
                                Marshal.WriteIntPtr(ctx, 192, _getFormatPointer);
                                Marshal.WriteIntPtr(ctx, 560, devRef);
                                if (wantDirectHwFrames && extraHardwareFrames > 0)
                                {
                                    _optSetInt?.Invoke(ctx, "extra_hw_frames", extraHardwareFrames, 0);
                                }
                                IsHardwareAccelerated = true;
                            }
                        }
                    }
                }
                catch
                {
                    // Fallback to software if preferred
                }
            }

            if (!IsHardwareAccelerated && DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired)
            {
                FreeCodecContext(ref ctx);
                throw new InvalidOperationException($"Hardware decoding ({backendDisplayName}) is required by policy, but failed to initialize.");
            }

            if (!IsHardwareAccelerated)
            {
                ConfigureSoftwareThreading(ctx);
            }

            var openResult = _open2!(ctx, pCodec, IntPtr.Zero);
            if (openResult >= 0)
            {
                _codecContext = ctx;
                _currentCodec = codec;
                return true;
            }

            FreeCodecContext(ref ctx);
            if (IsHardwareAccelerated && _sharedHwDeviceLease is not null)
            {
                _sharedHwDeviceLease.ReportFailure();
                _sharedHwDeviceLease.Dispose();
                _sharedHwDeviceLease = null;
                if (attempt + 1 < maxHardwareAttempts)
                {
                    continue;
                }
            }

            if (IsHardwareAccelerated && DecodingPolicy == MediaVideoDecodingPolicy.HardwarePreferred)
            {
                // Fallback to pure software decoding
                IsHardwareAccelerated = false;
                ctx = _allocContext3!(pCodec);
                if (ctx != IntPtr.Zero)
                {
                    ConfigureSoftwareThreading(ctx);
                    if (_open2!(ctx, pCodec, IntPtr.Zero) >= 0)
                    {
                        _codecContext = ctx;
                        _currentCodec = codec;
                        return true;
                    }
                    FreeCodecContext(ref ctx);
                }
            }

            return false;
        }

        return false;
    }

    private bool ResolveUseSharedHardwareDevice() =>
        HardwareDeviceSharing != MediaHardwareDeviceSharing.Dedicated;

    private int ResolveExtraHardwareFrames()
    {
        if (ExtraHardwareFrames is { } explicitCount)
        {
            return Math.Clamp(explicitCount, 0, 32);
        }

        return HardwareMemoryProfile switch
        {
            MediaHardwareMemoryProfile.HighQuality => 6,
            MediaHardwareMemoryProfile.LowMemory => 2,
            _ => 3
        };
    }

    private IntPtr AcquireHardwareDeviceLocked(string backendKey, int devType, bool useShared)
    {
        if (useShared)
        {
            if (_hwDeviceCtx != IntPtr.Zero && _bufferUnref is not null)
            {
                _bufferUnref(ref _hwDeviceCtx);
                _hwDeviceCtx = IntPtr.Zero;
            }

            if (_sharedHwDeviceLease is not null && _sharedHwDeviceLease.DeviceContext != IntPtr.Zero)
            {
                return _sharedHwDeviceLease.DeviceContext;
            }

            _sharedHwDeviceLease?.Dispose();
            _sharedHwDeviceLease = null;
            if (SharedWebRtcHardwareDevicePool.Shared.TryAcquire(
                    backendKey,
                    (out IntPtr created) =>
                    {
                        created = IntPtr.Zero;
                        return _hwDeviceCtxCreate!(ref created, devType, IntPtr.Zero, IntPtr.Zero, 0);
                    },
                    buf => _bufferRef!(buf),
                    (ref IntPtr buf) => _bufferUnref!(ref buf),
                    out var lease) &&
                lease is not null)
            {
                _sharedHwDeviceLease = lease;
                return lease.DeviceContext;
            }

            return IntPtr.Zero;
        }

        if (_sharedHwDeviceLease is not null)
        {
            _sharedHwDeviceLease.Dispose();
            _sharedHwDeviceLease = null;
        }

        if (_hwDeviceCtx == IntPtr.Zero)
        {
            var createRes = _hwDeviceCtxCreate!(ref _hwDeviceCtx, devType, IntPtr.Zero, IntPtr.Zero, 0);
            if (createRes < 0)
            {
                _hwDeviceCtx = IntPtr.Zero;
            }
        }

        return _hwDeviceCtx;
    }

    private void FallbackToSoftware(VideoCodecsEnum codec)
    {
        if (DecodingPolicy == MediaVideoDecodingPolicy.HardwareRequired)
        {
            return;
        }

        if (_codecContext != IntPtr.Zero)
        {
            FreeCodecContext(ref _codecContext);
            _codecContext = IntPtr.Zero;
        }

        IsHardwareAccelerated = false;

        var codecName = codec switch
        {
            VideoCodecsEnum.H264 => "h264",
            VideoCodecsEnum.H265 => "hevc",
            VideoCodecsEnum.JPEG => "mjpeg",
            VideoCodecsEnum.VP8 => "vp8",
            VideoCodecsEnum.VP9 => "vp9",
            VideoCodecsEnum.AV1 => "av1",
            _ => null
        };

        if (codecName is null)
        {
            return;
        }

        var pCodec = _findDecoderByName!(codecName);
        if (pCodec == IntPtr.Zero)
        {
            return;
        }

        var ctx = _allocContext3!(pCodec);
        if (ctx == IntPtr.Zero)
        {
            return;
        }

        ConfigureSoftwareThreading(ctx);
        if (_open2!(ctx, pCodec, IntPtr.Zero) >= 0)
        {
            _codecContext = ctx;
            _currentCodec = codec;
        }
        else
        {
            FreeCodecContext(ref ctx);
        }
    }

    private static void ConfigureSoftwareThreading(IntPtr ctx)
    {
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        _optSetInt?.Invoke(ctx, "threads", threads, 0);
        _optSet?.Invoke(ctx, "thread_type", "slice", 0);
    }

    private bool TryExpandHardwareDecoderPool(VideoCodecsEnum codec)
    {
        _adaptiveDpbDisabled = true;
        if (_codecContext != IntPtr.Zero)
        {
            FreeCodecContext(ref _codecContext);
            _codecContext = IntPtr.Zero;
        }

        _currentCodec = null;
        return EnsureCodecContext(codec);
    }

    private static void FreeCodecContext(ref IntPtr context)
    {
        var previous = context;
        try { _freeContext!(ref context); }
        finally { HardwareFormats.TryRemove(previous, out _); }
    }

    [AOT.MonoPInvokeCallback(typeof(AvCodecGetFormat))]
    private static int SelectHardwareFormat(IntPtr avctx, IntPtr formats)
    {
        if (formats == IntPtr.Zero || !HardwareFormats.TryGetValue(avctx, out var state))
        {
            return -1;
        }

        unsafe
        {
            var p = (int*)formats;
            while (*p != -1)
            {
                if (*p == state.HardwarePixelFormat)
                {
                    TryConfigureHardwareFramesContext(avctx, state);
                    return *p;
                }
                p++;
            }
            return *(int*)formats;
        }
    }

    private static void TryConfigureHardwareFramesContext(
        IntPtr codecContext,
        HardwareFormatState state)
    {
        const int expectedHwFramesOffset = 552;
        if (IntPtr.Size != 8 ||
            _codecGetHwFramesParams is null ||
            _hwFrameCtxInit is null ||
            _bufferUnref is null ||
            _optFind is null ||
            state.ActiveDeviceContext == IntPtr.Zero)
        {
            return;
        }

        var optionOffsetField = IntPtr.Size * 2;
        var extraOpt = _optFind(codecContext, "extra_hw_frames", null, 0, 0);
        if (extraOpt == IntPtr.Zero ||
            Marshal.ReadInt32(extraOpt, optionOffsetField) - 20 != expectedHwFramesOffset)
        {
            return;
        }

        var refsOpt = _optFind(codecContext, "refs", null, 0, 0);
        var hasBOpt = _optFind(codecContext, "has_b_frames", null, 0, 0);
        var codecRefs = refsOpt != IntPtr.Zero
            ? Marshal.ReadInt32(codecContext, Marshal.ReadInt32(refsOpt, optionOffsetField))
            : 0;
        var hasBFrames = hasBOpt != IntPtr.Zero
            ? Marshal.ReadInt32(codecContext, Marshal.ReadInt32(hasBOpt, optionOffsetField))
            : 0;

        var wantShaderResourceBind = state.IsD3D11Va && state.WantShaderResourceBind;
        if (TryAllocateAndAttachFramesContext(
                codecContext,
                state,
                expectedHwFramesOffset,
                codecRefs,
                hasBFrames,
                addShaderResourceBind: wantShaderResourceBind))
        {
            return;
        }

        if (wantShaderResourceBind)
        {
            _ = TryAllocateAndAttachFramesContext(
                codecContext,
                state,
                expectedHwFramesOffset,
                codecRefs,
                hasBFrames,
                addShaderResourceBind: false);
        }
    }

    private static bool TryAllocateAndAttachFramesContext(
        IntPtr codecContext,
        HardwareFormatState state,
        int hwFramesOffset,
        int codecRefs,
        int hasBFrames,
        bool addShaderResourceBind)
    {
        const int d3d11BindShaderResource = 0x08;
        const int d3d11BindDecoder = 0x200;

        if (_codecGetHwFramesParams!(
                codecContext,
                state.ActiveDeviceContext,
                state.HardwarePixelFormat,
                out var framesRef) < 0 ||
            framesRef == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var framesData = Marshal.ReadIntPtr(framesRef, IntPtr.Size);
            var framesSize = (long)Marshal.ReadIntPtr(framesRef, IntPtr.Size * 2);
            if (framesData == IntPtr.Zero || (framesSize != 80 && framesSize != 88))
            {
                _bufferUnref!(ref framesRef);
                return false;
            }

            var isFf7 = framesSize == 88;
            var hwctxOffset = isFf7 ? 32 : 24;
            var poolSizeOffset = isFf7 ? 64 : 56;
            var formatOffset = isFf7 ? 68 : 60;
            var widthOffset = isFf7 ? 76 : 68;
            var heightOffset = isFf7 ? 80 : 72;

            var actualFormat = Marshal.ReadInt32(framesData, formatOffset);
            var defaultPoolSize = Marshal.ReadInt32(framesData, poolSizeOffset);
            var width = Marshal.ReadInt32(framesData, widthOffset);
            var height = Marshal.ReadInt32(framesData, heightOffset);
            if (actualFormat != state.HardwarePixelFormat ||
                defaultPoolSize is < 1 or > 128 ||
                width is < 16 or > 32768 ||
                height is < 16 or > 32768)
            {
                _bufferUnref!(ref framesRef);
                return false;
            }

            var (targetPoolSize, isTrimmed) = ComputeAdaptivePoolSize(
                state.MemoryProfile,
                defaultPoolSize,
                state.ExtraHardwareFrames,
                codecRefs,
                hasBFrames,
                state.AllowAdaptiveTrim);
            Marshal.WriteInt32(framesData, poolSizeOffset, targetPoolSize);

            var addedShaderResource = false;
            if (addShaderResourceBind)
            {
                var hwctx = Marshal.ReadIntPtr(framesData, hwctxOffset);
                if (hwctx != IntPtr.Zero && Marshal.ReadIntPtr(hwctx, 0) == IntPtr.Zero)
                {
                    var bindFlags = Marshal.ReadInt32(hwctx, IntPtr.Size);
                    if ((bindFlags & d3d11BindDecoder) != 0)
                    {
                        Marshal.WriteInt32(hwctx, IntPtr.Size, bindFlags | d3d11BindShaderResource);
                        addedShaderResource = true;
                    }
                }
            }

            if (_hwFrameCtxInit!(framesRef) < 0)
            {
                _bufferUnref!(ref framesRef);
                return false;
            }

            var existing = Marshal.ReadIntPtr(codecContext, hwFramesOffset);
            if (existing != IntPtr.Zero)
            {
                _bufferUnref!(ref existing);
            }

            Marshal.WriteIntPtr(codecContext, hwFramesOffset, framesRef);
            state.Owner._wasAdaptivePoolTrimmed = isTrimmed;
            state.Owner._allocatedHardwarePoolSize = targetPoolSize;
            state.Owner._shaderResourceBindEnabled = addedShaderResource;
            return true;
        }
        catch
        {
            if (framesRef != IntPtr.Zero)
            {
                _bufferUnref!(ref framesRef);
            }

            return false;
        }
    }

    internal static (int TargetPoolSize, bool IsTrimmed) ComputeAdaptivePoolSize(
        MediaHardwareMemoryProfile profile,
        int defaultPoolSize,
        int extraHardwareFrames,
        int codecRefs,
        int hasBFrames,
        bool allowAdaptiveTrim = true)
    {
        var clampedDefault = Math.Max(1, defaultPoolSize);
        var clampedExtra = Math.Clamp(extraHardwareFrames, 0, 32);
        var fullPoolSize = clampedDefault + Math.Max(3, clampedExtra);

        if (!allowAdaptiveTrim || profile == MediaHardwareMemoryProfile.HighQuality)
        {
            return (fullPoolSize, false);
        }

        if (codecRefs <= 0 && hasBFrames <= 0)
        {
            return (fullPoolSize, false);
        }

        var safeRefs = Math.Clamp(codecRefs, 0, 16);
        var safeBFrames = Math.Clamp(hasBFrames, 0, 16);
        var streamDpb = safeBFrames == 0
            ? safeRefs
            : Math.Min(16, Math.Max(safeRefs, safeBFrames) + Math.Min(safeRefs, safeBFrames));

        var safetyMargin = profile == MediaHardwareMemoryProfile.LowMemory ? 2 : 4;
        var floor = profile == MediaHardwareMemoryProfile.LowMemory ? 6 : 10;
        var target = Math.Min(fullPoolSize, Math.Max(floor, streamDpb + safetyMargin + clampedExtra));
        return (target, target < fullPoolSize);
    }

    private sealed class HardwareFormatState(
        FfmpegWebRtcVideoDecoder owner,
        IntPtr activeDeviceContext,
        int hardwarePixelFormat,
        bool isD3D11Va,
        MediaHardwareMemoryProfile memoryProfile,
        int extraHardwareFrames,
        bool allowAdaptiveTrim,
        bool wantShaderResourceBind)
    {
        public readonly FfmpegWebRtcVideoDecoder Owner = owner;
        public readonly IntPtr ActiveDeviceContext = activeDeviceContext;
        public readonly int HardwarePixelFormat = hardwarePixelFormat;
        public readonly bool IsD3D11Va = isD3D11Va;
        public readonly MediaHardwareMemoryProfile MemoryProfile = memoryProfile;
        public readonly int ExtraHardwareFrames = extraHardwareFrames;
        public readonly bool AllowAdaptiveTrim = allowAdaptiveTrim;
        public readonly bool WantShaderResourceBind = wantShaderResourceBind;
    }

    private static int FindHardwarePixelFormat(IntPtr codec, int deviceType)
    {
        if (_codecGetHwConfig is null)
        {
            return -1;
        }

        for (var index = 0; ; index++)
        {
            var config = _codecGetHwConfig(codec, index);
            if (config == IntPtr.Zero)
            {
                return -1;
            }

            var pixelFormat = Marshal.ReadInt32(config, 0);
            var methods = Marshal.ReadInt32(config, sizeof(int));
            var devType = Marshal.ReadInt32(config, sizeof(int) * 2);

            // HardwareDeviceContextMethod = 0x01
            if (devType == deviceType && (methods & 0x01) != 0)
            {
                return pixelFormat;
            }
        }
    }

    public void Flush()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_codecContext != IntPtr.Zero)
            {
                _flushBuffers!(_codecContext);
            }

            if (_frame != IntPtr.Zero)
            {
                _frameUnref!(_frame);
            }

            if (_transferFrame != IntPtr.Zero)
            {
                _frameUnref!(_transferFrame);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_codecContext != IntPtr.Zero)
            {
                FreeCodecContext(ref _codecContext);
                _codecContext = IntPtr.Zero;
            }

            if (_packet != IntPtr.Zero)
            {
                _packetFree!(ref _packet);
                _packet = IntPtr.Zero;
            }

            if (_frame != IntPtr.Zero)
            {
                _frameFree!(ref _frame);
                _frame = IntPtr.Zero;
            }

            if (_transferFrame != IntPtr.Zero)
            {
                _frameFree!(ref _transferFrame);
                _transferFrame = IntPtr.Zero;
            }

            if (_sharedHwDeviceLease is not null)
            {
                _sharedHwDeviceLease.Dispose();
                _sharedHwDeviceLease = null;
            }

            if (_hwDeviceCtx != IntPtr.Zero && _bufferUnref is not null)
            {
                _bufferUnref(ref _hwDeviceCtx);
                _hwDeviceCtx = IntPtr.Zero;
            }
        }
    }

    private static bool ProbeNativeLibraries()
    {
        try
        {
            var avutilNames = new[] { "avutil-61", "avutil-60", "avutil-59", "avutil-58", "avutil-57", "avutil", "libavutil.so.61", "libavutil.so.60", "libavutil.so.59", "libavutil.so.58", "libavutil.so", "libavutil_neon.so" };
            var swresampleNames = new[] { "swresample-7", "swresample-6", "swresample-5", "swresample-4", "swresample", "libswresample.so.7", "libswresample.so.6", "libswresample.so.5", "libswresample.so.4", "libswresample.so", "libswresample_neon.so" };
            var avcodecNames = new[] { "avcodec-63", "avcodec-62", "avcodec-61", "avcodec-60", "avcodec-59", "avcodec", "libavcodec.so.63", "libavcodec.so.62", "libavcodec.so.61", "libavcodec.so.60", "libavcodec.so", "libavcodec_neon.so" };

            var searchDirs = BuildNativeSearchDirectories();

            // Some Android FFmpeg builds reference libandroid symbols from avutil
            // without declaring libandroid as a direct dependency. Loading avcodec
            // first brings both dependencies into the same linker group.
            if (OperatingSystem.IsAndroid())
            {
                var codecName = RuntimeInformation.ProcessArchitecture == Architecture.Arm
                    ? "libavcodec_neon.so"
                    : "libavcodec.so";
                NativeLibrary.TryLoad(codecName, typeof(FfmpegWebRtcVideoDecoder).Assembly,
                    null, out _avCodecHandle);
            }

            // 1. Try load avutil
            foreach (var name in avutilNames)
            {
                foreach (var dir in searchDirs)
                {
                    var file = Path.Combine(dir, OperatingSystem.IsWindows() ? $"{name}.dll" : name);
                    if (File.Exists(file) && NativeLibrary.TryLoad(file, out _avUtilHandle))
                    {
                        break;
                    }
                }

                if (_avUtilHandle != IntPtr.Zero || NativeLibrary.TryLoad(name, typeof(FfmpegWebRtcVideoDecoder).Assembly, null, out _avUtilHandle))
                {
                    break;
                }
            }

            if (_avUtilHandle == IntPtr.Zero)
            {
                return false;
            }

            // 1.5 Preload swresample before avcodec so Linux dlopen can resolve libavcodec's
            // NEEDED dependency on libswresample without requiring runtimes/<rid>/native in LD_LIBRARY_PATH.
            foreach (var name in swresampleNames)
            {
                foreach (var dir in searchDirs)
                {
                    var file = Path.Combine(dir, OperatingSystem.IsWindows() ? $"{name}.dll" : name);
                    if (File.Exists(file) && NativeLibrary.TryLoad(file, out _swResampleHandle))
                    {
                        break;
                    }
                }

                if (_swResampleHandle != IntPtr.Zero || NativeLibrary.TryLoad(name, typeof(FfmpegWebRtcVideoDecoder).Assembly, null, out _swResampleHandle))
                {
                    break;
                }
            }

            // 2. Try load avcodec
            foreach (var name in avcodecNames)
            {
                foreach (var dir in searchDirs)
                {
                    var file = Path.Combine(dir, OperatingSystem.IsWindows() ? $"{name}.dll" : name);
                    if (File.Exists(file) && NativeLibrary.TryLoad(file, out _avCodecHandle))
                    {
                        break;
                    }
                }

                if (_avCodecHandle != IntPtr.Zero || NativeLibrary.TryLoad(name, typeof(FfmpegWebRtcVideoDecoder).Assembly, null, out _avCodecHandle))
                {
                    break;
                }
            }

            if (_avCodecHandle == IntPtr.Zero)
            {
                return false;
            }

            // Bind avcodec functions
            _findDecoderByName = Marshal.GetDelegateForFunctionPointer<AvCodecFindDecoderByName>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_find_decoder_by_name"));
            _allocContext3 = Marshal.GetDelegateForFunctionPointer<AvCodecAllocContext3>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_alloc_context3"));
            _open2 = Marshal.GetDelegateForFunctionPointer<AvCodecOpen2>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_open2"));
            _sendPacket = Marshal.GetDelegateForFunctionPointer<AvCodecSendPacket>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_send_packet"));
            _receiveFrame = Marshal.GetDelegateForFunctionPointer<AvCodecReceiveFrame>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_receive_frame"));
            _flushBuffers = Marshal.GetDelegateForFunctionPointer<AvCodecFlushBuffers>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_flush_buffers"));
            _freeContext = Marshal.GetDelegateForFunctionPointer<AvCodecFreeContext>(
                NativeLibrary.GetExport(_avCodecHandle, "avcodec_free_context"));
            _packetAlloc = Marshal.GetDelegateForFunctionPointer<AvPacketAlloc>(
                NativeLibrary.GetExport(_avCodecHandle, "av_packet_alloc"));
            _packetFree = Marshal.GetDelegateForFunctionPointer<AvPacketFree>(
                NativeLibrary.GetExport(_avCodecHandle, "av_packet_free"));

            if (NativeLibrary.TryGetExport(_avCodecHandle, "avcodec_get_hw_config", out var pGetHwConfig))
            {
                _codecGetHwConfig = Marshal.GetDelegateForFunctionPointer<AvCodecGetHardwareConfig>(pGetHwConfig);
            }
            if (NativeLibrary.TryGetExport(_avCodecHandle, "avcodec_get_hw_frames_parameters", out var pGetHwFramesParams))
            {
                _codecGetHwFramesParams = Marshal.GetDelegateForFunctionPointer<AvCodecGetHwFramesParameters>(pGetHwFramesParams);
            }

            // Bind avutil functions
            _frameAlloc = Marshal.GetDelegateForFunctionPointer<AvFrameAlloc>(
                NativeLibrary.GetExport(_avUtilHandle, "av_frame_alloc"));
            _frameFree = Marshal.GetDelegateForFunctionPointer<AvFrameFree>(
                NativeLibrary.GetExport(_avUtilHandle, "av_frame_free"));
            _frameUnref = Marshal.GetDelegateForFunctionPointer<AvFrameUnref>(
                NativeLibrary.GetExport(_avUtilHandle, "av_frame_unref"));
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_frame_clone", out var pClone))
            {
                _frameClone = Marshal.GetDelegateForFunctionPointer<AvFrameClone>(pClone);
            }

            // Bind hardware acceleration functions if present in avutil
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_hwdevice_ctx_create", out var pHwCreate))
            {
                _hwDeviceCtxCreate = Marshal.GetDelegateForFunctionPointer<AvHwDeviceCtxCreate>(pHwCreate);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_hwdevice_find_type_by_name", out var pHwFind))
            {
                _hwDeviceFindTypeByName = Marshal.GetDelegateForFunctionPointer<AvHwdeviceFindTypeByName>(pHwFind);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_buffer_ref", out var pBufRef))
            {
                _bufferRef = Marshal.GetDelegateForFunctionPointer<AvBufferRef>(pBufRef);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_buffer_unref", out var pBufUnref))
            {
                _bufferUnref = Marshal.GetDelegateForFunctionPointer<AvBufferUnref>(pBufUnref);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_hwframe_transfer_data", out var pTransfer))
            {
                _hwFrameTransferData = Marshal.GetDelegateForFunctionPointer<AvHwFrameTransferData>(pTransfer);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_hwframe_map", out var pHwFrameMap))
            {
                _hwFrameMap = Marshal.GetDelegateForFunctionPointer<AvHwFrameMap>(pHwFrameMap);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_get_pix_fmt", out var pGetPixFmt))
            {
                _getPixFmt = Marshal.GetDelegateForFunctionPointer<AvGetPixFmt>(pGetPixFmt);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_frame_copy_props", out var pCopyProps))
            {
                _frameCopyProps = Marshal.GetDelegateForFunctionPointer<AvFrameCopyProps>(pCopyProps);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_hwframe_ctx_init", out var pHwFrameInit))
            {
                _hwFrameCtxInit = Marshal.GetDelegateForFunctionPointer<AvHwFrameCtxInit>(pHwFrameInit);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_opt_find", out var pOptFind))
            {
                _optFind = Marshal.GetDelegateForFunctionPointer<AvOptFind>(pOptFind);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_opt_set", out var pOptSet))
            {
                _optSet = Marshal.GetDelegateForFunctionPointer<AvOptSet>(pOptSet);
            }
            if (NativeLibrary.TryGetExport(_avUtilHandle, "av_opt_set_int", out var pOptSetInt))
            {
                _optSetInt = Marshal.GetDelegateForFunctionPointer<AvOptSetInt>(pOptSetInt);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvCodecFindDecoderByName(string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvCodecAllocContext3(IntPtr codec);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvCodecOpen2(IntPtr avctx, IntPtr codec, IntPtr options);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvCodecSendPacket(IntPtr avctx, IntPtr pkt);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvCodecReceiveFrame(IntPtr avctx, IntPtr frame);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvCodecFlushBuffers(IntPtr avctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvCodecFreeContext(ref IntPtr avctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvPacketAlloc();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvPacketFree(ref IntPtr pkt);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvFrameAlloc();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvFrameFree(ref IntPtr frame);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvFrameUnref(IntPtr frame);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvCodecGetHardwareConfig(IntPtr codec, int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvCodecGetFormat(IntPtr avctx, IntPtr fmtPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvHwdeviceFindTypeByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvHwDeviceCtxCreate(
        ref IntPtr deviceCtx,
        int deviceType,
        IntPtr device,
        IntPtr opts,
        int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvBufferRef(IntPtr buf);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AvBufferUnref(ref IntPtr buf);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvHwFrameTransferData(IntPtr dst, IntPtr src, int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvHwFrameMap(IntPtr dst, IntPtr src, int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvGetPixFmt([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvFrameCopyProps(IntPtr dst, IntPtr src);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvCodecGetHwFramesParameters(
        IntPtr avctx,
        IntPtr deviceRef,
        int hwPixFmt,
        out IntPtr outFramesRef);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvHwFrameCtxInit(IntPtr framesRef);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvOptFind(
        IntPtr obj,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? unit,
        int optFlags,
        int searchFlags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AvFrameClone(IntPtr src);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvOptSet(
        IntPtr obj,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string val,
        int searchFlags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvOptSetInt(
        IntPtr obj,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        long val,
        int searchFlags);

    private static AvFrameClone? _frameClone;
}
