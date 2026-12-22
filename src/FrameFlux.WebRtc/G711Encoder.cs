using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Pure-managed ITU-T G.711 A-law (PCMA) and mu-law (PCMU) encoder.
/// </summary>
public static class G711Encoder
{
    private const int Bias = 0x84;
    private const int Clip = 32635;

    public static void EncodeAlaw(ReadOnlySpan<short> pcm, Span<byte> output)
    {
        var count = Math.Min(pcm.Length, output.Length);
        for (var i = 0; i < count; i++)
        {
            output[i] = LinearToAlaw(pcm[i]);
        }
    }

    public static void EncodeUlaw(ReadOnlySpan<short> pcm, Span<byte> output)
    {
        var count = Math.Min(pcm.Length, output.Length);
        for (var i = 0; i < count; i++)
        {
            output[i] = LinearToUlaw(pcm[i]);
        }
    }

    public static byte LinearToAlaw(short sample)
    {
        int pcm = sample;
        int mask;
        if (pcm >= 0)
        {
            mask = 0xD5;
        }
        else
        {
            mask = 0x55;
            pcm = -pcm - 1;
            if (pcm < 0)
            {
                pcm = 32767;
            }
        }

        int seg;
        if (pcm < 256)
        {
            seg = 0;
        }
        else if (pcm < 512)
        {
            seg = 1;
        }
        else if (pcm < 1024)
        {
            seg = 2;
        }
        else if (pcm < 2048)
        {
            seg = 3;
        }
        else if (pcm < 4096)
        {
            seg = 4;
        }
        else if (pcm < 8192)
        {
            seg = 5;
        }
        else if (pcm < 16384)
        {
            seg = 6;
        }
        else
        {
            seg = 7;
        }

        var aval = seg << 4;
        aval |= seg < 2 ? (pcm >> 4) & 0x0F : (pcm >> (seg + 3)) & 0x0F;
        return (byte)(aval ^ mask);
    }

    public static byte LinearToUlaw(short sample)
    {
        int pcm = sample;
        int sign;
        if (pcm < 0)
        {
            pcm = -pcm;
            sign = 0x80;
        }
        else
        {
            sign = 0;
        }

        if (pcm > Clip)
        {
            pcm = Clip;
        }

        pcm += Bias;

        int exponent = 7;
        for (var expMask = 0x4000; (pcm & expMask) == 0 && exponent > 0; exponent--, expMask >>= 1)
        {
        }

        var mantissa = (pcm >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }
}

/// <summary>
/// Built-in zero-dependency G.711 (PCMA/PCMU) <see cref="IWebRtcAudioEncoder"/> with automatic
/// resampling/downmixing to 8 kHz mono and 20 ms RTP framing.
/// </summary>
public sealed class G711WebRtcAudioEncoder : IWebRtcAudioEncoder
{
    public bool CanEncode(AudioCodecsEnum codec) =>
        codec is AudioCodecsEnum.PCMA or AudioCodecsEnum.PCMU;

    public bool TryEncode(
        ReadOnlySpan<short> pcmSamples,
        int sampleRate,
        int channels,
        AudioFormat targetFormat,
        out byte[] encodedPayload,
        out uint durationRtpUnits)
    {
        encodedPayload = [];
        durationRtpUnits = 0;

        if (!CanEncode(targetFormat.Codec) || pcmSamples.IsEmpty || sampleRate <= 0 || channels <= 0)
        {
            return false;
        }

        var targetRate = targetFormat.ClockRate > 0 ? targetFormat.ClockRate : 8000;
        var mono8k = ResampleToMono(pcmSamples, sampleRate, channels, targetRate);
        if (mono8k.Length == 0)
        {
            return false;
        }

        encodedPayload = RuntimeCompat.AllocateBytes(mono8k.Length);
        if (targetFormat.Codec == AudioCodecsEnum.PCMA)
        {
            G711Encoder.EncodeAlaw(mono8k, encodedPayload);
        }
        else
        {
            G711Encoder.EncodeUlaw(mono8k, encodedPayload);
        }

        durationRtpUnits = (uint)encodedPayload.Length;
        return true;
    }

    public void Reset()
    {
    }

    public void Dispose()
    {
    }

    internal static short[] ResampleToMono(
        ReadOnlySpan<short> pcmSamples,
        int inputSampleRate,
        int inputChannels,
        int outputSampleRate)
    {
        var inputFrames = pcmSamples.Length / Math.Max(1, inputChannels);
        if (inputFrames <= 0)
        {
            return [];
        }

        if (inputSampleRate == outputSampleRate && inputChannels == 1)
        {
            return pcmSamples.ToArray();
        }

        var outputFrames = Math.Max(1, (int)Math.Round(inputFrames * (double)outputSampleRate / inputSampleRate));
        var result = new short[outputFrames];
        var ratio = (double)inputFrames / outputFrames;

        for (var i = 0; i < outputFrames; i++)
        {
            var srcPos = i * ratio;
            var idx0 = Math.Min((int)srcPos, inputFrames - 1);
            var idx1 = Math.Min(idx0 + 1, inputFrames - 1);
            var frac = srcPos - idx0;

            var s0 = ReadMonoFrame(pcmSamples, idx0, inputChannels);
            var s1 = ReadMonoFrame(pcmSamples, idx1, inputChannels);
            var interpolated = s0 + (s1 - s0) * frac;
            result[i] = (short)Math.Clamp((int)Math.Round(interpolated), short.MinValue, short.MaxValue);
        }

        return result;
    }

    private static double ReadMonoFrame(ReadOnlySpan<short> pcm, int frameIndex, int channels)
    {
        var baseOffset = frameIndex * channels;
        if (channels == 1)
        {
            return pcm[baseOffset];
        }

        long sum = 0;
        for (var c = 0; c < channels; c++)
        {
            sum += pcm[baseOffset + c];
        }

        return (double)sum / channels;
    }
}
