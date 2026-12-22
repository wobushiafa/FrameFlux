using System.Runtime.InteropServices;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Encodes 16-bit PCM audio into RFC 6716 Opus RTP payloads using dynamically loaded FFmpeg
/// <c>avcodec</c>/<c>avutil</c>. Native encoder contexts are allocated lazily ONLY on first encode,
/// incurring zero memory or CPU overhead when outbound audio is unused.
/// </summary>
public sealed class FfmpegWebRtcOpusAudioEncoder : IWebRtcAudioEncoder
{
    private const int AvSampleFmtS16 = 1;
    private const int AvSampleFmtFltP = 8;
    private const int TargetSampleRate = 48000;

    private static readonly Lazy<NativeOpusEncApi?> Api = new(LoadNativeApi);
    private readonly object _sync = new();
    private readonly int _bitrate;

    private IntPtr _codecContext;
    private IntPtr _frame;
    private IntPtr _packet;
    private int _configuredChannels;
    private int _configuredSampleFmt;
    private int _frameSize = 960;
    private long _ptsCounter;
    private short[] _pendingPcm = [];
    private int _pendingCount;
    private bool _disposed;

    public FfmpegWebRtcOpusAudioEncoder(int bitrate = 64000)
    {
        _bitrate = Math.Clamp(bitrate, 6000, 510000);
    }

    public static bool IsSupported => Api.Value is not null;

    public bool CanEncode(AudioCodecsEnum codec) =>
        codec == AudioCodecsEnum.OPUS && IsSupported;

    public unsafe bool TryEncode(
        ReadOnlySpan<short> pcmSamples,
        int sampleRate,
        int channels,
        AudioFormat targetFormat,
        out byte[] encodedPayload,
        out uint durationRtpUnits)
    {
        encodedPayload = [];
        durationRtpUnits = 0;

        if (targetFormat.Codec != AudioCodecsEnum.OPUS || pcmSamples.IsEmpty || sampleRate <= 0 || channels <= 0)
        {
            return false;
        }

        var api = Api.Value;
        if (api is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            var targetChannels = targetFormat.ChannelCount == 1 ? 1 : 2;
            if (!EnsureInitializedLocked(api, targetChannels))
            {
                return false;
            }

            var resampled = ResampleToInterleaved48k(pcmSamples, sampleRate, channels, targetChannels);
            if (resampled.Length == 0)
            {
                return false;
            }

            AppendPendingLocked(resampled);

            var samplesPerFrame = _frameSize * _configuredChannels;
            if (_pendingCount < samplesPerFrame)
            {
                return false;
            }

            byte[]? produced = null;
            uint producedDuration = 0;

            while (_pendingCount >= samplesPerFrame)
            {
                if (api.FrameMakeWritable(_frame) < 0)
                {
                    break;
                }

                if (_configuredSampleFmt == AvSampleFmtFltP)
                {
                    var left = (float*)Marshal.ReadIntPtr(_frame, 0);
                    var right = _configuredChannels == 2 ? (float*)Marshal.ReadIntPtr(_frame, IntPtr.Size) : null;
                    for (var i = 0; i < _frameSize; i++)
                    {
                        if (_configuredChannels == 2 && right is not null)
                        {
                            left[i] = _pendingPcm[i * 2] / 32768f;
                            right[i] = _pendingPcm[i * 2 + 1] / 32768f;
                        }
                        else
                        {
                            left[i] = _pendingPcm[i] / 32768f;
                        }
                    }
                }
                else
                {
                    var dst = (short*)Marshal.ReadIntPtr(_frame, 0);
                    for (var i = 0; i < samplesPerFrame; i++)
                    {
                        dst[i] = _pendingPcm[i];
                    }
                }

                WriteFramePts(_frame, api.UtilMajorVersion, _ptsCounter);
                _ptsCounter += _frameSize;

                ConsumePendingLocked(samplesPerFrame);

                if (api.SendFrame(_codecContext, _frame) < 0)
                {
                    continue;
                }

                while (api.ReceivePacket(_codecContext, _packet) == 0)
                {
                    try
                    {
                        var (dataPtr, size) = ReadPacketData(_packet);
                        if (dataPtr != IntPtr.Zero && size > 0)
                        {
                            produced = RuntimeCompat.AllocateBytes(size);
                            Marshal.Copy(dataPtr, produced, 0, size);
                            producedDuration = (uint)_frameSize;
                        }
                    }
                    finally
                    {
                        api.PacketUnref(_packet);
                    }
                }

                if (produced is not null)
                {
                    break;
                }
            }

            if (produced is null)
            {
                return false;
            }

            encodedPayload = produced;
            durationRtpUnits = producedDuration;
            return true;
        }
    }

    public void Reset()
    {
        var api = Api.Value;
        lock (_sync)
        {
            _pendingCount = 0;
            _ptsCounter = 0;
            if (!_disposed && api is not null && _codecContext != IntPtr.Zero)
            {
                api.FlushBuffers(_codecContext);
            }
        }
    }

    public void Dispose()
    {
        var api = Api.Value;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingPcm = [];
            _pendingCount = 0;
            if (api is not null)
            {
                if (_codecContext != IntPtr.Zero) api.FreeContext(ref _codecContext);
                if (_frame != IntPtr.Zero) api.FrameFree(ref _frame);
                if (_packet != IntPtr.Zero) api.PacketFree(ref _packet);
            }
        }
    }

    private bool EnsureInitializedLocked(NativeOpusEncApi api, int targetChannels)
    {
        if (_codecContext != IntPtr.Zero && _configuredChannels == targetChannels)
        {
            return true;
        }

        if (_codecContext != IntPtr.Zero)
        {
            api.FreeContext(ref _codecContext);
        }

        if (_frame != IntPtr.Zero)
        {
            api.FrameFree(ref _frame);
        }

        // Prefer libopus (S16), fall back to FFmpeg native opus encoder (FLTP).
        var codec = api.FindEncoderByName("libopus");
        var sampleFmt = AvSampleFmtS16;
        if (codec == IntPtr.Zero)
        {
            codec = api.FindEncoderByName("opus");
            sampleFmt = AvSampleFmtFltP;
        }

        if (codec == IntPtr.Zero)
        {
            return false;
        }

        var ctx = api.AllocContext3(codec);
        if (ctx == IntPtr.Zero)
        {
            return false;
        }

        api.OptSet(ctx, "ch_layout", targetChannels == 1 ? "mono" : "stereo", 0);
        api.OptSetInt(ctx, "ar", TargetSampleRate, 0);
        api.OptSetInt(ctx, "b", _bitrate, 0);
        api.OptSetInt(ctx, "strict", -2, 0);
        // Configure real-time low-latency 20 ms framing for both libopus and native FFmpeg opus.
        const int avOptSearchChildren = 1;
        api.OptSet(ctx, "opus_delay", "20", avOptSearchChildren);
        api.OptSet(ctx, "application", "voip", avOptSearchChildren);
        api.OptSet(ctx, "frame_duration", "20", avOptSearchChildren);

        // Locate AVCodecContext.sample_fmt dynamically via AVOption("ar").offset + sizeof(int).
        var arOpt = api.OptFind(ctx, "ar", IntPtr.Zero, 0, 0);
        if (arOpt == IntPtr.Zero)
        {
            api.FreeContext(ref ctx);
            return false;
        }

        var arOffset = Marshal.ReadInt32(arOpt, IntPtr.Size * 2);
        Marshal.WriteInt32(ctx, arOffset + sizeof(int), sampleFmt);

        if (api.Open2(ctx, codec, IntPtr.Zero) < 0)
        {
            api.FreeContext(ref ctx);
            return false;
        }

        var frameSize = 960;
        if (api.OptGetInt(ctx, "frame_size", 0, out var fs) >= 0 && fs is > 0 and <= 5760)
        {
            frameSize = (int)fs;
        }

        var frame = api.FrameAlloc();
        if (frame == IntPtr.Zero)
        {
            api.FreeContext(ref ctx);
            return false;
        }

        // Populate nb_samples, format, sample_rate, and ch_layout on AVFrame via AVChannelLayoutDefault.
        var lineSizeOffset = IntPtr.Size * 8;
        var extendedDataOffset = lineSizeOffset + sizeof(int) * 8;
        var widthOffset = extendedDataOffset + IntPtr.Size;
        Marshal.WriteInt32(frame, widthOffset + sizeof(int) * 2, frameSize);
        Marshal.WriteInt32(frame, widthOffset + sizeof(int) * 3, sampleFmt);
        if (!TrySetFrameChannelLayout(api, ctx, frame, targetChannels, TargetSampleRate))
        {
            api.FrameFree(ref frame);
            api.FreeContext(ref ctx);
            return false;
        }

        if (api.FrameGetBuffer(frame, 0) < 0)
        {
            api.FrameFree(ref frame);
            api.FreeContext(ref ctx);
            return false;
        }

        _packet = _packet == IntPtr.Zero ? api.PacketAlloc() : _packet;
        if (_packet == IntPtr.Zero)
        {
            api.FrameFree(ref frame);
            api.FreeContext(ref ctx);
            return false;
        }

        _codecContext = ctx;
        _frame = frame;
        _configuredChannels = targetChannels;
        _configuredSampleFmt = sampleFmt;
        _frameSize = frameSize;
        _pendingCount = 0;
        _ptsCounter = 0;
        return true;
    }

    private static bool TrySetFrameChannelLayout(
        NativeOpusEncApi api,
        IntPtr codecContext,
        IntPtr frame,
        int channels,
        int sampleRate)
    {
        var sampleRateOffset = api.FrameSampleRateOffset;
        Marshal.WriteInt32(frame, sampleRateOffset, sampleRate);

        var chLayoutOffset = api.FrameChannelLayoutOffset;
        api.ChannelLayoutDefault(frame + chLayoutOffset, channels);
        return true;
    }

    private static bool TryProbeAudioFrameOffsets(
        IntPtr avCodec,
        AvCodecAllocContext3 allocContext3,
        AvCodecOpen2 open2,
        AvCodecFreeContext freeContext,
        AvPacketAlloc packetAlloc,
        AvPacketFree packetFree,
        AvFrameAlloc frameAlloc,
        AvFrameFree frameFree,
        AvOptSet optSet,
        AvOptSetInt optSetInt,
        out int sampleRateOffset,
        out int channelLayoutOffset)
    {
        sampleRateOffset = -1;
        channelLayoutOffset = -1;

        if (!NativeLibrary.TryGetExport(avCodec, "avcodec_find_decoder_by_name", out var pFindDec) ||
            !NativeLibrary.TryGetExport(avCodec, "avcodec_send_packet", out var pSendPkt) ||
            !NativeLibrary.TryGetExport(avCodec, "avcodec_receive_frame", out var pRecvFrame) ||
            !NativeLibrary.TryGetExport(avCodec, "av_new_packet", out var pNewPkt))
        {
            return false;
        }

        var findDec = Marshal.GetDelegateForFunctionPointer<AvCodecFindDecoderByName>(pFindDec);
        var sendPkt = Marshal.GetDelegateForFunctionPointer<AvCodecSendPacket>(pSendPkt);
        var recvFrame = Marshal.GetDelegateForFunctionPointer<AvCodecReceiveFrame>(pRecvFrame);
        var newPkt = Marshal.GetDelegateForFunctionPointer<AvNewPacket>(pNewPkt);

        var dec = findDec("pcm_s16le");
        if (dec == IntPtr.Zero)
        {
            return false;
        }

        var ctx = allocContext3(dec);
        var pkt = packetAlloc();
        var frame = frameAlloc();
        if (ctx == IntPtr.Zero || pkt == IntPtr.Zero || frame == IntPtr.Zero)
        {
            if (frame != IntPtr.Zero) frameFree(ref frame);
            if (pkt != IntPtr.Zero) packetFree(ref pkt);
            if (ctx != IntPtr.Zero) freeContext(ref ctx);
            return false;
        }

        try
        {
            const int probeSampleRate = 48123;
            optSetInt(ctx, "ar", probeSampleRate, 0);
            optSet(ctx, "ch_layout", "stereo", 0);
            if (open2(ctx, dec, IntPtr.Zero) < 0)
            {
                return false;
            }

            if (newPkt(pkt, 16) < 0 || sendPkt(ctx, pkt) < 0 || recvFrame(ctx, frame) != 0)
            {
                return false;
            }

            for (var off = 100; off <= 560; off += 4)
            {
                if (Marshal.ReadInt32(frame, off) == probeSampleRate)
                {
                    sampleRateOffset = off;
                    break;
                }
            }

            for (var off = 120; off <= 560; off += 8)
            {
                var order = Marshal.ReadInt32(frame, off);
                var nbCh = Marshal.ReadInt32(frame, off + 4);
                var mask = Marshal.ReadInt64(frame, off + 8);
                if (order == 1 && nbCh == 2 && mask == 3)
                {
                    channelLayoutOffset = off;
                    break;
                }
            }

            return sampleRateOffset > 0 && channelLayoutOffset > 0;
        }
        finally
        {
            frameFree(ref frame);
            packetFree(ref pkt);
            freeContext(ref ctx);
        }
    }

    private void AppendPendingLocked(short[] samples)
    {
        var needed = _pendingCount + samples.Length;
        if (_pendingPcm.Length < needed)
        {
            var next = new short[Math.Max(needed, _pendingPcm.Length * 2)];
            if (_pendingCount > 0)
            {
                Array.Copy(_pendingPcm, 0, next, 0, _pendingCount);
            }

            _pendingPcm = next;
        }

        Array.Copy(samples, 0, _pendingPcm, _pendingCount, samples.Length);
        _pendingCount = needed;
    }

    private void ConsumePendingLocked(int count)
    {
        var remaining = _pendingCount - count;
        if (remaining > 0)
        {
            Array.Copy(_pendingPcm, count, _pendingPcm, 0, remaining);
        }

        _pendingCount = Math.Max(0, remaining);
    }

    private static short[] ResampleToInterleaved48k(
        ReadOnlySpan<short> pcm,
        int inputRate,
        int inputChannels,
        int outputChannels)
    {
        var inputFrames = pcm.Length / Math.Max(1, inputChannels);
        if (inputFrames <= 0)
        {
            return [];
        }

        if (inputRate == TargetSampleRate && inputChannels == outputChannels)
        {
            return pcm.ToArray();
        }

        var outputFrames = inputRate == TargetSampleRate
            ? inputFrames
            : Math.Max(1, (int)Math.Round(inputFrames * (double)TargetSampleRate / inputRate));
        var output = new short[outputFrames * outputChannels];
        var ratio = (double)inputFrames / outputFrames;

        for (var i = 0; i < outputFrames; i++)
        {
            var srcPos = i * ratio;
            var idx0 = Math.Min((int)srcPos, inputFrames - 1);
            var idx1 = Math.Min(idx0 + 1, inputFrames - 1);
            var frac = srcPos - idx0;

            for (var c = 0; c < outputChannels; c++)
            {
                var srcChannel = Math.Min(c, inputChannels - 1);
                var s0 = pcm[idx0 * inputChannels + srcChannel];
                var s1 = pcm[idx1 * inputChannels + srcChannel];
                var val = s0 + (s1 - s0) * frac;
                output[i * outputChannels + c] = (short)Math.Clamp((int)Math.Round(val), short.MinValue, short.MaxValue);
            }
        }

        return output;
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

    private static (IntPtr Data, int Size) ReadPacketData(IntPtr packet)
    {
        var ptsOffset = Align(IntPtr.Size, NativeInt64Alignment);
        var dataOffset = ptsOffset + sizeof(long) * 2;
        return (
            Marshal.ReadIntPtr(packet, dataOffset),
            Marshal.ReadInt32(packet, dataOffset + IntPtr.Size));
    }

    private static int NativeInt64Alignment =>
        IntPtr.Size == 8 ||
        OperatingSystem.IsWindows() ||
        RuntimeInformation.ProcessArchitecture == Architecture.Arm
            ? 8
            : 4;

    private static int Align(int value, int alignment) =>
        (value + alignment - 1) & ~(alignment - 1);

    private static NativeOpusEncApi? LoadNativeApi()
    {
        if (!FfmpegWebRtcVideoDecoder.IsSupported)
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
            var findEncoder = Marshal.GetDelegateForFunctionPointer<AvCodecFindEncoderByName>(
                NativeLibrary.GetExport(avCodec, "avcodec_find_encoder_by_name"));
            if (findEncoder("libopus") == IntPtr.Zero && findEncoder("opus") == IntPtr.Zero)
            {
                return null;
            }

            var avUtilVersion = Marshal.GetDelegateForFunctionPointer<AvVersion>(
                NativeLibrary.GetExport(avUtil, "avutil_version"));
            var utilMajor = (int)(avUtilVersion() >> 16);

            var allocContext3 = Marshal.GetDelegateForFunctionPointer<AvCodecAllocContext3>(
                NativeLibrary.GetExport(avCodec, "avcodec_alloc_context3"));
            var open2 = Marshal.GetDelegateForFunctionPointer<AvCodecOpen2>(
                NativeLibrary.GetExport(avCodec, "avcodec_open2"));
            var freeContext = Marshal.GetDelegateForFunctionPointer<AvCodecFreeContext>(
                NativeLibrary.GetExport(avCodec, "avcodec_free_context"));
            var packetAlloc = Marshal.GetDelegateForFunctionPointer<AvPacketAlloc>(
                NativeLibrary.GetExport(avCodec, "av_packet_alloc"));
            var packetFree = Marshal.GetDelegateForFunctionPointer<AvPacketFree>(
                NativeLibrary.GetExport(avCodec, "av_packet_free"));
            var frameAlloc = Marshal.GetDelegateForFunctionPointer<AvFrameAlloc>(
                NativeLibrary.GetExport(avUtil, "av_frame_alloc"));
            var frameFree = Marshal.GetDelegateForFunctionPointer<AvFrameFree>(
                NativeLibrary.GetExport(avUtil, "av_frame_free"));
            var optSet = Marshal.GetDelegateForFunctionPointer<AvOptSet>(
                NativeLibrary.GetExport(avUtil, "av_opt_set"));
            var optSetInt = Marshal.GetDelegateForFunctionPointer<AvOptSetInt>(
                NativeLibrary.GetExport(avUtil, "av_opt_set_int"));

            if (!TryProbeAudioFrameOffsets(
                    avCodec,
                    allocContext3,
                    open2,
                    freeContext,
                    packetAlloc,
                    packetFree,
                    frameAlloc,
                    frameFree,
                    optSet,
                    optSetInt,
                    out var sampleRateOffset,
                    out var chLayoutOffset))
            {
                return null;
            }

            return new NativeOpusEncApi(
                utilMajor,
                sampleRateOffset,
                chLayoutOffset,
                findEncoder,
                allocContext3,
                open2,
                Marshal.GetDelegateForFunctionPointer<AvCodecSendFrame>(
                    NativeLibrary.GetExport(avCodec, "avcodec_send_frame")),
                Marshal.GetDelegateForFunctionPointer<AvCodecReceivePacket>(
                    NativeLibrary.GetExport(avCodec, "avcodec_receive_packet")),
                Marshal.GetDelegateForFunctionPointer<AvCodecFlushBuffers>(
                    NativeLibrary.GetExport(avCodec, "avcodec_flush_buffers")),
                freeContext,
                packetAlloc,
                packetFree,
                Marshal.GetDelegateForFunctionPointer<AvPacketUnref>(
                    NativeLibrary.GetExport(avCodec, "av_packet_unref")),
                frameAlloc,
                frameFree,
                Marshal.GetDelegateForFunctionPointer<AvFrameGetBuffer>(
                    NativeLibrary.GetExport(avUtil, "av_frame_get_buffer")),
                Marshal.GetDelegateForFunctionPointer<AvFrameMakeWritable>(
                    NativeLibrary.GetExport(avUtil, "av_frame_make_writable")),
                optSet,
                optSetInt,
                Marshal.GetDelegateForFunctionPointer<AvOptGetInt>(
                    NativeLibrary.GetExport(avUtil, "av_opt_get_int")),
                Marshal.GetDelegateForFunctionPointer<AvOptFind>(
                    NativeLibrary.GetExport(avUtil, "av_opt_find")),
                Marshal.GetDelegateForFunctionPointer<AvChannelLayoutDefault>(
                    NativeLibrary.GetExport(avUtil, "av_channel_layout_default")));
        }
        catch
        {
            return null;
        }
    }

    private sealed record NativeOpusEncApi(
        int UtilMajorVersion,
        int FrameSampleRateOffset,
        int FrameChannelLayoutOffset,
        AvCodecFindEncoderByName FindEncoderByName,
        AvCodecAllocContext3 AllocContext3,
        AvCodecOpen2 Open2,
        AvCodecSendFrame SendFrame,
        AvCodecReceivePacket ReceivePacket,
        AvCodecFlushBuffers FlushBuffers,
        AvCodecFreeContext FreeContext,
        AvPacketAlloc PacketAlloc,
        AvPacketFree PacketFree,
        AvPacketUnref PacketUnref,
        AvFrameAlloc FrameAlloc,
        AvFrameFree FrameFree,
        AvFrameGetBuffer FrameGetBuffer,
        AvFrameMakeWritable FrameMakeWritable,
        AvOptSet OptSet,
        AvOptSetInt OptSetInt,
        AvOptGetInt OptGetInt,
        AvOptFind OptFind,
        AvChannelLayoutDefault ChannelLayoutDefault);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint AvVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindDecoderByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecSendPacket(IntPtr ctx, IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecReceiveFrame(IntPtr ctx, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvNewPacket(IntPtr pkt, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindEncoderByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecAllocContext3(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecOpen2(IntPtr ctx, IntPtr codec, IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecSendFrame(IntPtr ctx, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecReceivePacket(IntPtr ctx, IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFlushBuffers(IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFreeContext(ref IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvPacketAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketFree(ref IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketUnref(IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFrameAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameFree(ref IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFrameGetBuffer(IntPtr frame, int align);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFrameMakeWritable(IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSet(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSetInt(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, long val, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptGetInt(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, out long val);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvOptFind(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr unit, int optFlags, int searchFlags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvChannelLayoutDefault(IntPtr layout, int channels);
}
