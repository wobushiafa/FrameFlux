using SIPSorceryMedia.Abstractions;

namespace FrameFlux.WebRtc;

/// <summary>
/// Controls media transmission direction for WebRTC tracks.
/// Defaults to <see cref="ReceiveOnly"/> so receive-only playback allocates zero capture or encoding resources.
/// </summary>
public enum WebRtcMediaDirection
{
    ReceiveOnly,
    SendReceive,
    SendOnly
}

/// <summary>
/// Encodes 16-bit linear PCM audio samples into a negotiated WebRTC RTP audio codec payload (such as Opus, PCMA, or PCMU).
/// </summary>
public interface IWebRtcAudioEncoder : IDisposable
{
    bool CanEncode(AudioCodecsEnum codec);

    /// <summary>
    /// Encodes 16-bit interleaved PCM samples into an RTP audio payload.
    /// Returns <see langword="false"/> if the encoder needs additional samples before emitting a packet
    /// or if the target codec is unsupported.
    /// </summary>
    bool TryEncode(
        ReadOnlySpan<short> pcmSamples,
        int sampleRate,
        int channels,
        AudioFormat targetFormat,
        out byte[] encodedPayload,
        out uint durationRtpUnits);

    void Reset();
}

/// <summary>
/// Captures local 16-bit linear PCM microphone audio for WebRTC bidirectional / WHIP outbound transmission.
/// Implementations must acquire capture hardware lazily on <see cref="Start"/> and release it immediately on <see cref="Stop"/>.
/// </summary>
public interface IWebRtcAudioInput : IDisposable
{
    bool IsSupported { get; }

    int SampleRate { get; }

    int Channels { get; }

    bool IsCapturing { get; }

    event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

    void Start();

    void Stop();
}
