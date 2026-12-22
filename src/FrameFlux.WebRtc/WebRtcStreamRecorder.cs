using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Zero-reencode packet-level WebRTC recorder.
/// Lazily loads FFmpeg <c>avformat</c> only when recording is started, buffers compressed RTP
/// video frames (H.264/H.265/VP8/VP9/AV1) and optional audio packets onto a bounded background
/// writer queue, waits for the first keyframe, and muxes directly to MKV/MP4/TS.
/// </summary>
internal sealed class WebRtcStreamRecorder : IDisposable
{
    private const int AvIoFlagWrite = 2;
    private const int AvPktFlagKey = 1;
    private const int MaxQueuedItems = 256;

    private static readonly Lazy<NativeMuxApi?> MuxApi = new(LoadNativeMuxApi);

    private readonly NativeMuxApi _api;
    private readonly MediaRecordingOptions _options;
    private readonly string _outputPath;
    private readonly Func<(int Width, int Height)> _getDimensions;
    private readonly BlockingCollection<QueuedItem> _queue = new(MaxQueuedItems);
    private readonly object _enqueueSync = new();
    private readonly Stopwatch _elapsed = new();

    private IntPtr _outputContext;
    private IntPtr _packet;
    private NativeRational _outVideoTimeBase;
    private NativeRational _outAudioTimeBase;
    private bool _containerOpened;
    private bool _hasAudioStream;
    private AudioCodecsEnum? _recordedAudioCodec;
    private int _audioClockRate = 48000;
    private Thread? _writerThread;

    private bool _hasVideoTimestampBase;
    private uint _lastRawVideoTimestamp;
    private long _unwrappedVideoPts;
    private long _lastWrittenVideoPts = -1;
    private long _audioPtsCounter;

    private long _videoFramesWritten;
    private long _audioPacketsWritten;
    private long _bytesWritten;
    private long _lastRecordedDurationTicks;
    private volatile bool _accepting = true;
    private volatile bool _limitReached;
    private int _disposed;

    private readonly record struct QueuedItem(
        bool IsVideo,
        uint RtpTimestamp,
        byte[] Payload,
        VideoCodecsEnum VideoCodec,
        AudioCodecsEnum AudioCodec,
        int AudioClockRate,
        int AudioChannels);

    internal static bool IsSupported => MuxApi.Value is not null;

    internal WebRtcStreamRecorder(
        MediaRecordingOptions options,
        Func<(int Width, int Height)> getDimensions)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _getDimensions = getDimensions ?? throw new ArgumentNullException(nameof(getDimensions));

        _api = MuxApi.Value ?? throw new NotSupportedException(
            "WebRTC recording requires loadable native FFmpeg libraries (avformat, avcodec, avutil).");

        _outputPath = Path.GetFullPath(options.OutputPath);
        var directory = Path.GetDirectoryName(_outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _packet = _api.PacketAlloc();
        if (_packet == IntPtr.Zero)
        {
            throw new OutOfMemoryException("Unable to allocate native AVPacket for WebRTC recording.");
        }

        _elapsed.Start();
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "FrameFlux.WebRtc.Recorder",
            Priority = ThreadPriority.BelowNormal
        };
        _writerThread.Start();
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
            AudioPacketsWritten: Interlocked.Read(ref _audioPacketsWritten));
    }

    internal void TryEnqueueVideoFrame(uint rtpTimestamp, byte[] payload, VideoFormat format)
    {
        if (!_accepting || _limitReached || payload.Length == 0)
        {
            return;
        }

        lock (_enqueueSync)
        {
            if (!_accepting || _limitReached || _queue.IsAddingCompleted)
            {
                return;
            }

            var copy = RuntimeCompat.AllocateBytes(payload.Length);
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            _ = _queue.TryAdd(new QueuedItem(
                IsVideo: true,
                RtpTimestamp: rtpTimestamp,
                Payload: copy,
                VideoCodec: format.Codec,
                AudioCodec: default,
                AudioClockRate: 0,
                AudioChannels: 0));
        }
    }

    internal void TryEnqueueAudioFrame(EncodedAudioFrame frame)
    {
        if (!_accepting || _limitReached || !_options.IncludeAudio)
        {
            return;
        }

        var encoded = frame.EncodedAudio;
        if (encoded is null || encoded.Length == 0)
        {
            return;
        }

        var format = frame.AudioFormat;
        if (format.Codec is not (AudioCodecsEnum.OPUS or AudioCodecsEnum.PCMA or AudioCodecsEnum.PCMU))
        {
            return;
        }

        lock (_enqueueSync)
        {
            if (!_accepting || _limitReached || _queue.IsAddingCompleted)
            {
                return;
            }

            var copy = RuntimeCompat.AllocateBytes(encoded.Length);
            Buffer.BlockCopy(encoded, 0, copy, 0, encoded.Length);
            var clockRate = format.ClockRate > 0
                ? format.ClockRate
                : (format.Codec == AudioCodecsEnum.OPUS ? 48000 : 8000);
            var channels = format.ChannelCount > 0
                ? format.ChannelCount
                : (format.Codec == AudioCodecsEnum.OPUS ? 2 : 1);
            _ = _queue.TryAdd(new QueuedItem(
                IsVideo: false,
                RtpTimestamp: 0,
                Payload: copy,
                VideoCodec: default,
                AudioCodec: format.Codec,
                AudioClockRate: clockRate,
                AudioChannels: channels));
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

        var thread = _writerThread;
        _writerThread = null;
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(10));
        }

        CloseOutput();
        if (_packet != IntPtr.Zero)
        {
            var pkt = _packet;
            _packet = IntPtr.Zero;
            _api.PacketFree(ref pkt);
        }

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
            AudioPacketsWritten: Interlocked.Read(ref _audioPacketsWritten));
    }

    private void WriterLoop()
    {
        AudioCodecsEnum? pendingAudioCodec = null;
        var pendingAudioClock = 48000;
        var pendingAudioChannels = 2;

        foreach (var item in _queue.GetConsumingEnumerable())
        {
            if (_limitReached)
            {
                continue;
            }

            try
            {
                if (!item.IsVideo)
                {
                    if (!_containerOpened)
                    {
                        pendingAudioCodec ??= item.AudioCodec;
                        pendingAudioClock = item.AudioClockRate;
                        pendingAudioChannels = item.AudioChannels;
                        continue;
                    }

                    if (_hasAudioStream && _recordedAudioCodec == item.AudioCodec)
                    {
                        WriteAudioPacket(item);
                    }

                    continue;
                }

                var isKey = WebRtcMediaPlayer.IsKeyFrame(item.Payload, item.VideoCodec);
                if (!_containerOpened)
                {
                    if (!isKey)
                    {
                        continue;
                    }

                    var (width, height) = _getDimensions();
                    if (width <= 0 || height <= 0)
                    {
                        width = 1280;
                        height = 720;
                    }

                    var extraData = ExtractParameterSets(item.Payload, item.VideoCodec);
                    var includeAudio = _options.IncludeAudio && pendingAudioCodec is not null;
                    if (!TryOpenContainer(
                            item.VideoCodec,
                            width,
                            height,
                            extraData,
                            includeAudio ? pendingAudioCodec : null,
                            pendingAudioClock,
                            pendingAudioChannels))
                    {
                        if (!includeAudio ||
                            !TryOpenContainer(item.VideoCodec, width, height, extraData, null, 0, 0))
                        {
                            _limitReached = true;
                            _accepting = false;
                            continue;
                        }
                    }

                    _containerOpened = true;
                }

                WriteVideoPacket(item, isKey);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("FrameFlux WebRTC recorder failed writing packet: {0}", ex.Message);
            }
        }
    }

    private unsafe void WriteVideoPacket(QueuedItem item, bool isKey)
    {
        if (!_hasVideoTimestampBase)
        {
            _hasVideoTimestampBase = true;
            _lastRawVideoTimestamp = item.RtpTimestamp;
            _unwrappedVideoPts = 0;
        }
        else
        {
            var delta = unchecked((int)(item.RtpTimestamp - _lastRawVideoTimestamp));
            if (delta < 0 || delta > 90000 * 10)
            {
                delta = 3000; // Fallback ~30fps step on timestamp discontinuity
            }

            _unwrappedVideoPts += delta;
            _lastRawVideoTimestamp = item.RtpTimestamp;
        }

        var pts = _unwrappedVideoPts;
        if (pts <= _lastWrittenVideoPts)
        {
            pts = _lastWrittenVideoPts + 1;
        }

        _lastWrittenVideoPts = pts;

        var payload = item.Payload;
        if (_api.PacketNewPacket(_packet, payload.Length) < 0)
        {
            return;
        }

        try
        {
            var dataPtr = ReadPacketDataPointer(_packet);
            if (dataPtr == IntPtr.Zero)
            {
                return;
            }

            Marshal.Copy(payload, 0, dataPtr, payload.Length);
            WritePacketHeaderFields(_packet, pts, pts, streamIndex: 0, flags: isKey ? AvPktFlagKey : 0);
            _api.PacketRescaleTs(_packet, new NativeRational(1, 90000), _outVideoTimeBase);

            if (_api.InterleavedWriteFrame(_outputContext, _packet) >= 0)
            {
                Interlocked.Increment(ref _videoFramesWritten);
                var totalBytes = Interlocked.Add(ref _bytesWritten, payload.Length);
                var seconds = pts / 90000d;
                if (seconds > 0)
                {
                    Interlocked.Exchange(ref _lastRecordedDurationTicks, TimeSpan.FromSeconds(seconds).Ticks);
                }

                CheckLimits(seconds, totalBytes);
            }
        }
        finally
        {
            _api.PacketUnref(_packet);
        }
    }

    private void WriteAudioPacket(QueuedItem item)
    {
        var payload = item.Payload;
        if (_api.PacketNewPacket(_packet, payload.Length) < 0)
        {
            return;
        }

        try
        {
            var dataPtr = ReadPacketDataPointer(_packet);
            if (dataPtr == IntPtr.Zero)
            {
                return;
            }

            Marshal.Copy(payload, 0, dataPtr, payload.Length);
            var samplesPerPacket = item.AudioCodec == AudioCodecsEnum.OPUS
                ? 960
                : Math.Max(1, payload.Length);
            var pts = _audioPtsCounter;
            _audioPtsCounter += samplesPerPacket;

            WritePacketHeaderFields(_packet, pts, pts, streamIndex: 1, flags: AvPktFlagKey);
            _api.PacketRescaleTs(_packet, new NativeRational(1, _audioClockRate), _outAudioTimeBase);

            if (_api.InterleavedWriteFrame(_outputContext, _packet) >= 0)
            {
                Interlocked.Increment(ref _audioPacketsWritten);
                var totalBytes = Interlocked.Add(ref _bytesWritten, payload.Length);
                CheckLimits(_elapsed.Elapsed.TotalSeconds, totalBytes);
            }
        }
        finally
        {
            _api.PacketUnref(_packet);
        }
    }

    private bool TryOpenContainer(
        VideoCodecsEnum videoCodec,
        int width,
        int height,
        byte[]? videoExtraData,
        AudioCodecsEnum? audioCodec,
        int audioClockRate,
        int audioChannels)
    {
        var codecName = videoCodec switch
        {
            VideoCodecsEnum.H264 => "h264",
            VideoCodecsEnum.H265 => "hevc",
            VideoCodecsEnum.VP8 => "vp8",
            VideoCodecsEnum.VP9 => "vp9",
            VideoCodecsEnum.AV1 => "av1",
            VideoCodecsEnum.JPEG => "mjpeg",
            _ => null
        };
        if (codecName is null)
        {
            return false;
        }

        IntPtr ctx = IntPtr.Zero;
        IntPtr ioContext = IntPtr.Zero;
        IntPtr optionsDict = IntPtr.Zero;
        IntPtr tempVideoCtx = IntPtr.Zero;
        IntPtr tempAudioCtx = IntPtr.Zero;

        try
        {
            var allocRes = _api.FormatAllocOutputContext2(
                out ctx,
                IntPtr.Zero,
                string.IsNullOrWhiteSpace(_options.ContainerFormat) ? null : _options.ContainerFormat,
                _outputPath);
            if (allocRes < 0 || ctx == IntPtr.Zero)
            {
                return false;
            }

            var vCodec = _api.FindDecoderByName(codecName);
            if (vCodec == IntPtr.Zero)
            {
                return false;
            }

            tempVideoCtx = _api.AllocContext3(vCodec);
            if (tempVideoCtx == IntPtr.Zero)
            {
                return false;
            }

            _api.OptSet?.Invoke(tempVideoCtx, "video_size", $"{width}x{height}", 0);

            var outVideoStream = _api.FormatNewStream(ctx, IntPtr.Zero);
            if (outVideoStream == IntPtr.Zero)
            {
                return false;
            }

            var outVideoPar = GetStreamCodecParameters(outVideoStream);
            if (_api.ParametersFromContext(outVideoPar, tempVideoCtx) < 0)
            {
                return false;
            }

            Marshal.WriteInt32(outVideoPar, sizeof(int) * 2, 0); // Clear codec_tag
            if (videoExtraData is { Length: > 0 } && _api.AvMalloc is not null)
            {
                var extraPtr = _api.AvMalloc((nuint)(videoExtraData.Length + 64));
                if (extraPtr != IntPtr.Zero)
                {
                    Marshal.Copy(videoExtraData, 0, extraPtr, videoExtraData.Length);
                    var extraOffset = Align(12, IntPtr.Size);
                    Marshal.WriteIntPtr(outVideoPar, extraOffset, extraPtr);
                    Marshal.WriteInt32(outVideoPar, extraOffset + IntPtr.Size, videoExtraData.Length);
                }
            }

            SetStreamTimeBase(outVideoStream, 1, 90000);

            IntPtr outAudioStream = IntPtr.Zero;
            if (audioCodec is { } ac)
            {
                var audioName = ac switch
                {
                    AudioCodecsEnum.OPUS => "opus",
                    AudioCodecsEnum.PCMA => "pcm_alaw",
                    AudioCodecsEnum.PCMU => "pcm_mulaw",
                    _ => null
                };
                if (audioName is not null)
                {
                    var aCodec = _api.FindDecoderByName(audioName);
                    if (aCodec != IntPtr.Zero)
                    {
                        tempAudioCtx = _api.AllocContext3(aCodec);
                        if (tempAudioCtx != IntPtr.Zero)
                        {
                            var rate = audioClockRate > 0 ? audioClockRate : (ac == AudioCodecsEnum.OPUS ? 48000 : 8000);
                            var ch = audioChannels > 0 ? audioChannels : (ac == AudioCodecsEnum.OPUS ? 2 : 1);
                            _api.OptSetInt?.Invoke(tempAudioCtx, "ar", rate, 0);
                            _api.OptSet?.Invoke(tempAudioCtx, "ch_layout", ch == 1 ? "mono" : "stereo", 0);

                            outAudioStream = _api.FormatNewStream(ctx, IntPtr.Zero);
                            if (outAudioStream != IntPtr.Zero)
                            {
                                var outAudioPar = GetStreamCodecParameters(outAudioStream);
                                if (_api.ParametersFromContext(outAudioPar, tempAudioCtx) >= 0)
                                {
                                    Marshal.WriteInt32(outAudioPar, sizeof(int) * 2, 0);
                                    SetStreamTimeBase(outAudioStream, 1, rate);
                                    _audioClockRate = rate;
                                }
                                else
                                {
                                    outAudioStream = IntPtr.Zero;
                                }
                            }
                        }
                    }
                }
            }

            if (_api.IoOpen(out ioContext, _outputPath, AvIoFlagWrite) < 0 || ioContext == IntPtr.Zero)
            {
                return false;
            }

            Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, ioContext);

            if (_api.FormatWriteHeader(ctx, ref optionsDict) < 0)
            {
                return false;
            }

            _outVideoTimeBase = GetStreamTimeBase(outVideoStream);
            _hasAudioStream = outAudioStream != IntPtr.Zero;
            if (_hasAudioStream)
            {
                _outAudioTimeBase = GetStreamTimeBase(outAudioStream);
                _recordedAudioCodec = audioCodec;
            }

            _outputContext = ctx;
            ctx = IntPtr.Zero;
            ioContext = IntPtr.Zero;
            return true;
        }
        finally
        {
            if (optionsDict != IntPtr.Zero)
            {
                _api.DictFree?.Invoke(ref optionsDict);
            }

            if (tempVideoCtx != IntPtr.Zero)
            {
                _api.FreeContext(ref tempVideoCtx);
            }

            if (tempAudioCtx != IntPtr.Zero)
            {
                _api.FreeContext(ref tempAudioCtx);
            }

            if (ctx != IntPtr.Zero)
            {
                var pb = Marshal.ReadIntPtr(ctx, IntPtr.Size * 4);
                if (pb != IntPtr.Zero)
                {
                    _api.IoCloseP(ref pb);
                    Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, IntPtr.Zero);
                }

                _api.FormatFreeContext(ctx);
            }
            else if (ioContext != IntPtr.Zero)
            {
                _api.IoCloseP(ref ioContext);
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

    private void CloseOutput()
    {
        var ctx = Interlocked.Exchange(ref _outputContext, IntPtr.Zero);
        if (ctx == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (_containerOpened)
            {
                _ = _api.WriteTrailer(ctx);
            }
        }
        catch
        {
        }
        finally
        {
            var pb = Marshal.ReadIntPtr(ctx, IntPtr.Size * 4);
            if (pb != IntPtr.Zero)
            {
                _api.IoCloseP(ref pb);
                Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, IntPtr.Zero);
            }

            _api.FormatFreeContext(ctx);
        }
    }

    private static byte[]? ExtractParameterSets(byte[] payload, VideoCodecsEnum codec)
    {
        if (codec is not (VideoCodecsEnum.H264 or VideoCodecsEnum.H265) || payload.Length < 4)
        {
            return null;
        }

        using var ms = new MemoryStream();
        var i = 0;
        while (i + 3 < payload.Length)
        {
            var startCodeLen = 0;
            if (payload[i] == 0 && payload[i + 1] == 0 && payload[i + 2] == 1)
            {
                startCodeLen = 3;
            }
            else if (i + 4 < payload.Length &&
                     payload[i] == 0 && payload[i + 1] == 0 && payload[i + 2] == 0 && payload[i + 3] == 1)
            {
                startCodeLen = 4;
            }
            else
            {
                i++;
                continue;
            }

            var nalStart = i + startCodeLen;
            var next = nalStart;
            while (next + 3 < payload.Length)
            {
                if (payload[next] == 0 && payload[next + 1] == 0 &&
                    (payload[next + 2] == 1 || (next + 3 < payload.Length && payload[next + 2] == 0 && payload[next + 3] == 1)))
                {
                    break;
                }

                next++;
            }

            if (next + 3 >= payload.Length)
            {
                next = payload.Length;
            }

            if (nalStart < next)
            {
                var header = payload[nalStart];
                var isParamSet = codec == VideoCodecsEnum.H264
                    ? (header & 0x1F) is 7 or 8
                    : ((header >> 1) & 0x3F) is 32 or 33 or 34;
                if (isParamSet)
                {
                    ms.Write(payload, i, next - i);
                }
            }

            i = next;
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static IntPtr GetStreamCodecParameters(IntPtr stream)
    {
        var codecParOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        return Marshal.ReadIntPtr(stream, codecParOffset);
    }

    private static NativeRational GetStreamTimeBase(IntPtr stream)
    {
        var codecParOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        var tbOffset = codecParOffset + IntPtr.Size * 2;
        return new NativeRational(
            Marshal.ReadInt32(stream, tbOffset),
            Math.Max(1, Marshal.ReadInt32(stream, tbOffset + sizeof(int))));
    }

    private static void SetStreamTimeBase(IntPtr stream, int num, int den)
    {
        var codecParOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        var tbOffset = codecParOffset + IntPtr.Size * 2;
        Marshal.WriteInt32(stream, tbOffset, num);
        Marshal.WriteInt32(stream, tbOffset + sizeof(int), den);
    }

    private static IntPtr ReadPacketDataPointer(IntPtr packet)
    {
        var ptsOffset = Align(IntPtr.Size, NativeInt64Alignment);
        var dataOffset = ptsOffset + sizeof(long) * 2;
        return Marshal.ReadIntPtr(packet, dataOffset);
    }

    private static void WritePacketHeaderFields(IntPtr packet, long pts, long dts, int streamIndex, int flags)
    {
        var ptsOffset = Align(IntPtr.Size, NativeInt64Alignment);
        var dataOffset = ptsOffset + sizeof(long) * 2;
        var sizeOffset = dataOffset + IntPtr.Size;
        var sideDataOffset = Align(sizeOffset + sizeof(int) * 3, IntPtr.Size);
        var sideDataElemsOffset = sideDataOffset + IntPtr.Size;
        var durationOffset = Align(sideDataElemsOffset + sizeof(int), NativeInt64Alignment);

        Marshal.WriteInt64(packet, ptsOffset, pts);
        Marshal.WriteInt64(packet, ptsOffset + sizeof(long), dts);
        Marshal.WriteInt32(packet, sizeOffset + sizeof(int), streamIndex);
        Marshal.WriteInt32(packet, sizeOffset + sizeof(int) * 2, flags);
        Marshal.WriteInt64(packet, durationOffset + sizeof(long), -1);
    }

    private static int NativeInt64Alignment =>
        IntPtr.Size == 8 ||
        OperatingSystem.IsWindows() ||
        RuntimeInformation.ProcessArchitecture == Architecture.Arm
            ? 8
            : 4;

    private static int Align(int value, int alignment) =>
        (value + alignment - 1) & ~(alignment - 1);

    private static NativeMuxApi? LoadNativeMuxApi()
    {
        if (!FfmpegWebRtcVideoDecoder.TryLoadNativeFormatLibrary(out var avFormat))
        {
            return null;
        }

        var avCodec = FfmpegWebRtcVideoDecoder.NativeAvCodecHandle;
        var avUtil = FfmpegWebRtcVideoDecoder.NativeAvUtilHandle;
        if (avCodec == IntPtr.Zero || avUtil == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            AvOptSet? optSet = NativeLibrary.TryGetExport(avUtil, "av_opt_set", out var pOptSet)
                ? Marshal.GetDelegateForFunctionPointer<AvOptSet>(pOptSet) : null;
            AvOptSetInt? optSetInt = NativeLibrary.TryGetExport(avUtil, "av_opt_set_int", out var pOptSetInt)
                ? Marshal.GetDelegateForFunctionPointer<AvOptSetInt>(pOptSetInt) : null;
            AvMalloc? avMalloc = NativeLibrary.TryGetExport(avUtil, "av_mallocz", out var pMalloc)
                ? Marshal.GetDelegateForFunctionPointer<AvMalloc>(pMalloc) : null;
            AvDictFree? dictFree = NativeLibrary.TryGetExport(avUtil, "av_dict_free", out var pDictFree)
                ? Marshal.GetDelegateForFunctionPointer<AvDictFree>(pDictFree) : null;

            return new NativeMuxApi(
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
                Marshal.GetDelegateForFunctionPointer<AvCodecFindDecoderByName>(
                    NativeLibrary.GetExport(avCodec, "avcodec_find_decoder_by_name")),
                Marshal.GetDelegateForFunctionPointer<AvCodecAllocContext3>(
                    NativeLibrary.GetExport(avCodec, "avcodec_alloc_context3")),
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
                Marshal.GetDelegateForFunctionPointer<AvNewPacket>(
                    NativeLibrary.GetExport(avCodec, "av_new_packet")),
                Marshal.GetDelegateForFunctionPointer<AvPacketRescaleTs>(
                    NativeLibrary.GetExport(avCodec, "av_packet_rescale_ts")),
                optSet,
                optSetInt,
                avMalloc,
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

    private sealed record NativeMuxApi(
        AvFormatAllocOutputContext2 FormatAllocOutputContext2,
        AvFormatNewStream FormatNewStream,
        AvFormatWriteHeader FormatWriteHeader,
        AvInterleavedWriteFrame InterleavedWriteFrame,
        AvWriteTrailer WriteTrailer,
        AvFormatFreeContext FormatFreeContext,
        AvIoOpen IoOpen,
        AvIoCloseP IoCloseP,
        AvCodecFindDecoderByName FindDecoderByName,
        AvCodecAllocContext3 AllocContext3,
        AvCodecFreeContext FreeContext,
        AvCodecParametersFromContext ParametersFromContext,
        AvPacketAlloc PacketAlloc,
        AvPacketFree PacketFree,
        AvPacketUnref PacketUnref,
        AvNewPacket PacketNewPacket,
        AvPacketRescaleTs PacketRescaleTs,
        AvOptSet? OptSet,
        AvOptSetInt? OptSetInt,
        AvMalloc? AvMalloc,
        AvDictFree? DictFree);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatAllocOutputContext2(out IntPtr ctx, IntPtr oformat, [MarshalAs(UnmanagedType.LPUTF8Str)] string? formatName, [MarshalAs(UnmanagedType.LPUTF8Str)] string filename);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFormatNewStream(IntPtr ctx, IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatWriteHeader(IntPtr ctx, ref IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvInterleavedWriteFrame(IntPtr ctx, IntPtr packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvWriteTrailer(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFormatFreeContext(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvIoOpen(out IntPtr pb, [MarshalAs(UnmanagedType.LPUTF8Str)] string url, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvIoCloseP(ref IntPtr pb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindDecoderByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecAllocContext3(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFreeContext(ref IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecParametersFromContext(IntPtr par, IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvPacketAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketFree(ref IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketUnref(IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvNewPacket(IntPtr pkt, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketRescaleTs(IntPtr pkt, NativeRational srcTb, NativeRational dstTb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSet(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSetInt(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, long val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvMalloc(nuint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvDictFree(ref IntPtr dict);
}
