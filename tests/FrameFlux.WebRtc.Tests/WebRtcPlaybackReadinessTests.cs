using System.Net;
using System.Reflection;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class WebRtcPlaybackReadinessTests
{
    private const string VideoOffer =
        "v=0\r\n" +
        "o=- 1 1 IN IP4 127.0.0.1\r\n" +
        "s=Video\r\n" +
        "t=0 0\r\n" +
        "a=ice-ufrag:test\r\n" +
        "a=ice-pwd:testpassword123456789012345\r\n" +
        "a=fingerprint:sha-256 00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 96\r\n" +
        "a=setup:actpass\r\n" +
        "a=rtpmap:96 H264/90000\r\n" +
        "a=sendonly\r\n";

    private const string AudioOnlyOffer =
        "v=0\r\n" +
        "o=- 1 1 IN IP4 127.0.0.1\r\n" +
        "s=AudioOnly\r\n" +
        "t=0 0\r\n" +
        "a=ice-ufrag:test\r\n" +
        "a=ice-pwd:testpassword123456789012345\r\n" +
        "a=fingerprint:sha-256 00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00\r\n" +
        "m=audio 9 UDP/TLS/RTP/SAVPF 8\r\n" +
        "a=setup:actpass\r\n" +
        "a=rtpmap:8 PCMA/8000\r\n" +
        "a=sendonly\r\n";

    private const string VideoAndAudioOffer =
        "v=0\r\n" +
        "o=- 1 1 IN IP4 127.0.0.1\r\n" +
        "s=VideoAudio\r\n" +
        "t=0 0\r\n" +
        "a=ice-ufrag:test\r\n" +
        "a=ice-pwd:testpassword123456789012345\r\n" +
        "a=fingerprint:sha-256 00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 96\r\n" +
        "a=setup:actpass\r\n" +
        "a=rtpmap:96 H264/90000\r\n" +
        "a=sendonly\r\n" +
        "m=audio 9 UDP/TLS/RTP/SAVPF 8\r\n" +
        "a=setup:actpass\r\n" +
        "a=rtpmap:8 PCMA/8000\r\n" +
        "a=sendonly\r\n";

    [Fact]
    public async Task DirectSurfaceDecoder_UpdatesStreamInfoDiagnosticsAndTransitionsToPlaying()
    {
        var decoder = new FakeDirectSurfaceDecoder();
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = decoder
        });

        await player.OpenAsync(WebRtcSource.FromSdp(VideoOffer));
        await player.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, player.State);
        Assert.Equal(0, player.StreamInfo.VideoWidth);
        Assert.Equal(0, player.StreamInfo.VideoHeight);
        Assert.Equal(0, player.Diagnostics.PerformanceSampleCount);

        var endpoint = new IPEndPoint(IPAddress.Loopback, 5004);
        var format = new VideoFormat(VideoCodecsEnum.H264, 96);
        var decodeMethod = typeof(WebRtcMediaPlayer).GetMethod(
            "DecodeVideoFrame",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        decodeMethod.Invoke(player, [endpoint, 90000u, new byte[] { 0, 0, 0, 1, 0x65, 1, 2 }, format]);

        Assert.Equal(MediaPlaybackState.Playing, player.State);
        Assert.Equal(1920, player.StreamInfo.VideoWidth);
        Assert.Equal(1080, player.StreamInfo.VideoHeight);
        Assert.Equal("H264", player.StreamInfo.VideoCodec);
        Assert.Equal(1, player.Diagnostics.PerformanceSampleCount);
    }

    [Fact]
    public async Task AudioOnlyWebRtcStream_TransitionsToPlayingOnFirstAudioFrame_WhileVideoAudioWaitsForVideo()
    {
        var onAudioMethod = typeof(WebRtcMediaPlayer).GetMethod(
            "OnAudioFrameReceived",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pcmaFrame = new EncodedAudioFrame(0, new AudioFormat(AudioCodecsEnum.PCMA, 8), 0, [0x55, 0xD5]);

        await using (var audioOnlyPlayer = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            AudioOutput = new StubAudioOutput()
        }))
        {
            await audioOnlyPlayer.OpenAsync(WebRtcSource.FromSdp(AudioOnlyOffer));
            await audioOnlyPlayer.PlayAsync();
            Assert.Equal(MediaPlaybackState.Buffering, audioOnlyPlayer.State);

            onAudioMethod.Invoke(audioOnlyPlayer, [pcmaFrame]);
            Assert.Equal(MediaPlaybackState.Playing, audioOnlyPlayer.State);
        }

        await using var avPlayer = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            AudioOutput = new StubAudioOutput()
        });
        await avPlayer.OpenAsync(WebRtcSource.FromSdp(VideoAndAudioOffer));
        await avPlayer.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, avPlayer.State);

        // Audio arrives before the first video IDR frame: stream must stay Buffering until video flows.
        onAudioMethod.Invoke(avPlayer, [pcmaFrame]);
        Assert.Equal(MediaPlaybackState.Buffering, avPlayer.State);

        var buffer = avPlayer.FrameBufferPool.Rent(16 * 16 * 4);
        var lease = new WebRtcMediaFrameLease(buffer, 16 * 16 * 4, avPlayer.FrameBufferPool);
        lease.ResetBgra(16, 16, 16 * 4);
        avPlayer.DeliverFrame(lease);
        Assert.Equal(MediaPlaybackState.Playing, avPlayer.State);
    }

    [Fact]
    public async Task SendOnlyWebRtcSession_TransitionsToPlayingWhenPeerConnectionConnects()
    {
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDirection = WebRtcMediaDirection.SendOnly,
            AudioDirection = WebRtcMediaDirection.SendOnly
        });

        await player.OpenAsync(WebRtcSource.FromSdp(VideoOffer), new MediaOpenOptions
        {
            Audio = new MediaAudioOptions { IsEnabled = false }
        });
        await player.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, player.State);

        var onConnected = typeof(WebRtcMediaPlayer).GetMethod(
            "OnPeerConnectionConnected",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        onConnected.Invoke(player, null);

        Assert.Equal(MediaPlaybackState.Playing, player.State);
    }

    [Fact]
    public async Task SharedWebRtcSession_SyncsBufferingAndTransitionsAllConsumersToPlayingOnFirstFrame()
    {
        using var pool = new WebRtcSessionPool();
        var options = new MediaOpenOptions
        {
            SessionSharing = MediaSessionSharingMode.Shared
        };
        var source = WebRtcSource.FromSdp(VideoOffer);

        await using var consumer1 = new WebRtcMediaPlayer(null, pool);
        await using var consumer2 = new WebRtcMediaPlayer(null, pool);
        var output1 = new CountingVideoOutput();
        var output2 = new CountingVideoOutput();
        consumer1.VideoOutput = output1;
        consumer2.VideoOutput = output2;

        await consumer1.OpenAsync(source, options);
        await consumer1.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, consumer1.State);

        await consumer2.OpenAsync(source, options);
        await consumer2.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, consumer2.State);

        var leaseField = typeof(WebRtcMediaPlayer).GetField(
            "_sharedLease",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sharedLease = (SharedWebRtcSessionLease)leaseField.GetValue(consumer1)!;
        var physicalField = typeof(SharedWebRtcSession).GetField(
            "_physicalPlayer",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var physicalPlayer = (WebRtcMediaPlayer)physicalField.GetValue(sharedLease.Session)!;

        var buf = physicalPlayer.FrameBufferPool.Rent(16 * 16 * 4);
        var frameLease = new WebRtcMediaFrameLease(buf, 16 * 16 * 4, physicalPlayer.FrameBufferPool);
        frameLease.ResetBgra(16, 16, 16 * 4);
        physicalPlayer.DeliverFrame(frameLease);

        Assert.Equal(MediaPlaybackState.Playing, physicalPlayer.State);
        Assert.Equal(MediaPlaybackState.Playing, consumer1.State);
        Assert.Equal(MediaPlaybackState.Playing, consumer2.State);
        Assert.Equal(1, output1.PresentedCount);
        Assert.Equal(1, output2.PresentedCount);

        // A third consumer attaching after playback is already flowing syncs immediately to Playing.
        await using var consumer3 = new WebRtcMediaPlayer(null, pool);
        await consumer3.OpenAsync(source, options);
        await consumer3.PlayAsync();
        Assert.Equal(MediaPlaybackState.Playing, consumer3.State);
    }

    private sealed class FakeDirectSurfaceDecoder : IWebRtcVideoDecoder, IWebRtcDirectSurfaceVideoDecoder
    {
        public MediaVideoDecodingPolicy DecodingPolicy { get; set; } = MediaVideoDecodingPolicy.HardwarePreferred;
        public bool IsHardwareAccelerated => true;
        public bool CanOutputD3D11Texture { get; set; }
        public event Action<int, int>? SurfaceVideoSizeChanged;
        public event Action<int, int, VideoCodecsEnum?>? SurfaceFrameRendered;

        public bool CanDecode(VideoFormat format) => format.Codec == VideoCodecsEnum.H264;

        public bool TryDecode(
            ReadOnlySpan<byte> encodedPayload,
            VideoFormat format,
            WebRtcFrameBufferPool pool,
            out WebRtcMediaFrameLease? decodedFrame)
        {
            decodedFrame = null;
            SurfaceVideoSizeChanged?.Invoke(1920, 1080);
            SurfaceFrameRendered?.Invoke(1920, 1080, format.Codec);
            return true;
        }

        public void Dispose() { }
    }

    private sealed class StubAudioOutput : IWebRtcAudioOutput
    {
        public bool IsSupported => true;
        public void EnsureFormat(int sampleRate, int channels) { }
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public void SetVolume(double volume, bool isMuted) { }
        public void Pause() { }
        public void Resume() { }
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class CountingVideoOutput : IMediaVideoOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;
        public int PresentedCount { get; private set; }
        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
            storageKind == MediaFrameStorageKind.CpuMemory && pixelFormat == MediaPixelFormat.Bgra32;
        public bool TryPresent(IMediaFrameLease frame)
        {
            PresentedCount++;
            frame.Dispose();
            return true;
        }
    }
}
