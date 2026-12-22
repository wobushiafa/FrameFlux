using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameFlux.Capture;

/// <summary>
/// On-demand background FFmpeg recorder for <see cref="CaptureMediaPlayer"/>.
/// Native FFmpeg libraries (<c>avcodec</c>, <c>avformat</c>, <c>avutil</c>, <c>swscale</c>) are
/// loaded lazily ONLY when <c>StartRecordingAsync</c> is invoked, so normal capture playback incurs
/// zero overhead when recording is unused.
/// </summary>
internal sealed class CaptureStreamRecorder : IDisposable
{
    private const int AvIoFlagWrite = 2;
    private const int MaxQueuedFrames = 8;
    private const int SwsFastBilinear = 1;
    private static readonly string[] PreferredVideoEncoders =
        ["libx264", "h264_mf", "h264_nvenc", "libopenh264", "mpeg4", "mjpeg"];

    private static readonly Lazy<NativeCaptureRecorderApi?> NativeApi = new(LoadNativeApi);

    private readonly NativeCaptureRecorderApi _api;
    private readonly MediaRecordingOptions _options;
    private readonly string _outputPath;
    private readonly BlockingCollection<QueuedFrame> _queue = new(MaxQueuedFrames);
    private readonly object _enqueueSync = new();
    private readonly Stopwatch _elapsed = new();

    private IntPtr _outputContext;
    private IntPtr _encoderContext;
    private IntPtr _swsContext;
    private IntPtr _yuvFrame;
    private IntPtr _packet;
    private NativeRational _encoderTimeBase = new(1, 30);
    private NativeRational _outStreamTimeBase = new(1, 30);
    private int _configuredWidth;
    private int _configuredHeight;
    private bool _headerWritten;
    private Thread? _encoderThread;

    private long _startTimestampTicks;
    private long _lastPts = -1;
    private long _videoFramesWritten;
    private long _bytesWritten;
    private long _lastRecordedDurationTicks;
    private volatile bool _accepting = true;
    private volatile bool _limitReached;
    private int _disposed;

    private readonly record struct QueuedFrame(byte[] BgraData, int Width, int Height, int Stride, long TimestampTicks);

    internal static bool IsSupported => NativeApi.Value is not null;

    internal CaptureStreamRecorder(MediaRecordingOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        _api = NativeApi.Value ?? throw new NotSupportedException(
            "Capture recording requires loadable native FFmpeg libraries (avcodec, avformat, avutil, swscale).");

        _outputPath = Path.GetFullPath(options.OutputPath);
        var directory = Path.GetDirectoryName(_outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _elapsed.Start();
        _encoderThread = new Thread(EncoderLoop)
        {
            IsBackground = true,
            Name = "FrameFlux.Capture.Recorder",
            Priority = ThreadPriority.BelowNormal
        };
        _encoderThread.Start();
    }

    internal bool IsActive =>
        Volatile.Read(ref _disposed) == 0 && _accepting && !_limitReached;

    internal MediaRecordingStatistics GetStatistics()
    {
        var durationTicks = Interlocked.Read(ref _lastRecordedDurationTicks);
        var duration = durationTicks > 0 ? TimeSpan.FromTicks(durationTicks) : _elapsed.Elapsed;
        return new MediaRecordingStatistics(
            IsRecording: IsActive,
            OutputPath: _outputPath,
            Duration: duration,
            BytesWritten: Interlocked.Read(ref _bytesWritten),
            VideoFramesWritten: Interlocked.Read(ref _videoFramesWritten),
            AudioPacketsWritten: 0L);
    }

    internal void TryEnqueueBgraFrame(byte[] bgraData, int width, int height, int stride)
    {
        if (!_accepting || _limitReached || bgraData.Length == 0 || width <= 0 || height <= 0)
        {
            return;
        }

        lock (_enqueueSync)
        {
            if (!_accepting || _limitReached || _queue.IsAddingCompleted)
            {
                return;
            }

            // Drop oldest frame if encoder cannot keep up so live camera preview never stalls.
            if (_queue.Count >= MaxQueuedFrames)
            {
                _ = _queue.TryTake(out _);
            }

            _ = _queue.TryAdd(new QueuedFrame(bgraData, width, height, stride, Stopwatch.GetTimestamp()));
        }
    }

    internal MediaRecordingStatistics Stop()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return GetFinalStatistics();
        }

        lock (_enqueueSync)
        {
            _accepting = false;
            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var thread = _encoderThread;
        _encoderThread = null;
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(10));
        }

        CleanupNativeResources();
        _elapsed.Stop();
        _queue.Dispose();
        return GetFinalStatistics();
    }

    public void Dispose() => _ = Stop();

    private MediaRecordingStatistics GetFinalStatistics()
    {
        var bytes = Interlocked.Read(ref _bytesWritten);
        try
        {
            if (File.Exists(_outputPath))
            {
                var length = new FileInfo(_outputPath).Length;
                if (length > 0)
                {
                    bytes = length;
                    Interlocked.Exchange(ref _bytesWritten, bytes);
                }
            }
        }
        catch
        {
        }

        var durationTicks = Interlocked.Read(ref _lastRecordedDurationTicks);
        var duration = durationTicks > 0 ? TimeSpan.FromTicks(durationTicks) : _elapsed.Elapsed;
        return new MediaRecordingStatistics(
            IsRecording: false,
            OutputPath: _outputPath,
            Duration: duration,
            BytesWritten: bytes,
            VideoFramesWritten: Interlocked.Read(ref _videoFramesWritten),
            AudioPacketsWritten: 0L);
    }

    private void EncoderLoop()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                if (_limitReached)
                {
                    continue;
                }

                if (!_headerWritten)
                {
                    if (!InitializePipeline(item.Width, item.Height))
                    {
                        _limitReached = true;
                        _accepting = false;
                        continue;
                    }

                    _startTimestampTicks = item.TimestampTicks;
                }

                if (item.Width != _configuredWidth || item.Height != _configuredHeight)
                {
                    continue;
                }

                EncodeAndWriteFrame(item);
            }

            FlushEncoder();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("FrameFlux capture recorder encountered an error: {0}", ex.Message);
        }
    }

    private bool InitializePipeline(int width, int height)
    {
        // Even dimensions are required by YUV420P encoders.
        var encWidth = width & ~1;
        var encHeight = height & ~1;
        if (encWidth <= 0 || encHeight <= 0)
        {
            return false;
        }

        IntPtr codec = IntPtr.Zero;
        string? selectedName = null;
        foreach (var name in PreferredVideoEncoders)
        {
            var candidate = _api.FindEncoderByName(name);
            if (candidate != IntPtr.Zero)
            {
                codec = candidate;
                selectedName = name;
                break;
            }
        }

        if (codec == IntPtr.Zero)
        {
            return false;
        }

        var encCtx = _api.AllocContext3(codec);
        if (encCtx == IntPtr.Zero)
        {
            return false;
        }

        var pixFmtName = string.Equals(selectedName, "mjpeg", StringComparison.Ordinal) ? "yuvj420p" : "yuv420p";
        var targetPixFmt = _api.GetPixelFormat(pixFmtName);
        if (targetPixFmt < 0)
        {
            pixFmtName = "yuv420p";
            targetPixFmt = _api.GetPixelFormat("yuv420p");
        }

        _api.OptSet(encCtx, "video_size", $"{encWidth}x{encHeight}", 0);
        _api.OptSet(encCtx, "pixel_format", pixFmtName, 0);
        _api.OptSet(encCtx, "time_base", "1/30", 0);
        _api.OptSetInt(encCtx, "b", Math.Max(1_500_000L, (long)encWidth * encHeight * 4), 0);
        _api.OptSetInt(encCtx, "g", 30, 0);
        if (string.Equals(selectedName, "mjpeg", StringComparison.Ordinal))
        {
            _api.OptSetInt(encCtx, "strict", -2, 0);
        }

        if (_api.Open2(encCtx, codec, IntPtr.Zero) < 0)
        {
            _api.FreeContext(ref encCtx);
            return false;
        }

        IntPtr outCtx = IntPtr.Zero;
        IntPtr ioContext = IntPtr.Zero;
        IntPtr optionsDict = IntPtr.Zero;
        try
        {
            if (_api.FormatAllocOutputContext2(
                    out outCtx,
                    IntPtr.Zero,
                    string.IsNullOrWhiteSpace(_options.ContainerFormat) ? null : _options.ContainerFormat,
                    _outputPath) < 0 || outCtx == IntPtr.Zero)
            {
                _api.FreeContext(ref encCtx);
                return false;
            }

            var outStream = _api.FormatNewStream(outCtx, IntPtr.Zero);
            if (outStream == IntPtr.Zero)
            {
                _api.FreeContext(ref encCtx);
                return false;
            }

            var outPar = GetStreamCodecParameters(outStream);
            if (_api.ParametersFromContext(outPar, encCtx) < 0)
            {
                _api.FreeContext(ref encCtx);
                return false;
            }

            Marshal.WriteInt32(outPar, sizeof(int) * 2, 0); // Clear codec_tag
            SetStreamTimeBase(outStream, 1, 30);

            if (_api.IoOpen(out ioContext, _outputPath, AvIoFlagWrite) < 0 || ioContext == IntPtr.Zero)
            {
                _api.FreeContext(ref encCtx);
                return false;
            }

            Marshal.WriteIntPtr(outCtx, IntPtr.Size * 4, ioContext);

            if (_api.FormatWriteHeader(outCtx, ref optionsDict) < 0)
            {
                _api.FreeContext(ref encCtx);
                return false;
            }

            var frame = _api.FrameAlloc();
            var pkt = _api.PacketAlloc();
            if (frame == IntPtr.Zero || pkt == IntPtr.Zero)
            {
                if (frame != IntPtr.Zero) _api.FrameFree(ref frame);
                if (pkt != IntPtr.Zero) _api.PacketFree(ref pkt);
                _api.FreeContext(ref encCtx);
                return false;
            }

            WriteFrameDimensionsAndFormat(frame, encWidth, encHeight, targetPixFmt);
            if (_api.FrameGetBuffer(frame, 32) < 0)
            {
                _api.FrameFree(ref frame);
                _api.PacketFree(ref pkt);
                _api.FreeContext(ref encCtx);
                return false;
            }

            var sws = _api.SwsGetCachedContext(
                IntPtr.Zero,
                width,
                height,
                _api.PixelFormatBgra,
                encWidth,
                encHeight,
                targetPixFmt,
                SwsFastBilinear,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
            if (sws == IntPtr.Zero)
            {
                _api.FrameFree(ref frame);
                _api.PacketFree(ref pkt);
                _api.FreeContext(ref encCtx);
                return false;
            }

            _encoderContext = encCtx;
            _outputContext = outCtx;
            _yuvFrame = frame;
            _packet = pkt;
            _swsContext = sws;
            _configuredWidth = width;
            _configuredHeight = height;
            _encoderTimeBase = new NativeRational(1, 30);
            _outStreamTimeBase = GetStreamTimeBase(outStream);
            _headerWritten = true;
            outCtx = IntPtr.Zero;
            ioContext = IntPtr.Zero;
            return true;
        }
        finally
        {
            if (optionsDict != IntPtr.Zero)
            {
                _api.DictFree?.Invoke(ref optionsDict);
            }

            if (outCtx != IntPtr.Zero)
            {
                var pb = Marshal.ReadIntPtr(outCtx, IntPtr.Size * 4);
                if (pb != IntPtr.Zero)
                {
                    _api.IoCloseP(ref pb);
                    Marshal.WriteIntPtr(outCtx, IntPtr.Size * 4, IntPtr.Zero);
                }

                _api.FormatFreeContext(outCtx);
            }
            else if (ioContext != IntPtr.Zero)
            {
                _api.IoCloseP(ref ioContext);
            }
        }
    }

    private unsafe void EncodeAndWriteFrame(QueuedFrame item)
    {
        if (_api.FrameMakeWritable(_yuvFrame) < 0)
        {
            return;
        }

        fixed (byte* srcPtr = item.BgraData)
        {
            IntPtr* srcData = stackalloc IntPtr[4];
            int* srcStride = stackalloc int[4];
            srcData[0] = (IntPtr)srcPtr;
            srcData[1] = IntPtr.Zero;
            srcData[2] = IntPtr.Zero;
            srcData[3] = IntPtr.Zero;
            srcStride[0] = item.Stride;
            srcStride[1] = 0;
            srcStride[2] = 0;
            srcStride[3] = 0;

            IntPtr* dstData = stackalloc IntPtr[4];
            int* dstStride = stackalloc int[4];
            var lineSizeOffset = IntPtr.Size * 8;
            for (var i = 0; i < 4; i++)
            {
                dstData[i] = Marshal.ReadIntPtr(_yuvFrame, i * IntPtr.Size);
                dstStride[i] = Marshal.ReadInt32(_yuvFrame, lineSizeOffset + i * sizeof(int));
            }

            _ = _api.SwsScale(
                _swsContext,
                (IntPtr)srcData,
                (IntPtr)srcStride,
                0,
                item.Height,
                (IntPtr)dstData,
                (IntPtr)dstStride);
        }

        var elapsedSeconds = RuntimeCompat.Elapsed(_startTimestampTicks, item.TimestampTicks).TotalSeconds;
        var pts = Math.Max(0L, (long)Math.Round(elapsedSeconds * _encoderTimeBase.Denominator));
        if (pts <= _lastPts)
        {
            pts = _lastPts + 1;
        }

        _lastPts = pts;
        WriteFramePts(_yuvFrame, _api.UtilMajorVersion, pts);

        if (_api.SendFrame(_encoderContext, _yuvFrame) < 0)
        {
            return;
        }

        DrainEncodedPackets(elapsedSeconds);
    }

    private void FlushEncoder()
    {
        if (!_headerWritten || _encoderContext == IntPtr.Zero)
        {
            return;
        }

        if (_api.SendFrame(_encoderContext, IntPtr.Zero) >= 0)
        {
            DrainEncodedPackets(_elapsed.Elapsed.TotalSeconds);
        }
    }

    private void DrainEncodedPackets(double elapsedSeconds)
    {
        while (_api.ReceivePacket(_encoderContext, _packet) == 0)
        {
            try
            {
                var pktSize = ReadPacketSize(_packet);
                SetPacketStreamIndex(_packet, 0);
                _api.PacketRescaleTs(_packet, _encoderTimeBase, _outStreamTimeBase);
                if (_api.InterleavedWriteFrame(_outputContext, _packet) >= 0)
                {
                    Interlocked.Increment(ref _videoFramesWritten);
                    var totalBytes = Interlocked.Add(ref _bytesWritten, Math.Max(0, pktSize));
                    if (elapsedSeconds > 0)
                    {
                        Interlocked.Exchange(ref _lastRecordedDurationTicks, TimeSpan.FromSeconds(elapsedSeconds).Ticks);
                    }

                    CheckLimits(elapsedSeconds, totalBytes);
                }
            }
            finally
            {
                _api.PacketUnref(_packet);
            }
        }
    }

    private void CheckLimits(double recordedSeconds, long totalBytes)
    {
        if (_options.MaxDuration is { } maxDuration &&
            TimeSpan.FromSeconds(Math.Max(recordedSeconds, _elapsed.Elapsed.TotalSeconds)) >= maxDuration)
        {
            _limitReached = true;
            _accepting = false;
            return;
        }

        if (_options.MaxFileSizeBytes is { } maxBytes && totalBytes >= maxBytes)
        {
            _limitReached = true;
            _accepting = false;
        }
    }

    private void CleanupNativeResources()
    {
        var outCtx = Interlocked.Exchange(ref _outputContext, IntPtr.Zero);
        if (outCtx != IntPtr.Zero)
        {
            try
            {
                if (_headerWritten)
                {
                    _ = _api.WriteTrailer(outCtx);
                }
            }
            catch
            {
            }
            finally
            {
                var pb = Marshal.ReadIntPtr(outCtx, IntPtr.Size * 4);
                if (pb != IntPtr.Zero)
                {
                    _api.IoCloseP(ref pb);
                    Marshal.WriteIntPtr(outCtx, IntPtr.Size * 4, IntPtr.Zero);
                }

                _api.FormatFreeContext(outCtx);
            }
        }

        if (_swsContext != IntPtr.Zero)
        {
            _api.SwsFreeContext(_swsContext);
            _swsContext = IntPtr.Zero;
        }

        if (_yuvFrame != IntPtr.Zero)
        {
            var f = _yuvFrame;
            _yuvFrame = IntPtr.Zero;
            _api.FrameFree(ref f);
        }

        if (_packet != IntPtr.Zero)
        {
            var p = _packet;
            _packet = IntPtr.Zero;
            _api.PacketFree(ref p);
        }

        if (_encoderContext != IntPtr.Zero)
        {
            var c = _encoderContext;
            _encoderContext = IntPtr.Zero;
            _api.FreeContext(ref c);
        }
    }

    private static IntPtr GetStreamCodecParameters(IntPtr stream) =>
        Marshal.ReadIntPtr(stream, Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size));

    private static NativeRational GetStreamTimeBase(IntPtr stream)
    {
        var tbOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size) + IntPtr.Size * 2;
        return new NativeRational(
            Marshal.ReadInt32(stream, tbOffset),
            Math.Max(1, Marshal.ReadInt32(stream, tbOffset + sizeof(int))));
    }

    private static void SetStreamTimeBase(IntPtr stream, int num, int den)
    {
        var tbOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size) + IntPtr.Size * 2;
        Marshal.WriteInt32(stream, tbOffset, num);
        Marshal.WriteInt32(stream, tbOffset + sizeof(int), den);
    }

    private static void WriteFrameDimensionsAndFormat(IntPtr frame, int width, int height, int format)
    {
        var lineSizeOffset = IntPtr.Size * 8;
        var extendedDataOffset = lineSizeOffset + sizeof(int) * 8;
        var widthOffset = extendedDataOffset + IntPtr.Size;
        Marshal.WriteInt32(frame, widthOffset, width);
        Marshal.WriteInt32(frame, widthOffset + sizeof(int), height);
        Marshal.WriteInt32(frame, widthOffset + sizeof(int) * 3, format);
    }

    private static void WriteFramePts(IntPtr frame, int utilMajorVersion, long pts)
    {
        var lineSizeOffset = IntPtr.Size * 8;
        var extendedDataOffset = lineSizeOffset + sizeof(int) * 8;
        var widthOffset = extendedDataOffset + IntPtr.Size;
        var formatOffset = widthOffset + sizeof(int) * 3;
        var ptsCursor = formatOffset + sizeof(int);
        if (utilMajorVersion <= 58)
        {
            ptsCursor += sizeof(int);
        }

        ptsCursor += sizeof(int) + sizeof(int) * 2;
        var ptsOffset = Align(ptsCursor, NativeInt64Alignment);
        Marshal.WriteInt64(frame, ptsOffset, pts);
    }

    private static int ReadPacketSize(IntPtr packet)
    {
        var ptsOffset = Align(IntPtr.Size, NativeInt64Alignment);
        var dataOffset = ptsOffset + sizeof(long) * 2;
        return Marshal.ReadInt32(packet, dataOffset + IntPtr.Size);
    }

    private static void SetPacketStreamIndex(IntPtr packet, int streamIndex)
    {
        var ptsOffset = Align(IntPtr.Size, NativeInt64Alignment);
        var dataOffset = ptsOffset + sizeof(long) * 2;
        Marshal.WriteInt32(packet, dataOffset + IntPtr.Size + sizeof(int), streamIndex);
    }

    private static int NativeInt64Alignment =>
        IntPtr.Size == 8 ||
        OperatingSystem.IsWindows() ||
        RuntimeInformation.ProcessArchitecture == Architecture.Arm
            ? 8
            : 4;

    private static int Align(int value, int alignment) =>
        (value + alignment - 1) & ~(alignment - 1);

    private static bool TryLoadFfmpegLibrary(string[] names, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        var searchDirs = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeCompat.RuntimeIdentifier, "native"),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\native\artifacts\runtimes\win-x64\native")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\native\artifacts\runtimes\win-x64\native"))
        };

        foreach (var name in names)
        {
            foreach (var dir in searchDirs)
            {
                var file = Path.Combine(dir, OperatingSystem.IsWindows() ? $"{name}.dll" : name);
                if (File.Exists(file) && NativeLibrary.TryLoad(file, out handle))
                {
                    return true;
                }
            }

            if (NativeLibrary.TryLoad(name, typeof(CaptureStreamRecorder).Assembly, null, out handle))
            {
                return true;
            }
        }

        return false;
    }

    private static NativeCaptureRecorderApi? LoadNativeApi()
    {
        try
        {
            if (!TryLoadFfmpegLibrary(
                    ["avutil-61", "avutil-60", "avutil-59", "avutil-58", "avutil", "libavutil.so.61", "libavutil.so.60", "libavutil.so.59", "libavutil.so.58", "libavutil.so"],
                    out var avUtil))
            {
                return null;
            }

            if (!TryLoadFfmpegLibrary(
                    ["avcodec-63", "avcodec-62", "avcodec-61", "avcodec-60", "avcodec", "libavcodec.so.63", "libavcodec.so.62", "libavcodec.so.61", "libavcodec.so.60", "libavcodec.so"],
                    out var avCodec))
            {
                return null;
            }

            if (!TryLoadFfmpegLibrary(
                    ["avformat-63", "avformat-62", "avformat-61", "avformat-60", "avformat", "libavformat.so.63", "libavformat.so.62", "libavformat.so.61", "libavformat.so.60", "libavformat.so"],
                    out var avFormat))
            {
                return null;
            }

            if (!TryLoadFfmpegLibrary(
                    ["swscale-10", "swscale-9", "swscale-8", "swscale-7", "swscale", "libswscale.so.10", "libswscale.so.9", "libswscale.so.8", "libswscale.so.7", "libswscale.so"],
                    out var swScale))
            {
                return null;
            }

            var avUtilVersion = Marshal.GetDelegateForFunctionPointer<AvVersion>(
                NativeLibrary.GetExport(avUtil, "avutil_version"));
            var utilMajor = (int)(avUtilVersion() >> 16);

            var getPixFmt = Marshal.GetDelegateForFunctionPointer<AvGetPixFmt>(
                NativeLibrary.GetExport(avUtil, "av_get_pix_fmt"));
            var bgraFmt = getPixFmt("bgra");
            if (bgraFmt < 0)
            {
                return null;
            }

            AvDictFree? dictFree = NativeLibrary.TryGetExport(avUtil, "av_dict_free", out var pDictFree)
                ? Marshal.GetDelegateForFunctionPointer<AvDictFree>(pDictFree) : null;

            return new NativeCaptureRecorderApi(
                utilMajor,
                bgraFmt,
                getPixFmt,
                Marshal.GetDelegateForFunctionPointer<AvCodecFindEncoderByName>(
                    NativeLibrary.GetExport(avCodec, "avcodec_find_encoder_by_name")),
                Marshal.GetDelegateForFunctionPointer<AvCodecAllocContext3>(
                    NativeLibrary.GetExport(avCodec, "avcodec_alloc_context3")),
                Marshal.GetDelegateForFunctionPointer<AvCodecOpen2>(
                    NativeLibrary.GetExport(avCodec, "avcodec_open2")),
                Marshal.GetDelegateForFunctionPointer<AvCodecSendFrame>(
                    NativeLibrary.GetExport(avCodec, "avcodec_send_frame")),
                Marshal.GetDelegateForFunctionPointer<AvCodecReceivePacket>(
                    NativeLibrary.GetExport(avCodec, "avcodec_receive_packet")),
                Marshal.GetDelegateForFunctionPointer<AvCodecFreeContext>(
                    NativeLibrary.GetExport(avCodec, "avcodec_free_context")),
                Marshal.GetDelegateForFunctionPointer<AvCodecParametersFromContext>(
                    NativeLibrary.GetExport(avCodec, "avcodec_parameters_from_context")),
                Marshal.GetDelegateForFunctionPointer<AvPacketAlloc>(
                    NativeLibrary.GetExport(avCodec, "av_packet_alloc")),
                Marshal.GetDelegateForFunctionPointer<AvPacketFree>(
                    NativeLibrary.GetExport(avCodec, "av_packet_free")),
                Marshal.GetDelegateForFunctionPointer<AvPacketUnref>(
                    NativeLibrary.GetExport(avCodec, "av_packet_unref")),
                Marshal.GetDelegateForFunctionPointer<AvPacketRescaleTs>(
                    NativeLibrary.GetExport(avCodec, "av_packet_rescale_ts")),
                Marshal.GetDelegateForFunctionPointer<AvFormatAllocOutputContext2>(
                    NativeLibrary.GetExport(avFormat, "avformat_alloc_output_context2")),
                Marshal.GetDelegateForFunctionPointer<AvFormatNewStream>(
                    NativeLibrary.GetExport(avFormat, "avformat_new_stream")),
                Marshal.GetDelegateForFunctionPointer<AvFormatWriteHeader>(
                    NativeLibrary.GetExport(avFormat, "avformat_write_header")),
                Marshal.GetDelegateForFunctionPointer<AvInterleavedWriteFrame>(
                    NativeLibrary.GetExport(avFormat, "av_interleaved_write_frame")),
                Marshal.GetDelegateForFunctionPointer<AvWriteTrailer>(
                    NativeLibrary.GetExport(avFormat, "av_write_trailer")),
                Marshal.GetDelegateForFunctionPointer<AvFormatFreeContext>(
                    NativeLibrary.GetExport(avFormat, "avformat_free_context")),
                Marshal.GetDelegateForFunctionPointer<AvIoOpen>(
                    NativeLibrary.GetExport(avFormat, "avio_open")),
                Marshal.GetDelegateForFunctionPointer<AvIoCloseP>(
                    NativeLibrary.GetExport(avFormat, "avio_closep")),
                Marshal.GetDelegateForFunctionPointer<AvFrameAlloc>(
                    NativeLibrary.GetExport(avUtil, "av_frame_alloc")),
                Marshal.GetDelegateForFunctionPointer<AvFrameFree>(
                    NativeLibrary.GetExport(avUtil, "av_frame_free")),
                Marshal.GetDelegateForFunctionPointer<AvFrameGetBuffer>(
                    NativeLibrary.GetExport(avUtil, "av_frame_get_buffer")),
                Marshal.GetDelegateForFunctionPointer<AvFrameMakeWritable>(
                    NativeLibrary.GetExport(avUtil, "av_frame_make_writable")),
                Marshal.GetDelegateForFunctionPointer<AvOptSet>(
                    NativeLibrary.GetExport(avUtil, "av_opt_set")),
                Marshal.GetDelegateForFunctionPointer<AvOptSetInt>(
                    NativeLibrary.GetExport(avUtil, "av_opt_set_int")),
                Marshal.GetDelegateForFunctionPointer<SwsGetCachedContext>(
                    NativeLibrary.GetExport(swScale, "sws_getCachedContext")),
                Marshal.GetDelegateForFunctionPointer<SwsScale>(
                    NativeLibrary.GetExport(swScale, "sws_scale")),
                Marshal.GetDelegateForFunctionPointer<SwsFreeContext>(
                    NativeLibrary.GetExport(swScale, "sws_freeContext")),
                dictFree);
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeRational(int numerator, int denominator)
    {
        public readonly int Numerator = numerator;
        public readonly int Denominator = denominator;
    }

    private sealed record NativeCaptureRecorderApi(
        int UtilMajorVersion,
        int PixelFormatBgra,
        AvGetPixFmt GetPixelFormat,
        AvCodecFindEncoderByName FindEncoderByName,
        AvCodecAllocContext3 AllocContext3,
        AvCodecOpen2 Open2,
        AvCodecSendFrame SendFrame,
        AvCodecReceivePacket ReceivePacket,
        AvCodecFreeContext FreeContext,
        AvCodecParametersFromContext ParametersFromContext,
        AvPacketAlloc PacketAlloc,
        AvPacketFree PacketFree,
        AvPacketUnref PacketUnref,
        AvPacketRescaleTs PacketRescaleTs,
        AvFormatAllocOutputContext2 FormatAllocOutputContext2,
        AvFormatNewStream FormatNewStream,
        AvFormatWriteHeader FormatWriteHeader,
        AvInterleavedWriteFrame InterleavedWriteFrame,
        AvWriteTrailer WriteTrailer,
        AvFormatFreeContext FormatFreeContext,
        AvIoOpen IoOpen,
        AvIoCloseP IoCloseP,
        AvFrameAlloc FrameAlloc,
        AvFrameFree FrameFree,
        AvFrameGetBuffer FrameGetBuffer,
        AvFrameMakeWritable FrameMakeWritable,
        AvOptSet OptSet,
        AvOptSetInt OptSetInt,
        SwsGetCachedContext SwsGetCachedContext,
        SwsScale SwsScale,
        SwsFreeContext SwsFreeContext,
        AvDictFree? DictFree);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint AvVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvGetPixFmt([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindEncoderByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecAllocContext3(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecOpen2(IntPtr ctx, IntPtr codec, IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecSendFrame(IntPtr ctx, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecReceivePacket(IntPtr ctx, IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFreeContext(ref IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecParametersFromContext(IntPtr par, IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvPacketAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketFree(ref IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketUnref(IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketRescaleTs(IntPtr pkt, NativeRational srcTb, NativeRational dstTb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatAllocOutputContext2(out IntPtr ctx, IntPtr oformat, [MarshalAs(UnmanagedType.LPUTF8Str)] string? formatName, [MarshalAs(UnmanagedType.LPUTF8Str)] string filename);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFormatNewStream(IntPtr ctx, IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatWriteHeader(IntPtr ctx, ref IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvInterleavedWriteFrame(IntPtr ctx, IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvWriteTrailer(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFormatFreeContext(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvIoOpen(out IntPtr pb, [MarshalAs(UnmanagedType.LPUTF8Str)] string url, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvIoCloseP(ref IntPtr pb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFrameAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameFree(ref IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFrameGetBuffer(IntPtr frame, int align);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFrameMakeWritable(IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSet(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSetInt(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, long val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr SwsGetCachedContext(IntPtr ctx, int srcW, int srcH, int srcFmt, int dstW, int dstH, int dstFmt, int flags, IntPtr srcFilter, IntPtr dstFilter, IntPtr param);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SwsScale(IntPtr ctx, IntPtr srcSlice, IntPtr srcStride, int srcSliceY, int srcSliceH, IntPtr dst, IntPtr dstStride);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SwsFreeContext(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvDictFree(ref IntPtr dict);
}
