using System.Buffers;
using System.Runtime.InteropServices;
using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Decodes WebRTC Opus audio payloads into 16-bit linear PCM using dynamically loaded FFmpeg <c>avcodec</c>/<c>avutil</c>.
/// Falls back gracefully when native FFmpeg libraries or an Opus decoder are unavailable.
/// </summary>
public sealed class FfmpegWebRtcOpusAudioDecoder : IWebRtcAudioDecoder
{
    private const int AvSampleFmtS16 = 1;
    private const int AvSampleFmtFlt = 3;
    private const int AvSampleFmtS16P = 6;
    private const int AvSampleFmtFltP = 8;

    private static readonly Lazy<NativeOpusApi?> Api = new(LoadNativeApi);
    private readonly object _sync = new();
    private IntPtr _codecContext;
    private IntPtr _packet;
    private IntPtr _frame;
    private int _configuredSampleRate;
    private int _configuredChannels;
    private bool _disposed;

    public static bool IsSupported => Api.Value is not null;

    public bool CanDecode(AudioCodecsEnum codec) =>
        codec == AudioCodecsEnum.OPUS && IsSupported;

    public unsafe bool TryDecode(
        ReadOnlySpan<byte> encodedPayload,
        AudioFormat format,
        out short[] pcmSamples,
        out int sampleRate,
        out int channels)
    {
        pcmSamples = [];
        sampleRate = 48000;
        channels = 2;

        if (format.Codec != AudioCodecsEnum.OPUS || encodedPayload.IsEmpty)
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

            var targetRate = format.ClockRate > 0 ? format.ClockRate : 48000;
            var targetChannels = format.ChannelCount > 0 ? format.ChannelCount : 2;
            if (!EnsureInitializedLocked(api, targetRate, targetChannels))
            {
                return false;
            }

            var rented = ArrayPool<byte>.Shared.Rent(encodedPayload.Length + 64);
            try
            {
                encodedPayload.CopyTo(rented);
                Array.Clear(rented, encodedPayload.Length, 64);
                fixed (byte* payloadPtr = rented)
                {
                    // Populate AVPacket.data (offset 24 on 64-bit, 16 on 32-bit) and AVPacket.size.
                    var dataOffset = IntPtr.Size == 8 ? 24 : 16;
                    var sizeOffset = dataOffset + IntPtr.Size;
                    Marshal.WriteIntPtr(_packet, dataOffset, (IntPtr)payloadPtr);
                    Marshal.WriteInt32(_packet, sizeOffset, encodedPayload.Length);

                    var sendResult = api.SendPacket(_codecContext, _packet);
                    Marshal.WriteIntPtr(_packet, dataOffset, IntPtr.Zero);
                    Marshal.WriteInt32(_packet, sizeOffset, 0);
                    if (sendResult < 0)
                    {
                        return false;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            List<short>? accumulated = null;
            var decodedAny = false;
            while (api.ReceiveFrame(_codecContext, _frame) == 0)
            {
                try
                {
                    var lineSizeOffset = IntPtr.Size * 8;
                    var extendedDataOffset = lineSizeOffset + sizeof(int) * 8;
                    var widthOffset = extendedDataOffset + IntPtr.Size;
                    var nbSamples = Marshal.ReadInt32(_frame, widthOffset + sizeof(int) * 2);
                    var sampleFmt = Marshal.ReadInt32(_frame, widthOffset + sizeof(int) * 3);
                    if (nbSamples <= 0)
                    {
                        continue;
                    }

                    var data0 = Marshal.ReadIntPtr(_frame, 0);
                    var data1 = Marshal.ReadIntPtr(_frame, IntPtr.Size);
                    if (data0 == IntPtr.Zero)
                    {
                        continue;
                    }

                    var frameChannels = sampleFmt is AvSampleFmtFltP or AvSampleFmtS16P
                        ? (data1 != IntPtr.Zero ? 2 : 1)
                        : targetChannels;
                    var totalSamples = checked(nbSamples * frameChannels);
                    var chunk = new short[totalSamples];

                    if (sampleFmt == AvSampleFmtFltP)
                    {
                        var left = (float*)data0;
                        var right = frameChannels == 2 ? (float*)data1 : null;
                        for (var i = 0; i < nbSamples; i++)
                        {
                            if (frameChannels == 2 && right is not null)
                            {
                                chunk[i * 2] = FloatToInt16(left[i]);
                                chunk[i * 2 + 1] = FloatToInt16(right[i]);
                            }
                            else
                            {
                                chunk[i] = FloatToInt16(left[i]);
                            }
                        }
                    }
                    else if (sampleFmt == AvSampleFmtFlt)
                    {
                        var interleaved = (float*)data0;
                        for (var i = 0; i < totalSamples; i++)
                        {
                            chunk[i] = FloatToInt16(interleaved[i]);
                        }
                    }
                    else if (sampleFmt == AvSampleFmtS16)
                    {
                        var src = new ReadOnlySpan<short>((void*)data0, totalSamples);
                        src.CopyTo(chunk);
                    }
                    else if (sampleFmt == AvSampleFmtS16P)
                    {
                        var left = (short*)data0;
                        var right = frameChannels == 2 ? (short*)data1 : null;
                        for (var i = 0; i < nbSamples; i++)
                        {
                            if (frameChannels == 2 && right is not null)
                            {
                                chunk[i * 2] = left[i];
                                chunk[i * 2 + 1] = right[i];
                            }
                            else
                            {
                                chunk[i] = left[i];
                            }
                        }
                    }
                    else
                    {
                        continue;
                    }

                    sampleRate = targetRate;
                    channels = frameChannels;
                    if (!decodedAny)
                    {
                        pcmSamples = chunk;
                        decodedAny = true;
                    }
                    else
                    {
                        accumulated ??= [.. pcmSamples];
                        accumulated.AddRange(chunk);
                    }
                }
                finally
                {
                    api.FrameUnref(_frame);
                }
            }

            if (accumulated is not null)
            {
                pcmSamples = [.. accumulated];
            }

            return decodedAny;
        }
    }

    public void Reset()
    {
        var api = Api.Value;
        if (api is null)
        {
            return;
        }

        lock (_sync)
        {
            if (!_disposed && _codecContext != IntPtr.Zero)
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
            if (api is not null)
            {
                if (_codecContext != IntPtr.Zero)
                {
                    api.FreeContext(ref _codecContext);
                }

                if (_packet != IntPtr.Zero)
                {
                    api.PacketFree(ref _packet);
                }

                if (_frame != IntPtr.Zero)
                {
                    api.FrameFree(ref _frame);
                }
            }
        }
    }

    private bool EnsureInitializedLocked(NativeOpusApi api, int sampleRate, int channels)
    {
        if (_codecContext != IntPtr.Zero &&
            _configuredSampleRate == sampleRate &&
            _configuredChannels == channels)
        {
            return true;
        }

        if (_codecContext != IntPtr.Zero)
        {
            api.FreeContext(ref _codecContext);
        }

        var codec = api.FindDecoderByName("opus");
        if (codec == IntPtr.Zero)
        {
            codec = api.FindDecoderByName("libopus");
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

        api.OptSetInt?.Invoke(ctx, "ar", sampleRate, 0);
        if (api.Open2(ctx, codec, IntPtr.Zero) < 0)
        {
            api.FreeContext(ref ctx);
            return false;
        }

        _packet = _packet == IntPtr.Zero ? api.PacketAlloc() : _packet;
        _frame = _frame == IntPtr.Zero ? api.FrameAlloc() : _frame;
        if (_packet == IntPtr.Zero || _frame == IntPtr.Zero)
        {
            api.FreeContext(ref ctx);
            return false;
        }

        _codecContext = ctx;
        _configuredSampleRate = sampleRate;
        _configuredChannels = channels;
        return true;
    }

    private static short FloatToInt16(float sample)
    {
        if (float.IsNaN(sample))
        {
            return 0;
        }

        var clamped = Math.Clamp(sample, -1f, 1f);
        var scaled = (int)MathF.Round(clamped * 32767f);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    private static NativeOpusApi? LoadNativeApi()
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
            var findDecoder = Marshal.GetDelegateForFunctionPointer<AvCodecFindDecoderByName>(
                NativeLibrary.GetExport(avCodec, "avcodec_find_decoder_by_name"));
            if (findDecoder("opus") == IntPtr.Zero && findDecoder("libopus") == IntPtr.Zero)
            {
                return null;
            }

            AvOptSetInt? optSetInt = null;
            if (NativeLibrary.TryGetExport(avUtil, "av_opt_set_int", out var pOptSetInt))
            {
                optSetInt = Marshal.GetDelegateForFunctionPointer<AvOptSetInt>(pOptSetInt);
            }

            return new NativeOpusApi(
                findDecoder,
                Marshal.GetDelegateForFunctionPointer<AvCodecAllocContext3>(
                    NativeLibrary.GetExport(avCodec, "avcodec_alloc_context3")),
                Marshal.GetDelegateForFunctionPointer<AvCodecOpen2>(
                    NativeLibrary.GetExport(avCodec, "avcodec_open2")),
                Marshal.GetDelegateForFunctionPointer<AvCodecSendPacket>(
                    NativeLibrary.GetExport(avCodec, "avcodec_send_packet")),
                Marshal.GetDelegateForFunctionPointer<AvCodecReceiveFrame>(
                    NativeLibrary.GetExport(avCodec, "avcodec_receive_frame")),
                Marshal.GetDelegateForFunctionPointer<AvCodecFlushBuffers>(
                    NativeLibrary.GetExport(avCodec, "avcodec_flush_buffers")),
                Marshal.GetDelegateForFunctionPointer<AvCodecFreeContext>(
                    NativeLibrary.GetExport(avCodec, "avcodec_free_context")),
                Marshal.GetDelegateForFunctionPointer<AvPacketAlloc>(
                    NativeLibrary.GetExport(avCodec, "av_packet_alloc")),
                Marshal.GetDelegateForFunctionPointer<AvPacketFree>(
                    NativeLibrary.GetExport(avCodec, "av_packet_free")),
                Marshal.GetDelegateForFunctionPointer<AvFrameAlloc>(
                    NativeLibrary.GetExport(avUtil, "av_frame_alloc")),
                Marshal.GetDelegateForFunctionPointer<AvFrameFree>(
                    NativeLibrary.GetExport(avUtil, "av_frame_free")),
                Marshal.GetDelegateForFunctionPointer<AvFrameUnref>(
                    NativeLibrary.GetExport(avUtil, "av_frame_unref")),
                optSetInt);
        }
        catch
        {
            return null;
        }
    }

    private sealed record NativeOpusApi(
        AvCodecFindDecoderByName FindDecoderByName,
        AvCodecAllocContext3 AllocContext3,
        AvCodecOpen2 Open2,
        AvCodecSendPacket SendPacket,
        AvCodecReceiveFrame ReceiveFrame,
        AvCodecFlushBuffers FlushBuffers,
        AvCodecFreeContext FreeContext,
        AvPacketAlloc PacketAlloc,
        AvPacketFree PacketFree,
        AvFrameAlloc FrameAlloc,
        AvFrameFree FrameFree,
        AvFrameUnref FrameUnref,
        AvOptSetInt? OptSetInt);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindDecoderByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecAllocContext3(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecOpen2(IntPtr avctx, IntPtr codec, IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecSendPacket(IntPtr avctx, IntPtr avpkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecReceiveFrame(IntPtr avctx, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFlushBuffers(IntPtr avctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFreeContext(ref IntPtr avctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvPacketAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketFree(ref IntPtr pkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFrameAlloc();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameFree(ref IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameUnref(IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvOptSetInt(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, long val, int searchFlags);
}

internal static class WebRtcAudioGain
{
    internal static void Apply(Span<short> samples, double gainDecibels)
    {
        if (samples.IsEmpty || Math.Abs(gainDecibels) < 0.01d || !double.IsFinite(gainDecibels))
        {
            return;
        }

        var linear = Math.Pow(10d, gainDecibels / 20d);
        for (var i = 0; i < samples.Length; i++)
        {
            var scaled = (int)Math.Round(samples[i] * linear);
            samples[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
    }
}
