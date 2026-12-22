using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Defines a decoder that turns compressed WebRTC RTP audio payloads (such as Opus)
/// into interleaved 16-bit linear PCM samples.
/// </summary>
public interface IWebRtcAudioDecoder : IDisposable
{
    /// <summary>
    /// Gets whether this decoder can decode the specified RTP audio codec.
    /// </summary>
    bool CanDecode(AudioCodecsEnum codec);

    /// <summary>
    /// Decodes a single compressed audio packet into interleaved 16-bit PCM samples.
    /// </summary>
    /// <param name="encodedPayload">Compressed RTP payload bytes.</param>
    /// <param name="format">Negotiated RTP audio format.</param>
    /// <param name="pcmSamples">Decoded interleaved 16-bit PCM samples when returning <c>true</c>.</param>
    /// <param name="sampleRate">Decoded PCM sample rate in Hz.</param>
    /// <param name="channels">Decoded PCM channel count.</param>
    bool TryDecode(
        ReadOnlySpan<byte> encodedPayload,
        AudioFormat format,
        out short[] pcmSamples,
        out int sampleRate,
        out int channels);

    /// <summary>
    /// Resets any internal decoder state after discontinuity or reconnect.
    /// </summary>
    void Reset();
}
