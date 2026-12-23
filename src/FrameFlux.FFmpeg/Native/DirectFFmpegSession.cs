using System.Globalization;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace FrameFlux.FFmpeg;

internal sealed class DirectFfmpegSession(FFmpegApi api, bool packetReader) : IDisposable
{
    private const int MediaTypeVideo = 0;
    private const int MediaTypeAudio = 1;
    private const int ErrorAgain = -11;
    private const int ErrorEof = -541478725;
    private const int ErrorExit = -1414092869;
    private const int ErrorNoMemory = -12;
    private const int ErrorInvalidData = -1094995529;
    private const int HardwareExportRetryFrameInterval = 30;
    private static readonly InterruptCallbackDelegate InterruptCallback = HandleInterrupt;

    private readonly FFmpegApi _api = api;
    private readonly bool _packetReader = packetReader;
    private Action<IntPtr, FrameLayout>? _enqueueFilteredAudioFrame;
    private GCHandle _interruptHandle;
    private IntPtr _formatContext;
    private IntPtr _codecContext;
    private IntPtr _packet;
    private IntPtr _decodeFrame;
    private IntPtr _scaleContext;
    private IntPtr _stream;
    private IntPtr _codecParameters;
    private IntPtr _videoDecoder;
    private IHardwareDecoderContext? _hardwareDecoder;
    private int _videoStreamIndex = -1;
    private bool _shareHardwareDevice = true;
    private int _extraHardwareFrames = 3;
    private MediaHardwareMemoryProfile _hardwareMemoryProfile = MediaHardwareMemoryProfile.Balanced;
    private bool _adaptiveDpbDisabled;
    private readonly BoundedAudioFrameQueue _audioFrames = new();
    private IntPtr _audioCodecContext;
    private IntPtr _audioDecodeFrame;
    private IntPtr _audioStream;
    private int _audioStreamIndex = -1;
    private int _videoTimeBaseNumerator;
    private int _videoTimeBaseDenominator = 1;
    private int _audioTimeBaseNumerator;
    private int _audioTimeBaseDenominator = 1;
    private FFmpegAudioResampler? _audioResampler;
    private FFmpegAudioTempoFilter? _audioTempoFilter;
    private double _audioPlaybackRate = 1d;
    private double? _nextAudioPresentationSeconds;
    private NetworkPacketPrefetchBuffer? _hlsPacketBuffer;
    private readonly object _recordingSync = new();
    private DirectFfmpegStreamRecorder? _recorder;
    private bool _cancelled;
    private bool _disposed;
    private bool _preserveHardwareFrames;
    private bool _hardwareFrameOutputRequested;
    private int _hardwareExportRetryCountdown;

    internal string Error { get; private set; } = "Unknown FFmpeg error.";
    internal string VideoDecoderDiagnostics { get; private set; } = "Disabled";
    internal bool IsHardwareVideoDecodingActive => _hardwareDecoder is not null;
    internal long LastHardwareTransferTicks => _hardwareDecoder?.LastTransferTicks ?? 0;
    internal bool HasAudio => _audioCodecContext != IntPtr.Zero;
    internal Action<bool>? BufferingChanged { get; set; }
    internal bool IsRecording => Volatile.Read(ref _recorder)?.IsActive == true;
    internal MediaRecordingStatistics RecordingStatistics =>
        Volatile.Read(ref _recorder)?.GetStatistics() ?? MediaRecordingStatistics.Empty;

    internal void StartRecording(MediaRecordingOptions options)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        options.Validate();
        lock (_recordingSync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_recorder is { IsActive: true })
            {
                throw new InvalidOperationException("Recording is already active for this session.");
            }

            if (_recorder is { } stale)
            {
                _recorder = null;
                stale.Dispose();
            }

            var audioParams = _audioStream != IntPtr.Zero
                ? FFmpegAbi.GetCodecParameters(_audioStream)
                : IntPtr.Zero;
            var recorder = new DirectFfmpegStreamRecorder(
                _api,
                options,
                _codecParameters,
                new NativeRational(_videoTimeBaseNumerator, _videoTimeBaseDenominator),
                audioParams,
                new NativeRational(_audioTimeBaseNumerator, _audioTimeBaseDenominator));
            Volatile.Write(ref _recorder, recorder);
        }
    }

    internal MediaRecordingStatistics StopRecording()
    {
        DirectFfmpegStreamRecorder? recorder;
        lock (_recordingSync)
        {
            recorder = Interlocked.Exchange(ref _recorder, null);
        }

        return recorder is null
            ? MediaRecordingStatistics.Empty
            : recorder.Stop();
    }

    internal int Open(in NativeFfmpegOptions options)
    {
        if (options.Url == IntPtr.Zero)
        {
            Error = "The media URL is empty.";
            return -1;
        }

        VideoDecoderDiagnostics = options.UseHardwareAcceleration != 0
            ? $"{HardwareDecoderContextFactory.PlatformBackendName} requested"
            : "Disabled";
        _hardwareFrameOutputRequested = options.PreserveHardwareFrames != 0;
        _preserveHardwareFrames = _hardwareFrameOutputRequested;
        _formatContext = _api.AvFormatAllocContext();
        if (_formatContext == IntPtr.Zero)
        {
            return Fail(ErrorNoMemory, "avformat_alloc_context");
        }
        if (!TryInstallInterruptCallback())
        {
            return -1;
        }

        IntPtr dictionary = IntPtr.Zero;
        try
        {
            var url = Marshal.PtrToStringUTF8(options.Url);
            var hasUri = Uri.TryCreate(url, UriKind.Absolute, out var uri);
            var isHls = hasUri && uri is not null && FfmpegSource.IsHls(uri);
            var isHttpMedia = hasUri && uri is not null && FfmpegSource.IsHttpMedia(uri);
            var androidCaBundlePath = AndroidTlsTrustStore.EnsureConfigured();
            if (hasUri && uri is not null &&
                uri.Scheme is "rtsp" or "rtsps")
            {
                var transport = Marshal.PtrToStringUTF8(options.Transport) ?? "tcp";
                SetDictionary(ref dictionary, "rtsp_transport", transport);
                if (!string.IsNullOrWhiteSpace(androidCaBundlePath) &&
                    (uri.Scheme is "rtsps" ||
                     string.Equals(transport, "https", StringComparison.OrdinalIgnoreCase)))
                {
                    SetDictionary(ref dictionary, "ca_file", androidCaBundlePath);
                }
            }
            if (hasUri && uri is not null &&
                uri.Scheme is "http" or "https")
            {
                SetDictionary(ref dictionary, "buffer_size", "4194304");
                SetDictionary(ref dictionary, "reconnect", "1");
                SetDictionary(ref dictionary, "reconnect_streamed", "1");
                SetDictionary(ref dictionary, "reconnect_delay_max", "5");
                if (!string.IsNullOrWhiteSpace(androidCaBundlePath) &&
                    uri.Scheme is "https")
                {
                    SetDictionary(ref dictionary, "ca_file", androidCaBundlePath);
                }
            }
            SetTimeout(ref dictionary, "timeout", options.OpenTimeoutMilliseconds);
            SetTimeout(ref dictionary, "rw_timeout", options.ReadTimeoutMilliseconds);
            foreach (var option in FFmpegInputOptionPolicy.GetLowLatencyOptions(
                options.LowLatency != 0,
                isHls,
                isHttpMedia))
            {
                SetDictionary(ref dictionary, option.Key, option.Value);
            }

            var result = _api.AvFormatOpenInput(
                ref _formatContext,
                options.Url,
                IntPtr.Zero,
                ref dictionary);
            if (result < 0)
            {
                return Fail(result, "avformat_open_input");
            }

            result = _api.AvFormatFindStreamInfo(_formatContext, IntPtr.Zero);
            if (result < 0)
            {
                return Fail(result, "avformat_find_stream_info");
            }

            result = _api.AvFindBestStream(
                _formatContext,
                MediaTypeVideo,
                -1,
                -1,
                out var decoder,
                0);
            if (result < 0)
            {
                return Fail(result, "av_find_best_stream");
            }

            // Prefer a playable motion-video track if FFmpeg selected cover art.
            var selectedStream = FFmpegAbi.GetStream(_formatContext, result);
            var selectedParameters = FFmpegAbi.GetCodecParameters(selectedStream);
            if (selectedParameters != IntPtr.Zero &&
                Marshal.PtrToStringUTF8(_api.AvCodecGetName(
                    Marshal.ReadInt32(selectedParameters, sizeof(int)))) is not ("h264" or "hevc"))
            {
                for (var index = 0; index < 64; index++)
                {
                    var candidateStream = FFmpegAbi.GetStream(_formatContext, index);
                    if (candidateStream == IntPtr.Zero) break;
                    var candidateParameters = FFmpegAbi.GetCodecParameters(candidateStream);
                    if (candidateParameters == IntPtr.Zero ||
                        Marshal.PtrToStringUTF8(_api.AvCodecGetName(
                            Marshal.ReadInt32(candidateParameters, sizeof(int)))) is not ("h264" or "hevc"))
                    {
                        continue;
                    }

                    var candidateDecoder = _api.AvCodecFindDecoder(
                        Marshal.ReadInt32(candidateParameters, sizeof(int)));
                    if (candidateDecoder == IntPtr.Zero && !_packetReader) continue;
                    result = index;
                    decoder = candidateDecoder;
                    break;
                }
            }

            _videoStreamIndex = result;
            _stream = FFmpegAbi.GetStream(_formatContext, _videoStreamIndex);
            _codecParameters = FFmpegAbi.GetCodecParameters(_stream);
            if (_stream == IntPtr.Zero || _codecParameters == IntPtr.Zero)
            {
                return Fail(-1, "read video stream");
            }

            _packet = _api.AvPacketAlloc();
            if (_packet == IntPtr.Zero)
            {
                return Fail(ErrorNoMemory, "av_packet_alloc");
            }

            (_videoTimeBaseNumerator, _videoTimeBaseDenominator) = FFmpegAbi.GetTimeBase(_stream);
            if (options.EnableAudio != 0)
            {
                TryOpenAudioDecoder();
            }

            if (_packetReader)
            {
                return 0;
            }

            result = OpenVideoDecoder(decoder, options);
            if (result >= 0 &&
                FFmpegInputOptionPolicy.ShouldPrefetchPackets(isHls, isHttpMedia, _packetReader))
            {
                _hlsPacketBuffer = new NetworkPacketPrefetchBuffer(
                    _api,
                    _formatContext,
                    _packet,
                    _videoStreamIndex,
                    _videoTimeBaseNumerator,
                    _videoTimeBaseDenominator,
                    bufferBeforePlayback: isHttpMedia,
                    options.InitialBufferDurationMilliseconds,
                    options.RebufferDurationMilliseconds,
                    isBuffering => BufferingChanged?.Invoke(isBuffering));
            }
            return result;
        }
        finally
        {
            _api.AvDictFree(ref dictionary);
        }
    }

    internal NativeStreamInfo GetStreamInfo() =>
        FFmpegAbi.ReadStreamInfo(
            _formatContext,
            _stream,
            _codecParameters,
            _api.CodecMajorVersion,
            _api.FormatMajorVersion);

    internal MediaStreamInfo GetMediaStreamInfo()
    {
        if (_stream == IntPtr.Zero || _codecParameters == IntPtr.Zero)
        {
            return MediaStreamInfo.Empty;
        }

        var nativeInfo = GetStreamInfo();
        var frameRate = nativeInfo.FrameRateDenominator > 0 && nativeInfo.FrameRateNumerator > 0
            ? (double)nativeInfo.FrameRateNumerator / nativeInfo.FrameRateDenominator
            : 0d;
        if (!double.IsFinite(frameRate) || frameRate < 0d)
        {
            frameRate = 0d;
        }

        var videoCodec = Marshal.PtrToStringUTF8(_api.AvCodecGetName(
            Marshal.ReadInt32(_codecParameters, sizeof(int))));
        string? audioCodec = null;
        var audioSampleRate = 0;
        var audioChannels = 0;
        if (_audioStream != IntPtr.Zero)
        {
            var audioParameters = FFmpegAbi.GetCodecParameters(_audioStream);
            if (audioParameters != IntPtr.Zero)
            {
                audioCodec = Marshal.PtrToStringUTF8(_api.AvCodecGetName(
                    Marshal.ReadInt32(audioParameters, sizeof(int))));
            }

            if (_audioResampler is not null)
            {
                audioSampleRate = _audioResampler.InputSampleRate;
                audioChannels = _audioResampler.InputChannels;
            }
        }

        var rotation = FFmpegAbi.ReadVideoRotationDegrees(
            _api,
            _stream,
            _codecParameters,
            _api.CodecMajorVersion);
        return new MediaStreamInfo(
            nativeInfo.Width,
            nativeInfo.Height,
            frameRate,
            videoCodec,
            audioCodec,
            audioSampleRate,
            audioChannels,
            rotation);
    }

    internal int Seek(long timestamp)
    {
        if (_formatContext == IntPtr.Zero || (!_packetReader && _codecContext == IntPtr.Zero))
        {
            Error = "This FFmpeg session does not support seeking.";
            return -1;
        }

        _api.AvPacketUnref(_packet);
        var result = _hlsPacketBuffer is not null
            ? _hlsPacketBuffer.Seek(() =>
                _api.AvSeekFrame(_formatContext, _videoStreamIndex, timestamp, 1))
            : _api.AvSeekFrame(_formatContext, _videoStreamIndex, timestamp, 1);
        if (result < 0)
        {
            return Fail(result, "av_seek_frame");
        }

        if (_codecContext != IntPtr.Zero)
        {
            _api.AvCodecFlushBuffers(_codecContext);
        }
        if (_audioCodecContext != IntPtr.Zero)
        {
            _api.AvCodecFlushBuffers(_audioCodecContext);
        }
        if (_decodeFrame != IntPtr.Zero)
        {
            _api.AvFrameUnref(_decodeFrame);
        }
        if (_audioDecodeFrame != IntPtr.Zero)
        {
            _api.AvFrameUnref(_audioDecodeFrame);
        }
        _audioFrames.Clear();
        _audioTempoFilter?.Reset();
        _nextAudioPresentationSeconds = null;
        _hardwareExportRetryCountdown = 0;
        return 0;
    }

    internal bool TryDequeueAudioFrame(out NativeAudioFrame? frame) =>
        _audioFrames.TryDequeue(out frame);

    internal void SetPlaybackRate(double playbackRate)
    {
        MediaPlaybackClock.ValidateRate(playbackRate);
        if (_audioPlaybackRate == playbackRate)
        {
            return;
        }

        _audioPlaybackRate = playbackRate;
        _audioFrames.Clear();
        _audioTempoFilter?.Reset();
        _nextAudioPresentationSeconds = null;
    }

    internal NativeReadResult ReadFrame(out DirectVideoFrame? output)
    {
        output = null;
        if (_packetReader || _codecContext == IntPtr.Zero || _decodeFrame == IntPtr.Zero)
        {
            Error = "This FFmpeg session was not opened as a decoder.";
            return NativeReadResult.Error;
        }

        while (!Volatile.Read(ref _cancelled))
        {
            DrainAudioFrames();
            var receive = ReceiveFrame(out output);
            if (receive != NativeReadResult.Again)
            {
                return receive;
            }

            using var bufferedPacket = ReadNextDemuxPacket(out var result);
            if (Volatile.Read(ref _cancelled))
            {
                return NativeReadResult.End;
            }
            if (result == ErrorEof || result == ErrorExit)
            {
                FlushAudioDecoder();
                _ = _api.AvCodecSendPacket(_codecContext, IntPtr.Zero);
                var flushed = ReceiveFrame(out output);
                return flushed == NativeReadResult.Again ? NativeReadResult.End : flushed;
            }

            if (result < 0)
            {
                return FailRead(result, "av_read_frame");
            }

            var packet = bufferedPacket?.Pointer ?? _packet;
            var packetStreamIndex = FFmpegAbi.GetPacketStreamIndex(packet);
            var activeRecorder = Volatile.Read(ref _recorder);
            if (activeRecorder is not null &&
                (packetStreamIndex == _videoStreamIndex || packetStreamIndex == _audioStreamIndex))
            {
                activeRecorder.TryEnqueuePacket(packet, isVideo: packetStreamIndex == _videoStreamIndex);
            }

            if (packetStreamIndex != _videoStreamIndex)
            {
                if (packetStreamIndex == _audioStreamIndex)
                {
                    SendAudioPacket(packet);
                }
                if (bufferedPacket is null)
                {
                    _api.AvPacketUnref(_packet);
                }
                continue;
            }

            result = _api.AvCodecSendPacket(_codecContext, packet);
            if (result == ErrorNoMemory &&
                _hardwareDecoder is { WasAdaptivePoolTrimmed: true } &&
                !_adaptiveDpbDisabled &&
                TryExpandHardwareDecoderPool())
            {
                result = _api.AvCodecSendPacket(_codecContext, packet);
            }
            if (bufferedPacket is null)
            {
                _api.AvPacketUnref(_packet);
            }
            if (result < 0 && result != ErrorAgain)
            {
                return FailRead(result, "avcodec_send_packet");
            }
        }

        return NativeReadResult.End;
    }

    internal NativeReadResult ReadPacket(out DirectVideoPacket? output)
    {
        output = null;
        if (!_packetReader)
        {
            Error = "This FFmpeg session was not opened as a packet reader.";
            return NativeReadResult.Error;
        }

        while (!Volatile.Read(ref _cancelled))
        {
            var result = _api.AvReadFrame(_formatContext, _packet);
            if (Volatile.Read(ref _cancelled))
            {
                return NativeReadResult.End;
            }
            if (result == ErrorEof || result == ErrorExit)
            {
                FlushAudioDecoder();
                return NativeReadResult.End;
            }

            if (result < 0)
            {
                return FailRead(result, "av_read_frame");
            }

            if (FFmpegAbi.GetPacketStreamIndex(_packet) != _videoStreamIndex)
            {
                if (FFmpegAbi.GetPacketStreamIndex(_packet) == _audioStreamIndex)
                {
                    SendAudioPacket(_packet);
                }
                _api.AvPacketUnref(_packet);
                continue;
            }

            var clone = _api.AvPacketClone(_packet);
            _api.AvPacketUnref(_packet);
            if (clone == IntPtr.Zero)
            {
                return FailRead(ErrorNoMemory, "av_packet_clone");
            }

            output = new DirectVideoPacket(_api, clone);
            return NativeReadResult.Ok;
        }

        return NativeReadResult.End;
    }

    internal void Cancel()
    {
        Volatile.Write(ref _cancelled, true);
        _hlsPacketBuffer?.Cancel();
    }

    internal unsafe int CopyFrameToBgra(
        DirectVideoFrame frame,
        IntPtr destination,
        int destinationWidth,
        int destinationHeight,
        int destinationStride,
        int scaleQuality,
        bool forceOpaqueAlpha)
    {
        var sourceFrame = frame.Pointer;
        if (frame.IsD3D11Texture || frame.IsDmaBuf)
        {
            var transferResult = _hardwareDecoder!.Transfer(frame.Pointer, out sourceFrame);
            if (transferResult < 0)
            {
                _hardwareDecoder.ReportDeviceFailure();
                return transferResult;
            }
        }
        var layout = FFmpegAbi.ReadFrame(sourceFrame, _api.UtilMajorVersion);
        var flags = scaleQuality == 0 ? 1 : scaleQuality == 2 ? 4 : 2;
        _scaleContext = _api.SwsGetCachedContext(
            _scaleContext,
            layout.Width,
            layout.Height,
            layout.Format,
            destinationWidth,
            destinationHeight,
            _api.PixelFormatBgra,
            flags,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);
        if (_scaleContext == IntPtr.Zero)
        {
            return -1;
        }

        IntPtr* sourceData = stackalloc IntPtr[4];
        int* sourceStride = stackalloc int[4];
        IntPtr* destinationData = stackalloc IntPtr[4];
        int* destinationStrides = stackalloc int[4];
        sourceData[0] = layout.Data0;
        sourceData[1] = layout.Data1;
        sourceData[2] = layout.Data2;
        sourceData[3] = layout.Data3;
        sourceStride[0] = layout.LineSize0;
        sourceStride[1] = layout.LineSize1;
        sourceStride[2] = layout.LineSize2;
        sourceStride[3] = layout.LineSize3;
        destinationData[0] = destination;
        destinationData[1] = IntPtr.Zero;
        destinationData[2] = IntPtr.Zero;
        destinationData[3] = IntPtr.Zero;
        destinationStrides[0] = destinationStride;
        destinationStrides[1] = 0;
        destinationStrides[2] = 0;
        destinationStrides[3] = 0;
        var result = _api.SwsScale(
            _scaleContext,
            (IntPtr)sourceData,
            (IntPtr)sourceStride,
            0,
            layout.Height,
            (IntPtr)destinationData,
            (IntPtr)destinationStrides);
        if (result < 0)
        {
            return result;
        }

        // Opaque YUV sources already produce 0xFF alpha from libswscale when converting to BGRA.
        // Skip the redundant full-frame pass for those formats and use SIMD for alpha-capable sources.
        if (forceOpaqueAlpha && !IsGuaranteedOpaquePixelFormat(layout.Format))
        {
            FillOpaqueAlpha(destination, destinationWidth, destinationHeight, destinationStride);
        }

        return 0;
    }

    private bool IsGuaranteedOpaquePixelFormat(int pixelFormat) =>
        pixelFormat == _api.PixelFormatYuv420P ||
        pixelFormat == _api.PixelFormatNv12 ||
        pixelFormat == _api.PixelFormatNv21;

    private static unsafe void FillOpaqueAlpha(
        IntPtr destination,
        int width,
        int height,
        int stride)
    {
        var pixels = (byte*)destination;
#if NET8_0_OR_GREATER
        var alpha256 = Vector256.Create(0xFF000000u);
        var alpha128 = Vector128.Create(0xFF000000u);
#endif
        for (var y = 0; y < height; y++)
        {
            var row = (uint*)(pixels + ((long)y * stride));
            var x = 0;
#if NET8_0_OR_GREATER
            if (Vector256.IsHardwareAccelerated)
            {
                var limit = width & ~7;
                for (; x < limit; x += 8)
                {
                    Vector256.Store(Vector256.Load(row + x) | alpha256, row + x);
                }
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                var limit = width & ~3;
                for (; x < limit; x += 4)
                {
                    Vector128.Store(Vector128.Load(row + x) | alpha128, row + x);
                }
            }
#endif
            for (; x < width; x++)
            {
                row[x] |= 0xFF000000u;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Cancel();
        _ = StopRecording();
        _hlsPacketBuffer?.Dispose();
        _hlsPacketBuffer = null;
        _audioTempoFilter?.Dispose();
        _audioTempoFilter = null;
        _audioResampler?.Dispose();
        _audioResampler = null;
        if (_scaleContext != IntPtr.Zero)
        {
            _api.SwsFreeContext(_scaleContext);
            _scaleContext = IntPtr.Zero;
        }
        if (_audioDecodeFrame != IntPtr.Zero) _api.AvFrameFree(ref _audioDecodeFrame);
        if (_audioCodecContext != IntPtr.Zero) _api.AvCodecFreeContext(ref _audioCodecContext);
        if (_decodeFrame != IntPtr.Zero) _api.AvFrameFree(ref _decodeFrame);
        if (_packet != IntPtr.Zero) _api.AvPacketFree(ref _packet);
        if (_codecContext != IntPtr.Zero) _api.AvCodecFreeContext(ref _codecContext);
        _hardwareDecoder?.Dispose();
        _hardwareDecoder = null;
        if (_formatContext != IntPtr.Zero) _api.AvFormatCloseInput(ref _formatContext);
        if (_interruptHandle.IsAllocated) _interruptHandle.Free();
    }

    private DirectVideoPacket? ReadNextDemuxPacket(out int result)
    {
        if (_hlsPacketBuffer is null)
        {
            result = _api.AvReadFrame(_formatContext, _packet);
            return null;
        }

        result = _hlsPacketBuffer.Read(out var packet);
        return packet;
    }

    internal static int CalculateInterruptCallbackOffset(
        int fpsProbeSizeOffset,
        int errorRecognitionOffset,
        int pointerSize)
    {
        if (pointerSize is not (4 or 8))
        {
            throw new ArgumentOutOfRangeException(nameof(pointerSize));
        }
        if (fpsProbeSizeOffset < 0 || errorRecognitionOffset != fpsProbeSizeOffset + sizeof(int))
        {
            throw new InvalidOperationException(
                "The loaded FFmpeg AVFormatContext layout is not supported.");
        }

        var firstByteAfterErrorRecognition = errorRecognitionOffset + sizeof(int);
        return (firstByteAfterErrorRecognition + pointerSize - 1) & ~(pointerSize - 1);
    }

    private bool TryInstallInterruptCallback()
    {
        using var fpsProbeSizeName = new NativeUtf8String("fpsprobesize");
        using var errorRecognitionName = new NativeUtf8String("f_err_detect");
        var fpsProbeSizeOption = _api.AvOptFind(
            _formatContext,
            fpsProbeSizeName.Pointer,
            IntPtr.Zero,
            0,
            0);
        var errorRecognitionOption = _api.AvOptFind(
            _formatContext,
            errorRecognitionName.Pointer,
            IntPtr.Zero,
            0,
            0);
        if (fpsProbeSizeOption == IntPtr.Zero || errorRecognitionOption == IntPtr.Zero)
        {
            Error = "Unable to locate the FFmpeg AVFormatContext interrupt callback layout.";
            return false;
        }

        try
        {
            var optionOffsetField = IntPtr.Size * 2;
            var interruptCallbackOffset = CalculateInterruptCallbackOffset(
                Marshal.ReadInt32(fpsProbeSizeOption, optionOffsetField),
                Marshal.ReadInt32(errorRecognitionOption, optionOffsetField),
                IntPtr.Size);
            _interruptHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            Marshal.WriteIntPtr(
                _formatContext,
                interruptCallbackOffset,
                Marshal.GetFunctionPointerForDelegate(InterruptCallback));
            Marshal.WriteIntPtr(
                _formatContext,
                interruptCallbackOffset + IntPtr.Size,
                GCHandle.ToIntPtr(_interruptHandle));
            return true;
        }
        catch (Exception exception)
        {
            if (_interruptHandle.IsAllocated) _interruptHandle.Free();
            Error = $"Unable to configure FFmpeg I/O cancellation: {exception.Message}";
            return false;
        }
    }

    [AOT.MonoPInvokeCallback(typeof(InterruptCallbackDelegate))]
    private static int HandleInterrupt(IntPtr opaque)
    {
        try
        {
            return opaque != IntPtr.Zero &&
                   GCHandle.FromIntPtr(opaque).Target is DirectFfmpegSession session &&
                   Volatile.Read(ref session._cancelled)
                ? 1
                : 0;
        }
        catch
        {
            return 1;
        }
    }

    private NativeReadResult ReceiveFrame(out DirectVideoFrame? output)
    {
        output = null;
        var result = _api.AvCodecReceiveFrame(_codecContext, _decodeFrame);
        if (result == ErrorAgain) return NativeReadResult.Again;
        if (result == ErrorEof) return NativeReadResult.End;
        if (result < 0)
        {
            if (result == ErrorNoMemory &&
                _hardwareDecoder is { WasAdaptivePoolTrimmed: true } &&
                !_adaptiveDpbDisabled &&
                TryExpandHardwareDecoderPool())
            {
                return NativeReadResult.Again;
            }
            if (_hardwareDecoder is { IsSharedDevice: true } && result != ErrorInvalidData)
            {
                _hardwareDecoder.ReportDeviceFailure();
            }
            return FailRead(result, "avcodec_receive_frame");
        }

        var source = _decodeFrame;
        var isHardwareFrame =
            _hardwareDecoder is not null && _hardwareDecoder.IsHardwareFrame(_decodeFrame);
        var canExportHardwareFrame =
            isHardwareFrame &&
            _hardwareFrameOutputRequested &&
            _hardwareDecoder!.SupportsDirectFrameOutput;
        if (canExportHardwareFrame && !_preserveHardwareFrames &&
            _hardwareExportRetryCountdown > 0)
        {
            _hardwareExportRetryCountdown--;
        }
        var preserveHardwareFrame = canExportHardwareFrame &&
            (_preserveHardwareFrames || _hardwareExportRetryCountdown == 0);
        var isDmaBuf = false;
        if (preserveHardwareFrame && OperatingSystem.IsLinux())
        {
            result = _hardwareDecoder!.Export(_decodeFrame, out source);
            if (result < 0)
            {
                _preserveHardwareFrames = false;
                _hardwareExportRetryCountdown = HardwareExportRetryFrameInterval;
                VideoDecoderDiagnostics =
                    $"{_hardwareDecoder.BackendName} active (DRM PRIME export unavailable; retrying, CPU frame transfer)";
                result = _hardwareDecoder.Transfer(_decodeFrame, out source);
                if (result < 0)
                {
                    _hardwareDecoder.ReportDeviceFailure();
                    _api.AvFrameUnref(_decodeFrame);
                    return FailRead(result, "av_hwframe_transfer_data");
                }
            }
            else
            {
                if (!_preserveHardwareFrames)
                {
                    _preserveHardwareFrames = true;
                    VideoDecoderDiagnostics =
                        $"{_hardwareDecoder.BackendName} active (zero-copy texture output)";
                }
                isDmaBuf = true;
            }
        }
        else if (isHardwareFrame && !preserveHardwareFrame)
        {
            result = _hardwareDecoder!.Transfer(_decodeFrame, out source);
            if (result < 0)
            {
                _hardwareDecoder.ReportDeviceFailure();
                _api.AvFrameUnref(_decodeFrame);
                return FailRead(result, "av_hwframe_transfer_data");
            }
        }

        var clone = isDmaBuf ? source : _api.AvFrameClone(source);
        _api.AvFrameUnref(_decodeFrame);
        if (clone == IntPtr.Zero)
        {
            return FailRead(ErrorNoMemory, "av_frame_clone");
        }

        output = new DirectVideoFrame(
            _api,
            clone,
            _videoTimeBaseNumerator,
            _videoTimeBaseDenominator,
            preserveHardwareFrame && OperatingSystem.IsWindows(),
            isDmaBuf);
        return NativeReadResult.Ok;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InterruptCallbackDelegate(IntPtr opaque);

    private int OpenVideoDecoder(IntPtr decoder, in NativeFfmpegOptions options)
    {
        _videoDecoder = decoder;
        var result = AllocateVideoDecoder(decoder);
        if (result < 0) return result;

        if (options.UseHardwareAcceleration == 0)
        {
            result = OpenSoftwareVideoCodec(decoder, options.LowLatency != 0);
            return result < 0 ? Fail(result, "avcodec_open2") : 0;
        }

        var backendName = HardwareDecoderContextFactory.PlatformBackendName;
        var shareHardwareDevice = options.ShareHardwareDevice != 0;
        var extraHardwareFrames = Math.Clamp(options.ExtraHardwareFrames, 0, 32);
        var memoryProfile = Enum.IsDefined(typeof(MediaHardwareMemoryProfile), options.HardwareMemoryProfile)
            ? (MediaHardwareMemoryProfile)options.HardwareMemoryProfile
            : MediaHardwareMemoryProfile.Balanced;
        _shareHardwareDevice = shareHardwareDevice;
        _extraHardwareFrames = extraHardwareFrames;
        _hardwareMemoryProfile = memoryProfile;
        var maxHardwareAttempts = shareHardwareDevice ? 2 : 1;

        for (var attempt = 0; attempt < maxHardwareAttempts; attempt++)
        {
            if (!HardwareDecoderContextFactory.TryCreate(
                    _api,
                    decoder,
                    _codecContext,
                    out _hardwareDecoder,
                    out var hardwareError,
                    shareHardwareDevice,
                    memoryProfile,
                    extraHardwareFrames,
                    allowAdaptivePoolTrim: !_adaptiveDpbDisabled,
                    preserveHardwareFrames: _preserveHardwareFrames))
            {
                if (options.FallbackToSoftware == 0)
                {
                    Error = $"{backendName} initialization failed: {hardwareError}.";
                    return -1;
                }

                VideoDecoderDiagnostics =
                    $"{backendName} unavailable: {hardwareError}; software fallback";
                result = OpenSoftwareVideoCodec(decoder, options.LowLatency != 0);
                return result < 0 ? Fail(result, "avcodec_open2") : 0;
            }

            var codecOptions = IntPtr.Zero;
            try
            {
                if (_preserveHardwareFrames &&
                    _hardwareDecoder!.SupportsDirectFrameOutput &&
                    extraHardwareFrames > 0)
                {
                    SetDictionary(
                        ref codecOptions,
                        "extra_hw_frames",
                        extraHardwareFrames.ToString(CultureInfo.InvariantCulture));
                }
                unsafe
                {
                    var dict = codecOptions;
                    result = _api.AvCodecOpen2(_codecContext, decoder, dict != IntPtr.Zero ? (IntPtr)(&dict) : IntPtr.Zero);
                    codecOptions = dict;
                }
            }
            finally
            {
                _api.AvDictFree(ref codecOptions);
            }

            if (result >= 0)
            {
                VideoDecoderDiagnostics =
                    _preserveHardwareFrames && _hardwareDecoder!.SupportsDirectFrameOutput
                        ? $"{_hardwareDecoder.BackendName} active (zero-copy texture output)"
                        : $"{_hardwareDecoder!.BackendName} active (hardware frames transferred to system memory)";
                return 0;
            }

            if (_hardwareDecoder!.IsSharedDevice)
            {
                // Evict a potentially lost/stale shared device and retry once on a fresh device.
                _hardwareDecoder.ReportDeviceFailure();
                if (attempt + 1 < maxHardwareAttempts)
                {
                    _api.AvFrameFree(ref _decodeFrame);
                    _api.AvCodecFreeContext(ref _codecContext);
                    _hardwareDecoder.Dispose();
                    _hardwareDecoder = null;
                    result = AllocateVideoDecoder(decoder);
                    if (result < 0) return result;
                    continue;
                }
            }

            break;
        }

        var openError = _api.FormatError(result);
        if (options.FallbackToSoftware == 0)
        {
            Error = $"{backendName} decoder initialization failed: {openError} ({result}).";
            return result;
        }

        _api.AvFrameFree(ref _decodeFrame);
        _api.AvCodecFreeContext(ref _codecContext);
        _hardwareDecoder!.Dispose();
        _hardwareDecoder = null;
        VideoDecoderDiagnostics =
            $"{backendName} decoder initialization failed: {openError} ({result}); software fallback";

        result = AllocateVideoDecoder(decoder);
        if (result < 0) return result;
        result = OpenSoftwareVideoCodec(decoder, options.LowLatency != 0);
        return result < 0 ? Fail(result, "avcodec_open2 software fallback") : 0;
    }

    private bool TryExpandHardwareDecoderPool()
    {
        if (_videoDecoder == IntPtr.Zero || _codecParameters == IntPtr.Zero)
        {
            return false;
        }

        _adaptiveDpbDisabled = true;
        _api.AvFrameFree(ref _decodeFrame);
        _api.AvCodecFreeContext(ref _codecContext);
        _hardwareDecoder?.Dispose();
        _hardwareDecoder = null;

        if (AllocateVideoDecoder(_videoDecoder) < 0)
        {
            return false;
        }

        if (!HardwareDecoderContextFactory.TryCreate(
                _api,
                _videoDecoder,
                _codecContext,
                out _hardwareDecoder,
                out _,
                _shareHardwareDevice,
                _hardwareMemoryProfile,
                _extraHardwareFrames,
                allowAdaptivePoolTrim: false,
                preserveHardwareFrames: _preserveHardwareFrames))
        {
            return false;
        }

        var codecOptions = IntPtr.Zero;
        try
        {
            if (_preserveHardwareFrames &&
                _hardwareDecoder!.SupportsDirectFrameOutput &&
                _extraHardwareFrames > 0)
            {
                SetDictionary(
                    ref codecOptions,
                    "extra_hw_frames",
                    _extraHardwareFrames.ToString(CultureInfo.InvariantCulture));
            }
            unsafe
            {
                var dict = codecOptions;
                var openResult = _api.AvCodecOpen2(
                    _codecContext,
                    _videoDecoder,
                    dict != IntPtr.Zero ? (IntPtr)(&dict) : IntPtr.Zero);
                codecOptions = dict;
                if (openResult < 0)
                {
                    return false;
                }
            }
        }
        finally
        {
            _api.AvDictFree(ref codecOptions);
        }

        VideoDecoderDiagnostics =
            _preserveHardwareFrames && _hardwareDecoder!.SupportsDirectFrameOutput
                ? $"{_hardwareDecoder.BackendName} active (zero-copy texture output; adaptive DPB expanded to full pool)"
                : $"{_hardwareDecoder!.BackendName} active (hardware frames transferred to system memory; adaptive DPB expanded to full pool)";
        return true;
    }

    private int OpenSoftwareVideoCodec(IntPtr decoder, bool lowLatency)
    {
        var codecOptions = IntPtr.Zero;
        try
        {
            var threadCount = lowLatency
                ? Math.Clamp(Environment.ProcessorCount, 2, 4)
                : Math.Clamp(Environment.ProcessorCount, 2, 8);
            SetDictionary(ref codecOptions, "threads", threadCount.ToString(CultureInfo.InvariantCulture));
            if (lowLatency)
            {
                SetDictionary(ref codecOptions, "thread_type", "slice");
            }

            unsafe
            {
                var dict = codecOptions;
                var result = _api.AvCodecOpen2(_codecContext, decoder, (IntPtr)(&dict));
                codecOptions = dict;
                return result;
            }
        }
        finally
        {
            _api.AvDictFree(ref codecOptions);
        }
    }

    private int AllocateVideoDecoder(IntPtr decoder)
    {
        _codecContext = _api.AvCodecAllocContext3(decoder);
        _decodeFrame = _api.AvFrameAlloc();
        if (_codecContext == IntPtr.Zero || _decodeFrame == IntPtr.Zero)
            return Fail(ErrorNoMemory, "allocate decoder state");

        var result = _api.AvCodecParametersToContext(_codecContext, _codecParameters);
        return result < 0 ? Fail(result, "avcodec_parameters_to_context") : 0;
    }

    private void TryOpenAudioDecoder()
    {
        var result = _api.AvFindBestStream(
            _formatContext,
            MediaTypeAudio,
            -1,
            _videoStreamIndex,
            out var decoder,
            0);
        if (result < 0)
        {
            return;
        }

        _audioStreamIndex = result;
        _audioStream = FFmpegAbi.GetStream(_formatContext, result);
        var parameters = FFmpegAbi.GetCodecParameters(_audioStream);
        if (_audioStream == IntPtr.Zero || parameters == IntPtr.Zero)
        {
            _audioStreamIndex = -1;
            return;
        }

        _audioCodecContext = _api.AvCodecAllocContext3(decoder);
        _audioDecodeFrame = _api.AvFrameAlloc();
        if (_audioCodecContext == IntPtr.Zero || _audioDecodeFrame == IntPtr.Zero)
        {
            CloseAudioDecoder();
            return;
        }

        result = _api.AvCodecParametersToContext(_audioCodecContext, parameters);
        if (result < 0 || _api.AvCodecOpen2(_audioCodecContext, decoder, IntPtr.Zero) < 0)
        {
            CloseAudioDecoder();
            return;
        }

        (_audioTimeBaseNumerator, _audioTimeBaseDenominator) = FFmpegAbi.GetTimeBase(_audioStream);
        try
        {
            _audioResampler = new FFmpegAudioResampler(_api, _audioCodecContext);
            _audioTempoFilter = new FFmpegAudioTempoFilter(
                _api,
                _audioCodecContext,
                _audioTimeBaseNumerator,
                _audioTimeBaseDenominator);
        }
        catch
        {
            CloseAudioDecoder();
        }
    }

    private void SendAudioPacket(IntPtr packet)
    {
        if (_audioCodecContext == IntPtr.Zero)
        {
            return;
        }

        var result = _api.AvCodecSendPacket(_audioCodecContext, packet);
        if (result >= 0 || result == ErrorAgain)
        {
            DrainAudioFrames();
        }
    }

    private void DrainAudioFrames()
    {
        if (_audioCodecContext == IntPtr.Zero ||
            _audioDecodeFrame == IntPtr.Zero ||
            _audioResampler is null)
        {
            return;
        }

        while (true)
        {
            var result = _api.AvCodecReceiveFrame(_audioCodecContext, _audioDecodeFrame);
            if (result == ErrorAgain || result == ErrorEof)
            {
                return;
            }
            if (result < 0)
            {
                return;
            }

            try
            {
                var layout = FFmpegAbi.ReadFrame(_audioDecodeFrame, _api.UtilMajorVersion);
                if (layout.SampleCount > 0)
                {
                    if (_audioPlaybackRate != 1d &&
                        _nextAudioPresentationSeconds is null &&
                        layout.PresentationTimestamp != long.MinValue)
                    {
                        _nextAudioPresentationSeconds =
                            layout.PresentationTimestamp *
                            (double)_audioTimeBaseNumerator /
                            _audioTimeBaseDenominator;
                    }

                    _audioTempoFilter!.Process(
                        _audioDecodeFrame,
                        layout,
                        _audioPlaybackRate,
                        _enqueueFilteredAudioFrame ??= EnqueueFilteredAudioFrame);
                }
            }
            finally
            {
                _api.AvFrameUnref(_audioDecodeFrame);
            }
        }
    }

    private void CloseAudioDecoder()
    {
        _audioTempoFilter?.Dispose();
        _audioTempoFilter = null;
        _audioResampler?.Dispose();
        _audioResampler = null;
        if (_audioDecodeFrame != IntPtr.Zero) _api.AvFrameFree(ref _audioDecodeFrame);
        if (_audioCodecContext != IntPtr.Zero) _api.AvCodecFreeContext(ref _audioCodecContext);
        _audioStreamIndex = -1;
        _audioStream = IntPtr.Zero;
        _nextAudioPresentationSeconds = null;
    }

    private void FlushAudioDecoder()
    {
        if (_audioCodecContext == IntPtr.Zero)
        {
            return;
        }

        var result = _api.AvCodecSendPacket(_audioCodecContext, IntPtr.Zero);
        if (result >= 0 || result == ErrorEof)
        {
            DrainAudioFrames();
            _audioTempoFilter?.Flush(_enqueueFilteredAudioFrame ??= EnqueueFilteredAudioFrame);
        }
    }

    private void EnqueueFilteredAudioFrame(IntPtr frame, FrameLayout layout)
    {
        if (_audioResampler is null || layout.SampleCount <= 0)
        {
            return;
        }

        var outputLayout = layout;
        if (_audioPlaybackRate != 1d &&
            _nextAudioPresentationSeconds is { } presentationSeconds)
        {
            outputLayout = layout with
            {
                PresentationTimestamp = checked((long)Math.Round(
                    presentationSeconds *
                    _audioTimeBaseDenominator /
                    Math.Max(1, _audioTimeBaseNumerator)))
            };
        }

        var output = _audioResampler.Convert(
            frame,
            outputLayout,
            _audioTimeBaseNumerator,
            _audioTimeBaseDenominator);
        if (output is null)
        {
            return;
        }

        _audioFrames.Enqueue(output);
        if (_audioPlaybackRate != 1d &&
            _nextAudioPresentationSeconds is not null)
        {
            var sampleFrames = output.Length /
                (Math.Max(1, output.Channels) * sizeof(short));
            _nextAudioPresentationSeconds +=
                sampleFrames * _audioPlaybackRate /
                Math.Max(1d, output.SampleRate);
        }
    }

    private void SetTimeout(ref IntPtr dictionary, string key, int milliseconds)
    {
        if (milliseconds > 0)
        {
            SetDictionary(
                ref dictionary,
                key,
                checked((long)milliseconds * 1000).ToString(CultureInfo.InvariantCulture));
        }
    }

    private void SetDictionary(ref IntPtr dictionary, string key, string value)
    {
        using var nativeKey = new NativeUtf8String(key);
        using var nativeValue = new NativeUtf8String(value);
        _ = _api.AvDictSet(ref dictionary, nativeKey.Pointer, nativeValue.Pointer, 0);
    }

    private int Fail(int error, string operation)
    {
        Error = $"{operation}: {_api.FormatError(error)} ({error})";
        return error;
    }

    private NativeReadResult FailRead(int error, string operation)
    {
        Fail(error, operation);
        return NativeReadResult.Error;
    }
}

internal sealed class DirectVideoFrame(
    FFmpegApi api,
    IntPtr pointer,
    int timeBaseNumerator,
    int timeBaseDenominator,
    bool isD3D11Texture = false,
    bool isDmaBuf = false) : IDisposable
{
    private readonly FFmpegApi _api = api;
    internal IntPtr Pointer { get; private set; } = pointer;
    internal bool IsD3D11Texture => isD3D11Texture;
    internal bool IsDmaBuf => isDmaBuf;

    internal NativeFrameInfo GetInfo()
    {
        var frame = FFmpegAbi.ReadFrame(Pointer, _api.UtilMajorVersion);
        if (isD3D11Texture)
        {
            return new NativeFrameInfo
            {
                Width = frame.Width,
                Height = frame.Height,
                PixelFormat = NativePixelFormat.D3D11Texture,
                Plane0 = frame.Data0,
                Plane1 = frame.Data1,
                PresentationTimestamp = frame.PresentationTimestamp,
                TimeBaseNumerator = timeBaseNumerator,
                TimeBaseDenominator = timeBaseDenominator
            };
        }

        if (isDmaBuf)
        {
            return new NativeFrameInfo
            {
                Width = frame.Width,
                Height = frame.Height,
                PixelFormat = NativePixelFormat.DmaBuf,
                DmaBufDescriptor = frame.Data0,
                PresentationTimestamp = frame.PresentationTimestamp,
                TimeBaseNumerator = timeBaseNumerator,
                TimeBaseDenominator = timeBaseDenominator
            };
        }

        return new NativeFrameInfo
        {
            Width = frame.Width,
            Height = frame.Height,
            PixelFormat = FFmpegAbi.MapPixelFormat(frame.Format),
            Plane0 = frame.Data0,
            Plane1 = frame.Data1,
            Plane2 = frame.Data2,
            Stride0 = frame.LineSize0,
            Stride1 = frame.LineSize1,
            Stride2 = frame.LineSize2,
            PresentationTimestamp = frame.PresentationTimestamp,
            TimeBaseNumerator = timeBaseNumerator,
            TimeBaseDenominator = timeBaseDenominator
        };
    }

    public void Dispose()
    {
        if (Pointer != IntPtr.Zero)
        {
            var frame = Pointer;
            _api.AvFrameFree(ref frame);
            Pointer = IntPtr.Zero;
        }
    }
}

internal sealed class DirectVideoPacket(
    FFmpegApi api,
    IntPtr pointer,
    Action<IntPtr>? releaseAction = null) : IDisposable
{
    private readonly FFmpegApi _api = api;
    private readonly Action<IntPtr>? _releaseAction = releaseAction;
    internal IntPtr Pointer { get; private set; } = pointer;

    public void Dispose()
    {
        if (Pointer != IntPtr.Zero)
        {
            var packet = Pointer;
            Pointer = IntPtr.Zero;
            if (_releaseAction is not null)
            {
                _releaseAction(packet);
            }
            else
            {
                _api.AvPacketFree(ref packet);
            }
        }
    }
}

internal static class FFmpegAbi
{
    internal static IntPtr GetStream(IntPtr formatContext, int index)
    {
        if (formatContext == IntPtr.Zero || index < 0)
        {
            return IntPtr.Zero;
        }

        var streamCountOffset = IntPtr.Size * 5 + sizeof(int);
        var streamCount = Marshal.ReadInt32(formatContext, streamCountOffset);
        if ((uint)index >= (uint)streamCount)
        {
            return IntPtr.Zero;
        }

        var streamsOffset = Align(streamCountOffset + sizeof(int), IntPtr.Size);
        var streams = Marshal.ReadIntPtr(formatContext, streamsOffset);
        return streams == IntPtr.Zero
            ? IntPtr.Zero
            : Marshal.ReadIntPtr(streams, index * IntPtr.Size);
    }

    internal static IntPtr GetCodecParameters(IntPtr stream)
    {
        var codecParametersOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        return stream == IntPtr.Zero
            ? IntPtr.Zero
            : Marshal.ReadIntPtr(stream, codecParametersOffset);
    }

    internal static NativeStreamInfo ReadStreamInfo(
        IntPtr formatContext,
        IntPtr stream,
        IntPtr codecParameters,
        int codecMajorVersion,
        int formatMajorVersion)
    {
        var extraDataOffset = Align(12, IntPtr.Size);
        var extraData = Marshal.ReadIntPtr(codecParameters, extraDataOffset);
        var extraDataSize = Marshal.ReadInt32(codecParameters, extraDataOffset + IntPtr.Size);
        if (extraDataSize is < 0 or > 16 * 1024 * 1024)
        {
            extraData = IntPtr.Zero;
            extraDataSize = 0;
        }

        var widthOffset = GetCodecParametersWidthOffset(codecMajorVersion);
        var timeBase = GetTimeBase(stream);
        var frameRate = FFmpegApi.Instance.AvGuessFrameRate(formatContext, stream, IntPtr.Zero);
        return new NativeStreamInfo
        {
            Width = Marshal.ReadInt32(codecParameters, widthOffset),
            Height = Marshal.ReadInt32(codecParameters, widthOffset + sizeof(int)),
            Codec = Marshal.PtrToStringUTF8(FFmpegApi.Instance.AvCodecGetName(
                Marshal.ReadInt32(codecParameters, sizeof(int)))) switch
            {
                "h264" => NativeVideoCodec.H264,
                "hevc" => NativeVideoCodec.Hevc,
                _ => NativeVideoCodec.Unknown
            },
            CodecExtraData = extraData,
            CodecExtraDataSize = extraDataSize,
            TimeBaseNumerator = timeBase.Numerator,
            TimeBaseDenominator = timeBase.Denominator,
            StartTimestamp = GetStreamStartTimestamp(stream),
            DurationTimestamp = FFmpegDurationAbi.GetMediaDurationTimestamp(
                formatContext,
                stream,
                formatMajorVersion),
            FrameRateNumerator = frameRate.Numerator,
            FrameRateDenominator = frameRate.Denominator
        };
    }

    internal static (int Numerator, int Denominator) GetTimeBase(IntPtr stream)
    {
        var codecParametersOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        var timeBaseOffset = codecParametersOffset + IntPtr.Size * 2;
        return (
            Marshal.ReadInt32(stream, timeBaseOffset),
            Math.Max(1, Marshal.ReadInt32(stream, timeBaseOffset + sizeof(int))));
    }

    internal static long GetStreamStartTimestamp(IntPtr stream)
    {
        if (stream == IntPtr.Zero)
        {
            return long.MinValue;
        }

        var codecParametersOffset = Align(IntPtr.Size + sizeof(int) * 2, IntPtr.Size);
        var timeBaseOffset = codecParametersOffset + IntPtr.Size * 2;
        return Marshal.ReadInt64(
            stream,
            Align(timeBaseOffset + sizeof(int) * 2, sizeof(long)));
    }

    internal static int GetPacketStreamIndex(IntPtr packet)
    {
        var ptsOffset = GetPacketPtsOffset();
        var dataOffset = ptsOffset + sizeof(long) * 2;
        return Marshal.ReadInt32(packet, dataOffset + IntPtr.Size + sizeof(int));
    }

    internal static void SetPacketStreamIndex(IntPtr packet, int streamIndex)
    {
        var ptsOffset = GetPacketPtsOffset();
        var dataOffset = ptsOffset + sizeof(long) * 2;
        Marshal.WriteInt32(packet, dataOffset + IntPtr.Size + sizeof(int), streamIndex);
    }

    internal static void SetPacketTimestamps(IntPtr packet, long pts, long dts)
    {
        var ptsOffset = GetPacketPtsOffset();
        Marshal.WriteInt64(packet, ptsOffset, pts);
        Marshal.WriteInt64(packet, ptsOffset + sizeof(long), dts);
    }

    internal static void SetPacketPosition(IntPtr packet, long position)
    {
        var ptsOffset = GetPacketPtsOffset();
        var dataOffset = ptsOffset + sizeof(long) * 2;
        var sizeOffset = dataOffset + IntPtr.Size;
        var sideDataOffset = Align(sizeOffset + sizeof(int) * 3, IntPtr.Size);
        var sideDataElemsOffset = sideDataOffset + IntPtr.Size;
        var durationOffset = Align(sideDataElemsOffset + sizeof(int), NativeInt64Alignment);
        Marshal.WriteInt64(packet, durationOffset + sizeof(long), position);
    }

    internal static NativePacketInfo ReadPacket(IntPtr packet)
    {
        var ptsOffset = GetPacketPtsOffset();
        var dataOffset = ptsOffset + sizeof(long) * 2;
        var sizeOffset = dataOffset + IntPtr.Size;
        return new NativePacketInfo
        {
            Data = Marshal.ReadIntPtr(packet, dataOffset),
            Size = Marshal.ReadInt32(packet, sizeOffset),
            PresentationTimestamp = Marshal.ReadInt64(packet, ptsOffset),
            DecodeTimestamp = Marshal.ReadInt64(packet, ptsOffset + sizeof(long)),
            Flags = Marshal.ReadInt32(packet, sizeOffset + sizeof(int) * 2)
        };
    }

    internal static FrameLayout ReadFrame(IntPtr frame, int utilMajorVersion)
    {
        var lineSizeOffset = IntPtr.Size * 8;
        var data0 = Marshal.ReadIntPtr(frame, 0);
        var data1 = Marshal.ReadIntPtr(frame, IntPtr.Size);
        var data2 = Marshal.ReadIntPtr(frame, IntPtr.Size * 2);
        var data3 = Marshal.ReadIntPtr(frame, IntPtr.Size * 3);
        var lineSize0 = Marshal.ReadInt32(frame, lineSizeOffset);
        var lineSize1 = Marshal.ReadInt32(frame, lineSizeOffset + sizeof(int));
        var lineSize2 = Marshal.ReadInt32(frame, lineSizeOffset + sizeof(int) * 2);
        var lineSize3 = Marshal.ReadInt32(frame, lineSizeOffset + sizeof(int) * 3);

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
        return new FrameLayout(
            Marshal.ReadInt32(frame, widthOffset),
            Marshal.ReadInt32(frame, widthOffset + sizeof(int)),
            Marshal.ReadInt32(frame, formatOffset),
            Marshal.ReadInt32(frame, widthOffset + sizeof(int) * 2),
            Marshal.ReadIntPtr(frame, extendedDataOffset),
            Marshal.ReadInt64(frame, ptsOffset),
            data0,
            data1,
            data2,
            data3,
            lineSize0,
            lineSize1,
            lineSize2,
            lineSize3);
    }

    internal static void WriteFrameFormat(IntPtr frame, int utilMajorVersion, int format)
    {
        var lineSizeOffset = IntPtr.Size * 8;
        var extendedDataOffset = lineSizeOffset + sizeof(int) * 8;
        var widthOffset = extendedDataOffset + IntPtr.Size;
        var formatOffset = widthOffset + sizeof(int) * 3;
        Marshal.WriteInt32(frame, formatOffset, format);
    }

    internal static bool SupportsHardwareDecoderLayout(int codecMajorVersion) =>
        IntPtr.Size == 8 && codecMajorVersion is 61 or 62 or 63;

    internal static int ReadFrameFormat(IntPtr frame, int codecMajorVersion)
    {
        var layout = GetHardwareDecoderLayout(codecMajorVersion);
        return Marshal.ReadInt32(frame, layout.FrameFormatOffset);
    }

    internal static HardwareDecoderConfig ReadHardwareConfig(IntPtr config) =>
        new(
            Marshal.ReadInt32(config, 0),
            Marshal.ReadInt32(config, sizeof(int)),
            Marshal.ReadInt32(config, sizeof(int) * 2));

    internal static int GetHardwareFramesContextOffset(int codecMajorVersion) =>
        GetHardwareDecoderLayout(codecMajorVersion).HardwareFramesContextOffset;

    internal static void ConfigureHardwareDecoderCodecContext(
        IntPtr codecContext,
        IntPtr hardwareDeviceContext,
        IntPtr getFormatCallback,
        int codecMajorVersion)
    {
        var layout = GetHardwareDecoderLayout(codecMajorVersion);
        Marshal.WriteIntPtr(codecContext, layout.GetFormatOffset, getFormatCallback);
        Marshal.WriteIntPtr(codecContext, layout.HardwareDeviceContextOffset, hardwareDeviceContext);
    }

    private static HardwareDecoderAbiLayout GetHardwareDecoderLayout(
        int codecMajorVersion)
    {
        if (!SupportsHardwareDecoderLayout(codecMajorVersion))
        {
            throw new NotSupportedException(
                $"The hardware decoder ABI is only validated for FFmpeg 7, 8 and 9 x64; " +
                $"found avcodec {codecMajorVersion}.");
        }

        // Verified against FFmpeg 9.0.1 public headers with offsetof.
        return new HardwareDecoderAbiLayout(
            GetFormatOffset: 192,
            HardwareFramesContextOffset: 552,
            HardwareDeviceContextOffset: 560,
            FrameFormatOffset: 116);
    }

    private readonly record struct HardwareDecoderAbiLayout(
        int GetFormatOffset,
        int HardwareFramesContextOffset,
        int HardwareDeviceContextOffset,
        int FrameFormatOffset);

    internal static NativePixelFormat MapPixelFormat(int pixelFormat)
    {
        if (pixelFormat < 0) return NativePixelFormat.Unknown;

        var api = FFmpegApi.Instance;
        if (pixelFormat == api.PixelFormatYuv420P) return NativePixelFormat.Yuv420P;
        if (pixelFormat == api.PixelFormatNv12) return NativePixelFormat.Nv12;
        if (pixelFormat == api.PixelFormatNv21) return NativePixelFormat.Nv21;
        if (pixelFormat == api.PixelFormatRgba) return NativePixelFormat.Rgba32;
        if (pixelFormat == api.PixelFormatBgra) return NativePixelFormat.Bgra32;
        return NativePixelFormat.Unknown;
    }

    private static int GetCodecParametersWidthOffset(int codecMajorVersion)
    {
        var extraDataOffset = Align(12, IntPtr.Size);
        var extraDataSizeOffset = extraDataOffset + IntPtr.Size;
        var formatOffset = extraDataSizeOffset + sizeof(int);
        if (codecMajorVersion >= 61)
        {
            var sideDataOffset = Align(formatOffset, IntPtr.Size);
            var sideDataCountOffset = sideDataOffset + IntPtr.Size;
            formatOffset = sideDataCountOffset + sizeof(int);
        }

        var bitRateOffset = Align(formatOffset + sizeof(int), NativeInt64Alignment);
        return bitRateOffset + sizeof(long) + sizeof(int) * 4;
    }

    internal static int ReadVideoRotationDegrees(
        FFmpegApi api,
        IntPtr stream,
        IntPtr codecParameters,
        int codecMajorVersion)
    {
        const int avPktDataDisplayMatrix = 5;
        if (api.AvDisplayRotationGet is null)
        {
            return 0;
        }

        if (codecMajorVersion >= 61 &&
            codecParameters != IntPtr.Zero &&
            api.AvPacketSideDataGet is not null)
        {
            var extraDataOffset = Align(12, IntPtr.Size);
            var extraDataSizeOffset = extraDataOffset + IntPtr.Size;
            var sideDataOffset = Align(extraDataSizeOffset + sizeof(int), IntPtr.Size);
            var sideDataCountOffset = sideDataOffset + IntPtr.Size;
            var sideData = Marshal.ReadIntPtr(codecParameters, sideDataOffset);
            var sideDataCount = Marshal.ReadInt32(codecParameters, sideDataCountOffset);
            if (sideData != IntPtr.Zero && sideDataCount is > 0 and <= 256)
            {
                var entry = api.AvPacketSideDataGet(sideData, sideDataCount, avPktDataDisplayMatrix);
                if (entry != IntPtr.Zero)
                {
                    var matrixPtr = Marshal.ReadIntPtr(entry, 0);
                    if (matrixPtr != IntPtr.Zero)
                    {
                        return NormalizeRotationDegrees(-api.AvDisplayRotationGet(matrixPtr));
                    }
                }
            }
        }

        if (stream != IntPtr.Zero && api.AvStreamGetSideData is not null)
        {
            var matrixPtr = api.AvStreamGetSideData(stream, avPktDataDisplayMatrix, out var size);
            if (matrixPtr != IntPtr.Zero && size >= 36)
            {
                return NormalizeRotationDegrees(-api.AvDisplayRotationGet(matrixPtr));
            }
        }

        return 0;
    }

    internal static int NormalizeRotationDegrees(double clockwiseDegrees)
    {
        if (!double.IsFinite(clockwiseDegrees))
        {
            return 0;
        }

        var normalized = ((int)Math.Round(clockwiseDegrees) % 360 + 360) % 360;
        return ((normalized + 45) / 90 * 90) % 360;
    }

    private static int GetPacketPtsOffset() => Align(IntPtr.Size, NativeInt64Alignment);

    private static int NativeInt64Alignment =>
        IntPtr.Size == 8 ||
        OperatingSystem.IsWindows() ||
        RuntimeInformation.ProcessArchitecture == Architecture.Arm
            ? 8
            : 4;

    private static int Align(int value, int alignment) =>
        (value + alignment - 1) & ~(alignment - 1);
}

internal readonly record struct FrameLayout(
    int Width,
    int Height,
    int Format,
    int SampleCount,
    IntPtr ExtendedData,
    long PresentationTimestamp,
    IntPtr Data0,
    IntPtr Data1,
    IntPtr Data2,
    IntPtr Data3,
    int LineSize0,
    int LineSize1,
    int LineSize2,
    int LineSize3);
