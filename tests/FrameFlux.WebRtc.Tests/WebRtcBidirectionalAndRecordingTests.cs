using System.Net;
using System.Net.Http;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class WebRtcBidirectionalAndRecordingTests
{
    private const string TestVideoOffer =
        "v=0\r\n" +
        "o=- 4611731400430051336 2 IN IP4 127.0.0.1\r\n" +
        "s=-\r\n" +
        "t=0 0\r\n" +
        "m=video 9 UDP/TLS/RTP/SAVPF 96\r\n" +
        "c=IN IP4 0.0.0.0\r\n" +
        "a=ice-ufrag:testufrag\r\n" +
        "a=ice-pwd:testpassword12345678901234\r\n" +
        "a=fingerprint:sha-256 00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF\r\n" +
        "a=setup:actpass\r\n" +
        "a=mid:0\r\n" +
        "a=sendonly\r\n" +
        "a=rtcp-mux\r\n" +
        "a=rtpmap:96 H264/90000\r\n";

    [Fact]
    public void G711Encoder_RoundTripsAlawAndUlawWithLowDistortion()
    {
        var pcm = new short[160];
        for (var i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (short)(Math.Sin(2 * Math.PI * 1000 * i / 8000.0) * 16000);
        }

        var alaw = new byte[160];
        var ulaw = new byte[160];
        var decodedAlaw = new short[160];
        var decodedUlaw = new short[160];

        G711Encoder.EncodeAlaw(pcm, alaw);
        G711Encoder.EncodeUlaw(pcm, ulaw);
        G711Decoder.DecodeAlaw(alaw, decodedAlaw);
        G711Decoder.DecodeUlaw(ulaw, decodedUlaw);

        for (var i = 0; i < pcm.Length; i++)
        {
            Assert.True(Math.Abs(pcm[i] - decodedAlaw[i]) < 700, $"A-law error too high at {i}: {pcm[i]} vs {decodedAlaw[i]}");
            Assert.True(Math.Abs(pcm[i] - decodedUlaw[i]) < 700, $"u-law error too high at {i}: {pcm[i]} vs {decodedUlaw[i]}");
        }
    }

    [Fact]
    public void G711WebRtcAudioEncoder_Resamples48kStereoTo8kMono()
    {
        using var encoder = new G711WebRtcAudioEncoder();
        Assert.True(encoder.CanEncode(AudioCodecsEnum.PCMA));
        Assert.True(encoder.CanEncode(AudioCodecsEnum.PCMU));
        Assert.False(encoder.CanEncode(AudioCodecsEnum.OPUS));

        // 20 ms at 48 kHz stereo = 960 * 2 = 1920 samples -> 160 samples at 8 kHz mono
        var pcm48kStereo = new short[960 * 2];
        for (var i = 0; i < 960; i++)
        {
            var s = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000.0) * 12000);
            pcm48kStereo[i * 2] = s;
            pcm48kStereo[i * 2 + 1] = s;
        }

        var ok = encoder.TryEncode(
            pcm48kStereo,
            48000,
            2,
            new AudioFormat(AudioCodecsEnum.PCMA, 8),
            out var payload,
            out var duration);

        Assert.True(ok);
        Assert.Equal(160, payload.Length);
        Assert.Equal(160u, duration);
    }

    [Fact]
    public void FfmpegWebRtcOpusAudioEncoder_RoundTripsOpusWhenNativeFfmpegIsAvailable()
    {
        if (!FfmpegWebRtcOpusAudioEncoder.IsSupported || !FfmpegWebRtcOpusAudioDecoder.IsSupported)
        {
            return;
        }

        using var encoder = new FfmpegWebRtcOpusAudioEncoder();
        using var decoder = new FfmpegWebRtcOpusAudioDecoder();
        var format = new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2);

        var encodedPackets = new List<byte[]>();
        for (var frameIdx = 0; frameIdx < 6; frameIdx++)
        {
            var pcm = new short[960 * 2];
            for (var i = 0; i < 960; i++)
            {
                var t = (frameIdx * 960 + i) / 48000.0;
                var s = (short)(Math.Sin(2 * Math.PI * 440 * t) * 14000);
                pcm[i * 2] = s;
                pcm[i * 2 + 1] = s;
            }

            if (encoder.TryEncode(pcm, 48000, 2, format, out var payload, out var duration))
            {
                Assert.True(payload.Length > 0);
                Assert.Equal(960u, duration);
                encodedPackets.Add(payload);
            }
        }

        Assert.NotEmpty(encodedPackets);

        var decodedSampleCount = 0;
        var maxAmplitude = 0;
        foreach (var pkt in encodedPackets)
        {
            if (decoder.TryDecode(pkt, format, out var decoded, out var rate, out var ch))
            {
                Assert.Equal(48000, rate);
                Assert.True(ch is 1 or 2);
                decodedSampleCount += decoded.Length;
                foreach (var s in decoded)
                {
                    maxAmplitude = Math.Max(maxAmplitude, Math.Abs((int)s));
                }
            }
        }

        Assert.True(decodedSampleCount > 0);
        Assert.True(maxAmplitude > 1000, $"Expected audible decoded Opus signal, max amplitude was {maxAmplitude}.");
    }

    [Fact]
    public async Task OnDemandSnapshotPolicy_HasZeroIdleCacheAndCapturesFreshFrames()
    {
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = new NoOpVideoDecoder()
        });
        await player.OpenAsync(WebRtcSource.FromSdp(TestVideoOffer), new MediaOpenOptions
        {
            Video = new MediaVideoOptions { SnapshotPolicy = MediaSnapshotPolicy.OnDemand }
        });
        await player.PlayAsync();

        // Deliver a frame while nobody requested a snapshot: LatestSnapshot must stay null (zero idle retention).
        DeliverSolidBgraFrame(player, 16, 16, blue: 10);
        Assert.Null(player.LatestSnapshot);

        // Request snapshot on demand, then deliver frame with blue=42.
        var snapTask1 = player.CaptureSnapshotAsync().AsTask();
        DeliverSolidBgraFrame(player, 16, 16, blue: 42);
        var snap1 = await snapTask1;
        Assert.NotNull(snap1);
        Assert.Equal(42, snap1.Data.Span[0]);
        Assert.Null(player.LatestSnapshot);

        // Request a second snapshot on demand, deliver blue=99 -> must NOT return stale 42!
        var snapTask2 = player.CaptureSnapshotAsync().AsTask();
        DeliverSolidBgraFrame(player, 16, 16, blue: 99);
        var snap2 = await snapTask2;
        Assert.NotNull(snap2);
        Assert.Equal(99, snap2.Data.Span[0]);
    }

    [Fact]
    public async Task ReceiveOnlyPlayer_RejectsAudioTransmitAndAllocatesZeroInputResources()
    {
        var mockInput = new MockAudioInput();
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = new NoOpVideoDecoder(),
            AudioInput = mockInput
        });

        await player.OpenAsync(WebRtcSource.FromSdp(TestVideoOffer));
        Assert.Equal(WebRtcMediaDirection.ReceiveOnly, player.EffectiveAudioDirection);
        Assert.False(player.IsAudioTransmitting);
        Assert.Equal(0, mockInput.StartCount);

        await Assert.ThrowsAsync<InvalidOperationException>(() => player.StartAudioTransmitAsync().AsTask());
        Assert.False(player.SendAudioSamples(new short[160], 8000, 1));
        Assert.Equal(0, mockInput.StartCount);
    }

    [Fact]
    public async Task BidirectionalAudio_NegotiatesSendRecvAndLazilyStartsAndStopsAudioInput()
    {
        var mockInput = new MockAudioInput();
        var mockEncoder = new CountingAudioEncoder();
        string? capturedOfferSdp = null;

        using var remotePeer = new RTCPeerConnection(new RTCConfiguration());
        remotePeer.addTrack(new MediaStreamTrack(
            [new VideoFormat(VideoCodecsEnum.H264, 96)],
            MediaStreamStatusEnum.SendOnly));
        remotePeer.addTrack(new MediaStreamTrack(
            [new AudioFormat(AudioCodecsEnum.PCMA, 8)],
            MediaStreamStatusEnum.SendRecv));

        using var httpClient = new HttpClient(new DelegateHttpHandler(async req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                capturedOfferSdp = await req.Content!.ReadAsStringAsync();
                var setRes = remotePeer.setRemoteDescription(new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.offer,
                    sdp = capturedOfferSdp
                });
                Assert.Equal(SetDescriptionResultEnum.OK, setRes);
                var answer = remotePeer.createAnswer();
                await remotePeer.setLocalDescription(answer);
                var resp = new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(answer.sdp, Encoding.UTF8, "application/sdp")
                };
                resp.Headers.Location = new Uri("https://intercom.test/session/1");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            HttpClient = httpClient,
            VideoDecoder = new NoOpVideoDecoder(),
            AudioDirection = WebRtcMediaDirection.SendReceive,
            AudioInput = mockInput,
            AudioEncoder = mockEncoder
        });

        await player.OpenAsync(MediaSource.Parse("https://intercom.test/cam1/whep"));
        await player.PlayAsync();

        // SDP must advertise sendrecv for audio, and microphone MUST NOT start automatically!
        Assert.NotNull(capturedOfferSdp);
        Assert.Contains("a=sendrecv", capturedOfferSdp);
        Assert.Equal(WebRtcMediaDirection.SendReceive, player.EffectiveAudioDirection);
        Assert.False(player.IsAudioTransmitting);
        Assert.Equal(0, mockInput.StartCount);
        Assert.Equal(0, mockEncoder.EncodeCalls);

        // Push-to-talk start -> lazily activates microphone and encodes captured PCM
        await player.StartAudioTransmitAsync();
        Assert.True(player.IsAudioTransmitting);
        Assert.Equal(1, mockInput.StartCount);

        mockInput.Emit(new short[160]);
        Assert.Equal(1, mockEncoder.EncodeCalls);

        // Push-to-talk stop -> immediately stops microphone; subsequent samples do nothing
        await player.StopAudioTransmitAsync();
        Assert.False(player.IsAudioTransmitting);
        Assert.Equal(1, mockInput.StopCount);

        mockInput.Emit(new short[160]);
        Assert.Equal(1, mockEncoder.EncodeCalls);
    }

    [Fact]
    public async Task WhipEndpoint_AutomaticallyNegotiatesSendOnlyAndTerminatesSessionOnStop()
    {
        string? capturedOfferSdp = null;
        Uri? deletedSessionUri = null;

        using var ingestPeer = new RTCPeerConnection(new RTCConfiguration());
        ingestPeer.addTrack(new MediaStreamTrack(
            [new VideoFormat(VideoCodecsEnum.H264, 96)],
            MediaStreamStatusEnum.RecvOnly));
        ingestPeer.addTrack(new MediaStreamTrack(
            [new AudioFormat(AudioCodecsEnum.PCMA, 8)],
            MediaStreamStatusEnum.RecvOnly));

        using var httpClient = new HttpClient(new DelegateHttpHandler(async req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                capturedOfferSdp = await req.Content!.ReadAsStringAsync();
                Assert.Equal(SetDescriptionResultEnum.OK, ingestPeer.setRemoteDescription(new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.offer,
                    sdp = capturedOfferSdp
                }));
                var answer = ingestPeer.createAnswer();
                await ingestPeer.setLocalDescription(answer);
                var resp = new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(answer.sdp, Encoding.UTF8, "application/sdp")
                };
                resp.Headers.Location = new Uri("/whip/sessions/abc123", UriKind.Relative);
                return resp;
            }

            if (req.Method == HttpMethod.Delete)
            {
                deletedSessionUri = req.RequestUri;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            HttpClient = httpClient
        });

        await player.OpenAsync(MediaSource.Parse("https://ingest.test/live/whip"));
        await player.PlayAsync();

        Assert.Equal(WebRtcMediaDirection.SendOnly, player.EffectiveVideoDirection);
        Assert.Equal(WebRtcMediaDirection.SendOnly, player.EffectiveAudioDirection);
        Assert.NotNull(capturedOfferSdp);
        Assert.Contains("a=sendonly", capturedOfferSdp);

        await player.StopAsync();
        Assert.Equal(new Uri("https://ingest.test/whip/sessions/abc123"), deletedSessionUri);
    }

    [Fact]
    public void WebRtcStreamRecorder_RecordsCompressedFramesToMkvWhenFfmpegIsAvailable()
    {
        if (!WebRtcStreamRecorder.IsSupported)
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "FrameFlux_WebRtcRec_" + Guid.NewGuid().ToString("N"));
        try
        {
            var outputPath = Path.Combine(tempDir, "webrtc.mkv");
            var recorder = new WebRtcStreamRecorder(
                new MediaRecordingOptions { OutputPath = outputPath, IncludeAudio = false },
                () => (640, 360));

            // Minimal Annex-B H.264 SPS + PPS + IDR NAL sequence
            byte[] keyframePayload =
            [
                0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x1E, 0xD9, 0x00, 0xA0, 0x47, 0xFE, 0xB0, 0x11, 0x00, 0x00, 0x03, 0x00, 0x01, 0x00, 0x00, 0x03, 0x00, 0x3C, 0x0F, 0x16, 0x2D, 0x96,
                0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
                0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x00, 0x33, 0xFF
            ];
            byte[] deltaPayload = [0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x22, 0x11, 0x00, 0xFF];
            var h264Format = new VideoFormat(VideoCodecsEnum.H264, 96);

            // Feed non-keyframe first (should be skipped until keyframe arrives)
            recorder.TryEnqueueVideoFrame(1000, deltaPayload, h264Format);
            recorder.TryEnqueueVideoFrame(4000, keyframePayload, h264Format);
            recorder.TryEnqueueVideoFrame(7000, deltaPayload, h264Format);
            recorder.TryEnqueueVideoFrame(10000, deltaPayload, h264Format);

            var stats = recorder.Stop();
            Assert.False(stats.IsRecording);
            Assert.Equal(3, stats.VideoFramesWritten);
            Assert.True(stats.BytesWritten > 0);
            Assert.True(File.Exists(outputPath));
            var header = File.ReadAllBytes(outputPath);
            Assert.Equal([0x1A, 0x45, 0xDF, 0xA3], header[..4]); // EBML / Matroska signature
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void DeliverSolidBgraFrame(WebRtcMediaPlayer player, int width, int height, byte blue)
    {
        var stride = width * 4;
        var size = stride * height;
        var buffer = player.FrameBufferPool.Rent(size);
        unsafe
        {
            var ptr = (byte*)buffer;
            for (var i = 0; i < size; i += 4)
            {
                ptr[i] = blue;
                ptr[i + 1] = 128;
                ptr[i + 2] = 64;
                ptr[i + 3] = 255;
            }
        }

        var lease = new WebRtcMediaFrameLease(buffer, size, l => player.FrameBufferPool.Return(l.Buffer, l.Size));
        lease.ResetBgra(width, height, stride);
        player.DeliverFrame(lease);
    }

    private sealed class MockAudioInput : IWebRtcAudioInput
    {
        public bool IsSupported => true;
        public int SampleRate => 8000;
        public int Channels => 1;
        public bool IsCapturing { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

        public void Start()
        {
            IsCapturing = true;
            StartCount++;
        }

        public void Stop()
        {
            IsCapturing = false;
            StopCount++;
        }

        public void Emit(short[] pcm) => SamplesCaptured?.Invoke(this, pcm);

        public void Dispose() => Stop();
    }

    private sealed class CountingAudioEncoder : IWebRtcAudioEncoder
    {
        private readonly G711WebRtcAudioEncoder _inner = new();
        public int EncodeCalls { get; private set; }

        public bool CanEncode(AudioCodecsEnum codec) => _inner.CanEncode(codec);

        public bool TryEncode(
            ReadOnlySpan<short> pcmSamples,
            int sampleRate,
            int channels,
            AudioFormat targetFormat,
            out byte[] encodedPayload,
            out uint durationRtpUnits)
        {
            EncodeCalls++;
            return _inner.TryEncode(pcmSamples, sampleRate, channels, targetFormat, out encodedPayload, out durationRtpUnits);
        }

        public void Reset() => _inner.Reset();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class NoOpVideoDecoder : IWebRtcVideoDecoder
    {
        public MediaVideoDecodingPolicy DecodingPolicy { get; set; } = MediaVideoDecodingPolicy.SoftwareOnly;
        public bool IsHardwareAccelerated => false;
        public bool CanOutputD3D11Texture { get; set; }
        public bool CanDecode(VideoFormat format) => true;
        public bool TryDecode(ReadOnlySpan<byte> encodedPayload, VideoFormat format, WebRtcFrameBufferPool pool, out WebRtcMediaFrameLease? decodedFrame)
        {
            decodedFrame = null;
            return false;
        }
        public void Dispose() { }
    }
}
