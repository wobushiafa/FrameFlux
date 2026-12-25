using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using FrameFlux;
using FrameFlux.WebRtc;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class WebRtcMediaPlayerTests
{
    private const string TestVideoOffer = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Test\r\nt=0 0\r\na=ice-ufrag:test\r\na=ice-pwd:testpassword123456789012345\r\na=fingerprint:sha-256 00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=setup:actpass\r\na=rtpmap:96 H264/90000\r\na=sendonly\r\n";

    [Fact]
    public async Task OpenAsync_RejectsInvalidRemoteSdpAndReleasesPeerConnection()
    {
        await using var player = new WebRtcMediaPlayer();
        var invalidOffer = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Test\r\nt=0 0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=rtpmap:96 H264/90000\r\na=sendonly\r\n";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            player.OpenAsync(WebRtcSource.FromSdp(invalidOffer)).AsTask());
        Assert.Equal(MediaPlaybackState.Faulted, player.State);
        Assert.Null(player.PeerConnection);

        await player.OpenAsync(WebRtcSource.FromSdp(TestVideoOffer));
        Assert.Equal(MediaPlaybackState.Ready, player.State);
    }

    [Fact]
    public async Task OpenAsync_RejectsHardwareRequiredWhenDecoderHasNoHardwareSupport()
    {
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = new DefaultWebRtcVideoDecoder()
        });

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.OpenAsync(WebRtcSource.FromSdp(TestVideoOffer), new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.HardwareRequired
                }
            }).AsTask());
        Assert.Equal(MediaPlaybackState.Faulted, player.State);
        Assert.Null(player.PeerConnection);
    }

    [Fact]
    public async Task OpenAsync_ReportsMissingVideoDecoderBeforeNegotiation()
    {
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = new DefaultWebRtcVideoDecoder()
        });
        MediaPlaybackError? reportedError = null;
        player.Error += (_, args) => reportedError = args.Error;

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            player.OpenAsync(WebRtcSource.FromSdp(TestVideoOffer)).AsTask());

        Assert.Contains("FFmpeg", exception.Message);
        Assert.NotNull(reportedError);
        Assert.Contains("FFmpeg", reportedError.Message);
        Assert.Equal(MediaPlaybackState.Faulted, player.State);
        Assert.Null(player.PeerConnection);
    }

    [Fact]
    public async Task Factory_CreatesValidPlayer()
    {
        var factory = new WebRtcMediaPlayerFactory();
        await using var player = factory.Create();

        Assert.NotNull(player);
        Assert.IsType<WebRtcMediaPlayer>(player);
        Assert.NotNull(WebRtcMediaPlayerFactory.Instance);
    }

    [ExternalFact]
    [Trait("Category", "Integration")]
    public async Task RealGo2Rtc_Test()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockMediaVideoOutput(MediaPixelFormat.Bgra32);
        player.VideoOutput = mockOutput;

        var receivedFrames = 0;
        var lastW = 0;
        var lastH = 0;
        var receivedAudioChunks = 0;
        var frameArrivalTimes = new List<TimeSpan>();
        var frameTimingSync = new object();
        var frameTimer = System.Diagnostics.Stopwatch.StartNew();

        player.FrameReceived += (_, f) =>
        {
            Interlocked.Increment(ref receivedFrames);
            lastW = f.Width;
            lastH = f.Height;
            lock (frameTimingSync)
            {
                frameArrivalTimes.Add(frameTimer.Elapsed);
            }
        };

        player.AudioSamplesReceived += (_, _) =>
        {
            Interlocked.Increment(ref receivedAudioChunks);
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var source = MediaSource.Parse(Environment.GetEnvironmentVariable("FRAMEFLUX_GO2RTC_URL")!);
        var options = new MediaOpenOptions
        {
            Video = new MediaVideoOptions
            {
                DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
            }
        };
        await player.OpenAsync(source, options);
        var openDuration = sw.ElapsedMilliseconds;

        // Verify WebSocket signaling handshake completes in under 3 seconds (was 12+ seconds previously)
        Assert.True(openDuration < 3000, $"OpenAsync should complete rapidly, took {openDuration}ms");

        await player.PlayAsync();
        Assert.True(player.State is MediaPlaybackState.Buffering or MediaPlaybackState.Playing);

        await Task.Delay(5000);
        Assert.Equal(MediaPlaybackState.Playing, player.State);

        await player.StopAsync();
        Assert.Equal(MediaPlaybackState.Stopped, player.State);

        Assert.True(mockOutput.PresentedFrameCount > 0);
        Assert.True(receivedFrames >= 10, $"Expected continuous video, got only {receivedFrames} frames in 5 seconds");
        TimeSpan maximumFrameGap;
        lock (frameTimingSync)
        {
            maximumFrameGap = frameArrivalTimes.Count < 2
                ? TimeSpan.MaxValue
                : frameArrivalTimes.Zip(frameArrivalTimes.Skip(1), (previous, current) => current - previous).Max();
        }
        Assert.True(
            maximumFrameGap < TimeSpan.FromMilliseconds(1500),
            $"Expected continuous video callbacks, maximum frame gap was {maximumFrameGap.TotalMilliseconds:F0}ms");
        Assert.True(lastW > 0);
        Assert.True(lastH > 0);
        // Verify live audio frames received and decoded
        Assert.True(receivedAudioChunks > 0, $"Expected audio chunks, got {receivedAudioChunks}");
    }

    [ExternalFact]
    [Trait("Category", "Integration")]
    public async Task RealGo2Rtc_HardwareRequired_D3D11_LiveTest()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockGpuVideoOutput(acceptFrames: true);
        player.VideoOutput = mockOutput;

        var source = MediaSource.Parse(Environment.GetEnvironmentVariable("FRAMEFLUX_GO2RTC_URL")!);
        var options = new MediaOpenOptions
        {
            Video = new MediaVideoOptions
            {
                DecodingPolicy = MediaVideoDecodingPolicy.HardwareRequired
            }
        };

        await player.OpenAsync(source, options);
        await player.PlayAsync();

        await Task.Delay(5000);

        Assert.True(mockOutput.PresentedFrameCount > 0, $"Expected presented D3D11 frames > 0, got {mockOutput.PresentedFrameCount}");

        await player.StopAsync();
    }

    [Fact]
    public void RTCPFeedback_Nack_Serialization_Succeeds()
    {
        var nack = new RTCPFeedback(12345u, 67890u, RTCPFeedbackTypesEnum.NACK, (ushort)42, (ushort)0);
        var bytes = nack.GetBytes();
        Assert.NotNull(bytes);
        Assert.Equal(16, bytes.Length);
        Assert.Equal(0x81, bytes[0]); // Version 2, FMT=1
        Assert.Equal(205, bytes[1]);  // Payload Type 205 (RTPFB)
    }

    [Fact]
    public void Go2RtcSignalingMessage_UsesSourceGeneratedJsonMetadata()
    {
        var message = new Go2RtcWebSocketSignaling.Go2RtcSignalingMessage
        {
            Type = "webrtc/offer",
            Value = "v=0"
        };

        var json = JsonSerializer.Serialize(
            message,
            WebRtcJsonSerializerContext.Default.Go2RtcSignalingMessage);
        var roundTrip = JsonSerializer.Deserialize(
            json,
            WebRtcJsonSerializerContext.Default.Go2RtcSignalingMessage);

        Assert.Equal("{\"type\":\"webrtc/offer\",\"value\":\"v=0\"}", json);
        Assert.NotNull(roundTrip);
        Assert.Equal(message.Type, roundTrip.Type);
        Assert.Equal(message.Value, roundTrip.Value);
    }

    [Fact]
    public void WebRtcRtpLossDetector_SequentialPackets_NoNackGenerated()
    {
        var nacks = new List<RTCPFeedback>();
        var pliCount = 0;
        var detector = new WebRtcRtpLossDetector(nacks.Add, () => pliCount++);

        Assert.False(detector.ProcessRtpPacket(100, 200, 1));
        Assert.False(detector.ProcessRtpPacket(100, 200, 2));
        Assert.False(detector.ProcessRtpPacket(100, 200, 3));
        Assert.False(detector.ProcessRtpPacket(100, 200, 4));

        Assert.Empty(nacks);
        Assert.Equal(0, pliCount);
        Assert.Equal(4, detector.PacketCount);
        Assert.Equal(0, detector.LostPacketCount);
    }

    [Fact]
    public void WebRtcRtpLossDetector_GapDetected_GeneratesNack()
    {
        var nacks = new List<RTCPFeedback>();
        var pliCount = 0;
        var detector = new WebRtcRtpLossDetector(nacks.Add, () => pliCount++);

        Assert.False(detector.ProcessRtpPacket(100, 200, 10));
        // Gap: 11, 12, 13 are missing!
        Assert.True(detector.ProcessRtpPacket(100, 200, 14));

        Assert.Single(nacks);
        Assert.Equal(3, detector.LostPacketCount);
        Assert.Equal(1, pliCount);
    }

    [Fact]
    public void WebRtcRtpLossDetector_LargeGap_RequestsKeyFrameRateLimited()
    {
        var nacks = new List<RTCPFeedback>();
        var pliCount = 0;
        var detector = new WebRtcRtpLossDetector(nacks.Add, () => pliCount++)
        {
            MinPliIntervalMs = 50
        };

        detector.ProcessRtpPacket(100, 200, 10);
        // Huge gap of 15 missing packets:
        detector.ProcessRtpPacket(100, 200, 26);

        Assert.NotEmpty(nacks);
        Assert.Equal(1, pliCount);

        // Immediate subsequent call within interval is rate-limited
        detector.RequestKeyFrameRateLimited();
        Assert.Equal(1, pliCount);
    }

    [Fact]
    public void WebRtcRtpLossDetector_LateRetransmission_DoesNotReportNewDamage()
    {
        var detector = new WebRtcRtpLossDetector(_ => { }, () => { });

        Assert.False(detector.ProcessRtpPacket(100, 200, 10));
        Assert.True(detector.ProcessRtpPacket(100, 200, 12));
        Assert.False(detector.ProcessRtpPacket(100, 200, 11));
        Assert.Equal(1, detector.LostPacketCount);
    }

    [Fact]
    public void WebRtcRtpLossDetector_SsrcChangeStartsFreshSequence()
    {
        var nacks = new List<RTCPFeedback>();
        var pliCount = 0;
        var detector = new WebRtcRtpLossDetector(nacks.Add, () => pliCount++);

        Assert.False(detector.ProcessRtpPacket(100, 200, 40000));
        Assert.False(detector.ProcessRtpPacket(100, 200, 40001));
        Assert.False(detector.ProcessRtpPacket(100, 300, 10));
        Assert.False(detector.ProcessRtpPacket(100, 300, 11));

        Assert.Empty(nacks);
        Assert.Equal(0, pliCount);
        Assert.Equal(0, detector.LostPacketCount);
    }

    [Fact]
    public void WebRtcRtpLossDetector_SequenceWrapAroundIsSequential()
    {
        var nacks = new List<RTCPFeedback>();
        var detector = new WebRtcRtpLossDetector(nacks.Add, () => { });

        Assert.False(detector.ProcessRtpPacket(100, 200, ushort.MaxValue));
        Assert.False(detector.ProcessRtpPacket(100, 200, 0));

        Assert.Empty(nacks);
        Assert.Equal(0, detector.LostPacketCount);
    }

    [Fact]
    public void EncodedFrameGate_DropsFrameWhoseRtpTimestampHadPacketLoss()
    {
        var gate = new WebRtcEncodedFrameGate();
        var endpoint = new IPEndPoint(IPAddress.Loopback, 5004);
        var format = new VideoFormat(VideoCodecsEnum.H264, 96);
        var frame = new WebRtcEncodedFrame(endpoint, 1234, [1, 2, 3], format);

        Assert.Null(gate.CompletePacket(1234, isMarker: false, packetLossDetected: true));
        gate.Queue(frame);

        Assert.Null(gate.CompletePacket(1234, isMarker: true, packetLossDetected: false));
    }

    [Fact]
    public void EncodedFrameGate_DoesNotEvictDamageMarkerForPendingFrame()
    {
        var gate = new WebRtcEncodedFrameGate();
        var pending = new WebRtcEncodedFrame(
            new IPEndPoint(IPAddress.Loopback, 5004),
            1,
            [1, 2, 3],
            new VideoFormat(VideoCodecsEnum.H264, 96));

        gate.Queue(pending);
        Assert.Null(gate.CompletePacket(1, isMarker: false, packetLossDetected: true));

        for (uint timestamp = 2; timestamp <= 40; timestamp++)
        {
            Assert.Null(gate.CompletePacket(timestamp, isMarker: false, packetLossDetected: true));
        }

        Assert.Null(gate.CompletePacket(1, isMarker: true, packetLossDetected: false));
    }

    [Fact]
    public void EncodedFrameGate_ReleasesCompleteFrameAtMarkerPacket()
    {
        var gate = new WebRtcEncodedFrameGate();
        var endpoint = new IPEndPoint(IPAddress.Loopback, 5004);
        var format = new VideoFormat(VideoCodecsEnum.H264, 96);
        var frame = new WebRtcEncodedFrame(endpoint, 5678, [1, 2, 3], format);

        gate.Queue(frame);

        var completed = gate.CompletePacket(5678, isMarker: true, packetLossDetected: false);
        Assert.Equal(frame, completed);
    }

    [Theory]
    [InlineData(VideoCodecsEnum.H264, new byte[] { 0, 0, 0, 1, 0x67, 1, 2, 0, 0, 1, 0x65, 3, 4 })]
    [InlineData(VideoCodecsEnum.H265, new byte[] { 0, 0, 1, 0x40, 1, 2, 0, 0, 1, 0x26, 3, 4 })]
    public void IsKeyFrame_FindsRecoveryNalAfterParameterSets(VideoCodecsEnum codec, byte[] payload)
    {
        Assert.True(WebRtcMediaPlayer.IsKeyFrame(payload, codec));
    }

    [Fact]
    public async Task Player_KeyFrameDecodeDelay_DoesNotDropFollowingDeltaFrame()
    {
        var decoder = new DeferredOutputVideoDecoder();
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            VideoDecoder = decoder
        });

        player.GetType()
            .GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(player, MediaPlaybackState.Playing);
        await player.VideoSink.StartVideoSink();

        var endpoint = new IPEndPoint(IPAddress.Loopback, 5004);
        var format = new VideoFormat(VideoCodecsEnum.H264, 96);
        player.VideoSink.GotVideoFrame(endpoint, 1, [0, 0, 0, 1, 0x65, 1, 2], format);
        player.VideoSink.GotVideoFrame(endpoint, 2, [0, 0, 0, 1, 0x41, 3, 4], format);

        Assert.Equal(2, decoder.DecodeCallCount);
    }

    [Fact]
    public void G711Decoder_DecodesAlawAndUlaw_Correctly()
    {
        byte[] alaw = [0x55, 0x00, 0xFF, 0x7F, 0xD5];
        Span<short> pcmA = stackalloc short[alaw.Length];
        G711Decoder.DecodeAlaw(alaw, pcmA);
        Assert.Equal(-8, pcmA[0]); // 0x55 in A-law represents the negative zero step (-8)
        Assert.Equal(8, pcmA[4]);  // 0xD5 in A-law represents the positive zero step (+8)

        byte[] ulaw = [0xFF, 0x7F, 0x00];
        Span<short> pcmU = stackalloc short[ulaw.Length];
        G711Decoder.DecodeUlaw(ulaw, pcmU);
        Assert.Equal(0, pcmU[0]); // 0xFF in mu-law represents 0
    }

    [Fact]
    public void AudioOutput_Lifecycle_Succeeds()
    {
        using var output = new WebRtcWaveOutAudioOutput();
        output.EnsureFormat(8000, 1);
        output.SetVolume(0.8, false);

        short[] samples = [0, 100, 200, 300, 0, -100, -200, -300];
        output.WriteSamples(samples);
        output.Pause();
        output.Resume();
        output.Reset();
    }

    [Fact]
    public async Task Player_ForwardsVolumeAndMuteToAudioOutput()
    {
        var audioOutput = new TrackingWebRtcAudioOutput();
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            AudioOutput = audioOutput
        });

        player.Volume = 0.25;
        player.IsMuted = true;

        Assert.Equal(0.25, audioOutput.Volume);
        Assert.True(audioOutput.IsMuted);
    }

    [Fact]
    public void AudioOutput_SustainedWritesAndVolumeChanges_DoNotFail()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var output = new WebRtcWaveOutAudioOutput();
        output.EnsureFormat(8000, 1);
        var silence = new short[160];

        for (var index = 0; index < 20000; index++)
        {
            if (index % 100 == 0)
            {
                output.SetVolume((index % 500) / 500d, index % 400 == 0);
            }

            output.WriteSamples(silence);
        }

        output.Reset();
    }
    [ExternalFact]
    [Trait("Category", "Integration")]
    public async Task Test_KeyFrame_And_Sdp_Enhancement()
    {
        await using var player = new WebRtcMediaPlayer();
        var source = MediaSource.Parse(Environment.GetEnvironmentVariable("FRAMEFLUX_GO2RTC_URL")!);
        await player.OpenAsync(source);
        Assert.Equal(MediaPlaybackState.Ready, player.State);

        await player.PlayAsync();
        Assert.True(player.State is MediaPlaybackState.Buffering or MediaPlaybackState.Playing);

        player.RequestKeyFrame();
        await Task.Delay(1000);
        await player.StopAsync();
    }

    [ExternalFact]
    [Trait("Category", "Integration")]
    public async Task Test_Go2Rtc_WebSocket_Signaling()
    {
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var source = MediaSource.Parse(Environment.GetEnvironmentVariable("FRAMEFLUX_GO2RTC_URL")!);
        var endpoint = WebRtcEndpointResolver.Resolve(source).EndpointUri!;
        await ws.ConnectAsync(endpoint, cts.Token);
        Assert.Equal(System.Net.WebSockets.WebSocketState.Open, ws.State);
    }

    [Fact]
    public async Task Player_HasExpectedCapabilitiesAndRejectsUnsupportedControls()
    {
        await using var player = new WebRtcMediaPlayer();

        Assert.Equal(MediaPlaybackState.Idle, player.State);
        Assert.True(player.Capabilities.IsLive);
        Assert.False(player.Capabilities.CanPause);
        Assert.False(player.Capabilities.CanSeek);
        Assert.False(player.Capabilities.CanChangePlaybackRate);
        Assert.True(player.Capabilities.CanCaptureSnapshots);
        Assert.Null(player.Duration);
        Assert.Equal(1d, player.PlaybackRate);

        Assert.Throws<NotSupportedException>(() => player.PlaybackRate = 1.5d);
        player.PlaybackRate = 1.0d;
        Assert.Equal(1.0d, player.PlaybackRate);

        player.Volume = 0.75d;
        Assert.Equal(0.75d, player.Volume);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = 1.5d);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = -0.5d);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Volume = double.NaN);
        Assert.Equal(0.75d, player.Volume);

        player.IsMuted = true;
        Assert.True(player.IsMuted);

        await Assert.ThrowsAsync<NotSupportedException>(() => player.PauseAsync().AsTask());
        await Assert.ThrowsAsync<NotSupportedException>(() => player.SeekAsync(TimeSpan.FromSeconds(5)).AsTask());
    }

    [Fact]
    public void EndpointResolver_ParsesVariousUriFormats()
    {
        // 1. webrtc://
        var webrtcSource = MediaSource.Parse("webrtc://live.camera.internal/live/cam1");
        var webrtcResolved = WebRtcEndpointResolver.Resolve(webrtcSource);
        Assert.Equal(WebRtcEndpointKind.Whep, webrtcResolved.Kind);
        Assert.NotNull(webrtcResolved.EndpointUri);
        Assert.Equal("http", webrtcResolved.EndpointUri.Scheme);
        Assert.Equal("live.camera.internal", webrtcResolved.EndpointUri.Host);

        // 2. HTTP WHEP
        var whepSource = MediaSource.Parse("http://127.0.0.1:8889/mystream/whep");
        var whepResolved = WebRtcEndpointResolver.Resolve(whepSource);
        Assert.Equal(WebRtcEndpointKind.Whep, whepResolved.Kind);
        Assert.Equal(whepSource.Uri, whepResolved.EndpointUri);

        // 3. HTTPS WHIP
        var whipSource = MediaSource.Parse("https://127.0.0.1:8889/mystream/whip");
        var whipResolved = WebRtcEndpointResolver.Resolve(whipSource);
        Assert.Equal(WebRtcEndpointKind.Whip, whipResolved.Kind);
        Assert.Equal(whipSource.Uri, whipResolved.EndpointUri);

        // 4. JSON Config Data URI
        var jsonConfig = "{\"sdp\":\"v=0\\r\\no=- 1 1 IN IP4 127.0.0.1\\r\\n\",\"type\":\"offer\",\"iceServers\":[{\"urls\":\"stun:custom.stun:3478\"}]}";
        var dataUriSource = WebRtcSource.FromJson(jsonConfig);
        var dataResolved = WebRtcEndpointResolver.Resolve(dataUriSource);
        Assert.Equal(WebRtcEndpointKind.JsonConfig, dataResolved.Kind);
        Assert.Contains("v=0", dataResolved.RawSdp);
        Assert.Contains(dataResolved.IceServers, s => s.urls == "stun:custom.stun:3478");

        // 5. Raw SDP string via WebRtcSource
        var rawSdpSource = WebRtcSource.FromSdp("v=0\r\no=- 2 2 IN IP4 127.0.0.1\r\ns=Test\r\nt=0 0\r\n");
        var sdpResolved = WebRtcEndpointResolver.Resolve(rawSdpSource);
        Assert.Equal(WebRtcEndpointKind.DirectSdp, sdpResolved.Kind);
        Assert.Contains("v=0", sdpResolved.RawSdp);

        // 6. go2rtc web page -> WebSocket
        var go2rtcWeb = MediaSource.Parse("http://diaofanle.com:52004/stream.html?src=cam_009_main");
        var go2rtcResolved = WebRtcEndpointResolver.Resolve(go2rtcWeb);
        Assert.Equal(WebRtcEndpointKind.Go2RtcWebSocket, go2rtcResolved.Kind);
        Assert.Equal("ws", go2rtcResolved.EndpointUri!.Scheme);
        Assert.Equal("/api/ws", go2rtcResolved.EndpointUri.AbsolutePath);

        // 7. Direct ws:// scheme
        var directWs = MediaSource.Parse("ws://127.0.0.1:1984/api/ws?src=test");
        var directWsResolved = WebRtcEndpointResolver.Resolve(directWs);
        Assert.Equal(WebRtcEndpointKind.Go2RtcWebSocket, directWsResolved.Kind);
    }

    [Fact]
    public void FrameBufferPool_RecyclesUnmanagedMemoryWithoutLeaks()
    {
        using var pool = new WebRtcFrameBufferPool(maximumBufferCount: 4, maximumRetainedBytes: 1024 * 1024);

        var size = 4096;
        var buf1 = pool.Rent(size);
        Assert.NotEqual(IntPtr.Zero, buf1);
        Assert.Equal(0, pool.RetainedBufferCount);

        pool.Return(buf1, size);
        Assert.Equal(1, pool.RetainedBufferCount);
        Assert.Equal(size, pool.RetainedBytes);

        var buf2 = pool.Rent(size);
        Assert.Equal(buf1, buf2); // Reused same buffer
        Assert.Equal(0, pool.RetainedBufferCount);

        pool.Return(buf2, size);
        Assert.Equal(1, pool.RetainedBufferCount);
    }

    [Fact]
    public void MediaFrameLease_ExposesCorrectPlanesAndDisposesBackToPool()
    {
        var returned = false;
        var size = 1920 * 1080 * 4;
        var rawMem = Marshal.AllocHGlobal(size);

        try
        {
            var lease = new WebRtcMediaFrameLease(rawMem, size, l =>
            {
                returned = true;
            });

            lease.ResetBgra(1920, 1080, 1920 * 4);
            Assert.Equal(MediaPixelFormat.Bgra32, lease.PixelFormat);
            Assert.Equal(MediaFrameStorageKind.CpuMemory, lease.StorageKind);
            Assert.True(lease.TryGetCpuBuffer(out var cpuBuf));
            Assert.Equal(rawMem, cpuBuf.Plane0);
            Assert.Equal(1920 * 4, cpuBuf.Plane0Stride);
            Assert.Equal(IntPtr.Zero, cpuBuf.Plane1);

            lease.Dispose();
            Assert.True(returned);
            Assert.True(lease.IsDisposed);
            Assert.False(lease.TryGetCpuBuffer(out _));
        }
        finally
        {
            Marshal.FreeHGlobal(rawMem);
        }
    }

    [Fact]
    public void PixelConverter_ConvertsYuv420PToBgraCorrectly()
    {
        var width = 4;
        var height = 4;
        var yStride = 4;
        var uvStride = 2;
        var bgraStride = width * 4;

        var ySize = yStride * height;
        var uvSize = uvStride * (height / 2);
        var yuvSize = ySize + uvSize * 2;
        var bgraSize = bgraStride * height;

        var yuvMem = Marshal.AllocHGlobal(yuvSize);
        var bgraMem = Marshal.AllocHGlobal(bgraSize);

        try
        {
            // Fill Y with 255 (white), U and V with 128 (neutral)
            unsafe
            {
                var ptr = (byte*)yuvMem;
                for (var i = 0; i < ySize; i++) ptr[i] = 235; // Studio white
                for (var i = ySize; i < yuvSize; i++) ptr[i] = 128;
            }

            var uPlane = yuvMem + ySize;
            var vPlane = yuvMem + ySize + uvSize;

            WebRtcPixelConverter.Yuv420PToBgra32(
                yuvMem, yStride,
                uPlane, uvStride,
                vPlane, uvStride,
                bgraMem, width, height, bgraStride);

            unsafe
            {
                var bgra = (byte*)bgraMem;
                // B, G, R, A
                Assert.True(bgra[0] >= 200); // Blue
                Assert.True(bgra[1] >= 200); // Green
                Assert.True(bgra[2] >= 200); // Red
                Assert.Equal(255, bgra[3]);  // Alpha
            }
        }
        finally
        {
            Marshal.FreeHGlobal(yuvMem);
            Marshal.FreeHGlobal(bgraMem);
        }
    }

    [Fact]
    public async Task Player_DeliversBgraFrameDirectlyToVideoOutput()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockMediaVideoOutput(supportedFormat: MediaPixelFormat.Bgra32);
        player.VideoOutput = mockOutput;

        var states = new List<MediaPlaybackState>();
        player.StateChanged += (_, e) => states.Add(e.NewState);

        MediaVideoFrame? receivedFrame = null;
        player.FrameReceived += (_, f) => receivedFrame = f;

        // Open with local SDP description
        var sdp = TestVideoOffer;
        await player.OpenAsync(WebRtcSource.FromSdp(sdp), new MediaOpenOptions
        {
            Video = new MediaVideoOptions
            {
                SnapshotPolicy = MediaSnapshotPolicy.KeepLatestFrame
            }
        });

        Assert.Equal(MediaPlaybackState.Ready, player.State);

        await player.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, player.State);

        // Manually feed a BGRA frame
        var width = 64;
        var height = 64;
        var stride = width * 4;
        var size = stride * height;
        var buffer = player.FrameBufferPool.Rent(size);
        var lease = new WebRtcMediaFrameLease(buffer, size, l => player.FrameBufferPool.Return(l.Buffer, l.Size));
        lease.ResetBgra(width, height, stride);

        player.DeliverFrame(lease);

        Assert.Equal(MediaPlaybackState.Playing, player.State);
        Assert.Equal(1, mockOutput.PresentedFrameCount);
        Assert.NotNull(receivedFrame);
        Assert.Equal(MediaPixelFormat.Bgra32, receivedFrame.PixelFormat);
        Assert.Equal(width, receivedFrame.Width);

        // Snapshot capture verification
        var snapshot = await player.CaptureSnapshotAsync();
        Assert.NotNull(snapshot);
        Assert.Equal(width, snapshot.Width);

        await player.StopAsync();
        Assert.Equal(MediaPlaybackState.Stopped, player.State);
    }

    [Fact]
    public async Task Player_AutoConvertsYuv420PToBgraWhenOutputOnlySupportsBgra()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockMediaVideoOutput(supportedFormat: MediaPixelFormat.Bgra32);
        player.VideoOutput = mockOutput;

        var sdp = TestVideoOffer;
        await player.OpenAsync(WebRtcSource.FromSdp(sdp));
        await player.PlayAsync();

        // Feed YUV420P frame
        var width = 32;
        var height = 32;
        var yStride = 32;
        var uvStride = 16;
        var totalSize = width * height * 3 / 2;

        var buffer = player.FrameBufferPool.Rent(totalSize);
        var lease = new WebRtcMediaFrameLease(buffer, totalSize, l => player.FrameBufferPool.Return(l.Buffer, l.Size));
        lease.ResetYuv420P(width, height, yStride, uvStride);

        player.DeliverFrame(lease);

        // Output should have received a converted BGRA frame!
        Assert.Equal(1, mockOutput.PresentedFrameCount);
        Assert.Equal(MediaPixelFormat.Bgra32, mockOutput.LastPresentedFormat);
    }

    [Fact]
    public async Task VideoSink_DeliversSamplesViaDirectApi()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockMediaVideoOutput(supportedFormat: MediaPixelFormat.Bgra32);
        player.VideoOutput = mockOutput;

        var sdp = TestVideoOffer;
        await player.OpenAsync(WebRtcSource.FromSdp(sdp));
        await player.PlayAsync();

        var sample = new byte[64 * 64 * 4];
        player.VideoSink.DeliverDecodedSample(sample, 64, 64, 64 * 4, VideoPixelFormatsEnum.Bgra);

        Assert.Equal(1, mockOutput.PresentedFrameCount);
    }

    [Fact]
    public async Task Player_DisposesFrameWhenOutputRejectsOrMissing()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockOutput = new MockMediaVideoOutput(supportedFormat: MediaPixelFormat.Bgra32, acceptFrames: false);
        player.VideoOutput = mockOutput;

        var sdp = TestVideoOffer;
        await player.OpenAsync(WebRtcSource.FromSdp(sdp));
        await player.PlayAsync();

        var leaseDisposed = false;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            var lease = new WebRtcMediaFrameLease(buffer, 256, _ => leaseDisposed = true);
            lease.ResetBgra(8, 8, 32);

            player.DeliverFrame(lease);

            // Mock rejected it, player must have disposed the lease!
            Assert.True(leaseDisposed);
            Assert.Equal(1, mockOutput.PresentedFrameCount);

            // Now test when VideoOutput is null
            player.VideoOutput = null;
            var leaseDisposed2 = false;
            var lease2 = new WebRtcMediaFrameLease(buffer, 256, _ => leaseDisposed2 = true);
            lease2.ResetBgra(8, 8, 32);

            player.DeliverFrame(lease2);
            Assert.True(leaseDisposed2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void PixelConverter_ConvertsNv12ToBgraCorrectly()
    {
        var width = 4;
        var height = 4;
        var yStride = 4;
        var uvStride = 4;
        var bgraStride = width * 4;

        var ySize = yStride * height;
        var uvSize = uvStride * (height / 2);
        var totalSize = ySize + uvSize;
        var bgraSize = bgraStride * height;

        var nv12Mem = Marshal.AllocHGlobal(totalSize);
        var bgraMem = Marshal.AllocHGlobal(bgraSize);

        try
        {
            unsafe
            {
                var ptr = (byte*)nv12Mem;
                for (var i = 0; i < ySize; i++) ptr[i] = 235; // Studio white
                for (var i = ySize; i < totalSize; i++) ptr[i] = 128; // U and V neutral
            }

            var uvPlane = nv12Mem + ySize;

            WebRtcPixelConverter.Nv12ToBgra32(
                nv12Mem, yStride,
                uvPlane, uvStride,
                bgraMem, width, height, bgraStride);

            unsafe
            {
                var bgra = (byte*)bgraMem;
                Assert.True(bgra[0] >= 200); // Blue
                Assert.True(bgra[1] >= 200); // Green
                Assert.True(bgra[2] >= 200); // Red
                Assert.Equal(255, bgra[3]);  // Alpha
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nv12Mem);
            Marshal.FreeHGlobal(bgraMem);
        }
    }

    [Fact]
    public void PixelConverter_ConvertsRgbAndRgbaToBgraCorrectly()
    {
        var width = 2;
        var height = 2;
        var rgbMem = Marshal.AllocHGlobal(width * height * 3);
        var rgbaMem = Marshal.AllocHGlobal(width * height * 4);
        var bgraMem = Marshal.AllocHGlobal(width * height * 4);

        try
        {
            unsafe
            {
                var rgb = (byte*)rgbMem;
                // Red pixel: R=255, G=0, B=0
                rgb[0] = 255; rgb[1] = 0; rgb[2] = 0;

                var rgba = (byte*)rgbaMem;
                // Green pixel: R=0, G=255, B=0, A=255
                rgba[0] = 0; rgba[1] = 255; rgba[2] = 0; rgba[3] = 255;
            }

            // Test RGB24 -> BGRA32
            WebRtcPixelConverter.Rgb24ToBgra32(rgbMem, width * 3, bgraMem, width, height, width * 4);
            unsafe
            {
                var bgra = (byte*)bgraMem;
                Assert.Equal(0, bgra[0]);   // Blue
                Assert.Equal(0, bgra[1]);   // Green
                Assert.Equal(255, bgra[2]); // Red
                Assert.Equal(255, bgra[3]); // Alpha
            }

            // Test RGBA32 -> BGRA32
            WebRtcPixelConverter.Rgba32ToBgra32(rgbaMem, width * 4, bgraMem, width, height, width * 4);
            unsafe
            {
                var bgra = (byte*)bgraMem;
                Assert.Equal(0, bgra[0]);   // Blue
                Assert.Equal(255, bgra[1]); // Green
                Assert.Equal(0, bgra[2]);   // Red
                Assert.Equal(255, bgra[3]); // Alpha
            }
        }
        finally
        {
            Marshal.FreeHGlobal(rgbMem);
            Marshal.FreeHGlobal(rgbaMem);
            Marshal.FreeHGlobal(bgraMem);
        }
    }

    [Fact]
    public void DefaultWebRtcVideoDecoder_ChecksFormats()
    {
        using var decoder = new DefaultWebRtcVideoDecoder();
        Assert.False(decoder.CanDecode(new VideoFormat(VideoCodecsEnum.JPEG, 26)));
        Assert.False(decoder.CanDecode(new VideoFormat(VideoCodecsEnum.H264, 96)));
        Assert.False(decoder.CanDecode(new VideoFormat(VideoCodecsEnum.VP8, 97)));

        using var pool = new WebRtcFrameBufferPool();
        var emptyResult = decoder.TryDecode(ReadOnlySpan<byte>.Empty, new VideoFormat(VideoCodecsEnum.JPEG, 26), pool, out _);
        Assert.False(emptyResult);
        Assert.False(decoder.TryDecode([0xFF, 0xD8, 0xFF, 0xD9], new VideoFormat(VideoCodecsEnum.JPEG, 26), pool, out _));
    }

    [Fact]
    public void FfmpegWebRtcVideoDecoder_DecodingPolicy_Respected()
    {
        if (!FfmpegWebRtcVideoDecoder.IsSupported) return;

        using var decoder = new FfmpegWebRtcVideoDecoder
        {
            DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
        };
        Assert.Equal(MediaVideoDecodingPolicy.SoftwareOnly, decoder.DecodingPolicy);
        Assert.False(decoder.IsHardwareAccelerated);

        decoder.DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred;
        Assert.Equal(MediaVideoDecodingPolicy.HardwarePreferred, decoder.DecodingPolicy);
    }

    [Fact]
    public void WebRtcPixelConverter_Guarantees_Opaque_Alpha()
    {
        var width = 64;
        var height = 64;
        var yuvSize = width * height * 2;
        var bgraSize = width * height * 4;

        var yuvMem = Marshal.AllocHGlobal(yuvSize);
        var bgraMem = Marshal.AllocHGlobal(bgraSize);
        try
        {
            // Zero out memory (simulating dirty/blank frame)
            unsafe
            {
                new Span<byte>((void*)yuvMem, yuvSize).Clear();
                new Span<byte>((void*)bgraMem, bgraSize).Clear();
            }

            var yPlane = yuvMem;
            var uPlane = yuvMem + (width * height);
            var vPlane = uPlane + (width * height / 4);

            WebRtcPixelConverter.Yuv420PToBgra32(
                yPlane, width,
                uPlane, width / 2,
                vPlane, width / 2,
                bgraMem, width, height, width * 4,
                isFullRange: true);

            unsafe
            {
                var p = (byte*)bgraMem;
                for (var i = 0; i < width * height; i++)
                {
                    Assert.Equal(255, p[(i * 4) + 3]); // Alpha must ALWAYS be 255 (opaque, no white pollution)
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(yuvMem);
            Marshal.FreeHGlobal(bgraMem);
        }
    }

    [Fact]
    public async Task WebRtcMediaPlayer_VideoOutput_Synchronizes_CanOutputD3D11Texture()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockGpuOutput = new MockGpuVideoOutput(acceptFrames: true);

        // 1. When GPU output attached, decoder preferences should enable D3D11 texture output
        player.VideoOutput = mockGpuOutput;
        var decoder = player.GetType().GetField("_decoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(player) as IWebRtcVideoDecoder;
        Assert.NotNull(decoder);
        Assert.True(decoder.CanOutputD3D11Texture);

        // 2. When software output attached, decoder preferences should disable D3D11 texture output
        var mockCpuOutput = new MockMediaVideoOutput(MediaPixelFormat.Bgra32);
        player.VideoOutput = mockCpuOutput;
        Assert.False(decoder.CanOutputD3D11Texture);
    }

    [Fact]
    public async Task WebRtcMediaPlayer_D3D11Texture_DeliverFrame_PresentsDirectly_Or_FallsBack()
    {
        await using var player = new WebRtcMediaPlayer();
        var mockGpuOutput = new MockGpuVideoOutput(acceptFrames: true);
        player.VideoOutput = mockGpuOutput;

        var decoder = player.GetType().GetField("_decoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(player) as IWebRtcVideoDecoder;
        Assert.NotNull(decoder);

        // Fake playing state
        player.GetType().GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.SetValue(player, MediaPlaybackState.Playing);

        // Deliver D3D11 frame to GPU output
        var lease = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
        lease.ResetD3D11(1920, 1080, new IntPtr(0x1234), 0);

        player.DeliverFrame(lease);
        Assert.Equal(1, mockGpuOutput.PresentedFrameCount);
        Assert.True(decoder.CanOutputD3D11Texture);

        // Now test fallback when GPU presentation repeatedly rejects/fails (3 consecutive failures)
        var rejectingGpuOutput = new MockGpuVideoOutput(acceptFrames: false);
        player.VideoOutput = rejectingGpuOutput;
        decoder.CanOutputD3D11Texture = true;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var transientLease = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
            transientLease.ResetD3D11(1920, 1080, new IntPtr(0x5678 + attempt), 0);
            player.DeliverFrame(transientLease);
            Assert.True(decoder.CanOutputD3D11Texture);
        }

        var lease3 = new WebRtcMediaFrameLease(IntPtr.Zero, 0, _ => { });
        lease3.ResetD3D11(1920, 1080, new IntPtr(0x567A), 0);
        player.DeliverFrame(lease3);

        // 3 consecutive rejections -> triggers fallback: CanOutputD3D11Texture set to false
        Assert.False(decoder.CanOutputD3D11Texture);
    }

    [Fact]
    public void FfmpegWebRtcVideoDecoder_HardwareRequired_EnsureCodecContext_H265()
    {
        using var decoder = new FfmpegWebRtcVideoDecoder
        {
            DecodingPolicy = MediaVideoDecodingPolicy.HardwareRequired,
            CanOutputD3D11Texture = true
        };

        var method = decoder.GetType().GetMethod("EnsureCodecContext", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(method);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            var failure = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                method.Invoke(decoder, new object[] { VideoCodecsEnum.H265 }));
            Assert.IsType<NotSupportedException>(failure.InnerException);
            Assert.False(decoder.IsHardwareAccelerated);
            return;
        }

        try
        {
            var result = (bool)method.Invoke(decoder, new object[] { VideoCodecsEnum.H265 })!;
            Assert.True(result);
            Assert.True(decoder.IsHardwareAccelerated);
        }
        catch (System.Reflection.TargetInvocationException failure)
        {
            Assert.IsType<InvalidOperationException>(failure.InnerException);
            Assert.False(decoder.IsHardwareAccelerated);
        }
    }

    [Fact]
    public void FfmpegWebRtcVideoDecoder_HardwareDeviceContext_IsInstanceOwned()
    {
        var field = typeof(FfmpegWebRtcVideoDecoder).GetField(
            "_hwDeviceCtx",
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance);

        Assert.NotNull(field);
        Assert.False(field.IsStatic);
    }

    [Theory]
    [InlineData("webrtc://127.0.0.1/live/cam1", true)]
    [InlineData("ws://127.0.0.1:1984/api/ws?src=cam1", true)]
    [InlineData("wss://example.com/api/ws?src=cam1", true)]
    [InlineData("https://example.com/live/whep", true)]
    [InlineData("https://example.com/live/whip", true)]
    [InlineData("http://127.0.0.1:1984/stream.html?src=cam1", true)]
    [InlineData("file:///c:/session.sdp", true)]
    [InlineData("file:///c:/webrtc.json", true)]
    [InlineData("rtsp://127.0.0.1:554/stream1", false)]
    [InlineData("capture://video/0", false)]
    [InlineData("https://example.com/video.mp4", false)]
    [InlineData("http://example.com/index.m3u8", false)]
    public void WebRtcSource_IsWebRtcSource_MatchesExpectedEndpoints(string uri, bool expected)
    {
        var source = MediaSource.Parse(uri);
        Assert.Equal(expected, WebRtcSource.IsWebRtcSource(source));
        Assert.Equal(expected, WebRtcSource.IsWebRtcSource(source.Uri));
    }

    [Fact]
    public void WebRtcSource_IsWebRtcSource_HandlesDataSdpAndNull()
    {
        Assert.False(WebRtcSource.IsWebRtcSource((MediaSource?)null));
        Assert.False(WebRtcSource.IsWebRtcSource((Uri?)null));
        Assert.True(WebRtcSource.IsWebRtcSource(WebRtcSource.FromSdp("v=0\r\n")));
        Assert.True(WebRtcSource.IsWebRtcSource(WebRtcSource.FromJson("{\"type\":\"offer\"}")));
    }

    [Fact]
    public async Task WebRtcMediaPlayer_FrameReceived_IsolatesThrowingSubscribers_AndReportsLastErrorInDiagnostics()
    {
        await using var player = new WebRtcMediaPlayer();
        var delivered = 0;
        EventHandler<MediaVideoFrame> handlers = (_, _) => throw new InvalidOperationException("bad subscriber");
        handlers += (_, _) => delivered++;

        var publishMethod = typeof(WebRtcMediaPlayer).GetMethod(
            "PublishFrameReceived",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(publishMethod);

        publishMethod.Invoke(player, [handlers, new MediaVideoFrame(
            new byte[16], 2, 2, 8, MediaPixelFormat.Bgra32, 1, DateTimeOffset.UtcNow)]);
        Assert.Equal(1, delivered);

        var reportErrorMethod = typeof(WebRtcMediaPlayer).GetMethod(
            "ReportError",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(reportErrorMethod);
        reportErrorMethod.Invoke(player, [new MediaPlaybackError("TestErr", "Synthetic failure", true)]);

        Assert.Equal("Synthetic failure", player.Diagnostics.LastError);
    }

    [Fact]
    public async Task WebRtcMediaPlayer_OpusAudioDecoder_AndGainDecibels_ProduceGainedPcmAndStreamInfo()
    {
        var audioOutput = new CapturingWebRtcAudioOutput();
        var opusDecoder = new StubOpusAudioDecoder([1000, -1000, 20000, -20000], sampleRate: 48000, channels: 2);
        await using var player = new WebRtcMediaPlayer(new WebRtcPlayerOptions
        {
            AudioOutput = audioOutput,
            AudioDecoder = opusDecoder
        });

        // Set state = Playing and options with +6 dB (~2x linear gain) via reflection for pure unit verification.
        var optionsField = typeof(WebRtcMediaPlayer).GetField("_options", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var stateField = typeof(WebRtcMediaPlayer).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        optionsField.SetValue(player, new MediaOpenOptions
        {
            Audio = new MediaAudioOptions { IsEnabled = true, GainDecibels = 6d }
        });
        stateField.SetValue(player, MediaPlaybackState.Playing);

        ReadOnlyMemory<short> receivedSamples = default;
        player.AudioSamplesReceived += (_, samples) => receivedSamples = samples;

        var onAudioMethod = typeof(WebRtcMediaPlayer).GetMethod(
            "OnAudioFrameReceived",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var encodedFrame = new EncodedAudioFrame(
            0,
            new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2),
            0,
            [0xFC, 0x01, 0x02]);
        onAudioMethod.Invoke(player, [encodedFrame]);

        Assert.Equal(48000, audioOutput.SampleRate);
        Assert.Equal(2, audioOutput.Channels);
        Assert.Equal(4, receivedSamples.Length);
        // +6 dB doubles amplitude (~1.995x) and clamps 20000*2 to short.MaxValue (32767).
        Assert.InRange(receivedSamples.Span[0], 1950, 2050);
        Assert.InRange(receivedSamples.Span[1], -2050, -1950);
        Assert.Equal(short.MaxValue, receivedSamples.Span[2]);
        Assert.Equal(short.MinValue, receivedSamples.Span[3]);
        Assert.Equal("opus", player.StreamInfo.AudioCodec);
        Assert.Equal(48000, player.StreamInfo.AudioSampleRate);
        Assert.Equal(2, player.StreamInfo.AudioChannels);
    }

    [Fact]
    public async Task WebRtcMediaPlayer_ReconnectPolicy_TransitionsToReconnectingOrFaulted()
    {
        var handleFailed = typeof(WebRtcMediaPlayer).GetMethod(
            "HandlePeerConnectionFailed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var optionsField = typeof(WebRtcMediaPlayer).GetField("_options", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var stateField = typeof(WebRtcMediaPlayer).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var endpointKindField = typeof(WebRtcMediaPlayer).GetField("_endpointKind", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // 1. Live WHEP endpoint + Reconnect enabled -> Reconnecting with backoff diagnostics.
        await using var reconnectingPlayer = new WebRtcMediaPlayer();
        endpointKindField.SetValue(reconnectingPlayer, WebRtcEndpointKind.Whep);
        optionsField.SetValue(reconnectingPlayer, new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Reconnect = new MediaReconnectOptions
                {
                    IsEnabled = true,
                    InitialDelay = TimeSpan.FromSeconds(5),
                    MaximumDelay = TimeSpan.FromSeconds(30),
                    MaximumAttempts = 3
                }
            }
        });
        stateField.SetValue(reconnectingPlayer, MediaPlaybackState.Playing);
        handleFailed.Invoke(reconnectingPlayer, [0L, RTCIceConnectionState.failed]);

        Assert.Equal(MediaPlaybackState.Reconnecting, reconnectingPlayer.State);
        Assert.Equal(1, reconnectingPlayer.Diagnostics.Reconnect.ConsecutiveFailures);
        Assert.Equal(1, reconnectingPlayer.Diagnostics.Reconnect.TotalAttempts);
        Assert.Equal(TimeSpan.FromSeconds(5), reconnectingPlayer.Diagnostics.Reconnect.NextDelay);

        // 2. Reconnect disabled -> Faulted immediately.
        await using var nonReconnectingPlayer = new WebRtcMediaPlayer();
        endpointKindField.SetValue(nonReconnectingPlayer, WebRtcEndpointKind.Whep);
        optionsField.SetValue(nonReconnectingPlayer, new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Reconnect = new MediaReconnectOptions { IsEnabled = false }
            }
        });
        stateField.SetValue(nonReconnectingPlayer, MediaPlaybackState.Playing);
        handleFailed.Invoke(nonReconnectingPlayer, [0L, RTCIceConnectionState.failed]);

        Assert.Equal(MediaPlaybackState.Faulted, nonReconnectingPlayer.State);
    }

    [Fact]
    public async Task WebRtcMediaPlayer_MaximumFrameRateAndDimensions_PaceAndDownscaleFrames()
    {
        await using var player = new WebRtcMediaPlayer();
        var output = new DimensionCapturingOutput();
        player.VideoOutput = output;

        var optionsField = typeof(WebRtcMediaPlayer).GetField("_options", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var stateField = typeof(WebRtcMediaPlayer).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        optionsField.SetValue(player, new MediaOpenOptions
        {
            Video = new MediaVideoOptions
            {
                MaximumWidth = 32,
                MaximumHeight = 32,
                MaximumFrameRate = 1d
            }
        });
        stateField.SetValue(player, MediaPlaybackState.Playing);

        using var pool = new WebRtcFrameBufferPool();
        WebRtcMediaFrameLease CreateYuvFrame(int w, int h)
        {
            var size = w * h * 3 / 2;
            var buf = pool.Rent(size);
            var lease = new WebRtcMediaFrameLease(buf, size, pool);
            lease.ResetYuv420P(w, h, w, w / 2);
            return lease;
        }

        // First frame (64x32) downscales to 32x16.
        player.DeliverFrame(CreateYuvFrame(64, 32));
        Assert.Equal(1, output.PresentedCount);
        Assert.Equal(32, output.LastWidth);
        Assert.Equal(16, output.LastHeight);
        Assert.Equal(64, player.StreamInfo.VideoWidth);
        Assert.Equal(32, player.StreamInfo.VideoHeight);

        // Immediate second frame exceeds MaximumFrameRate = 1 fps and is dropped.
        player.DeliverFrame(CreateYuvFrame(64, 32));
        Assert.Equal(1, output.PresentedCount);
        Assert.Equal(1, player.Diagnostics.Synchronization.DroppedVideoFrames);
    }

    private sealed class StubOpusAudioDecoder(short[] samples, int sampleRate, int channels) : IWebRtcAudioDecoder
    {
        public bool CanDecode(AudioCodecsEnum codec) => codec == AudioCodecsEnum.OPUS;

        public bool TryDecode(
            ReadOnlySpan<byte> encodedPayload,
            AudioFormat format,
            out short[] pcmSamples,
            out int outSampleRate,
            out int outChannels)
        {
            pcmSamples = (short[])samples.Clone();
            outSampleRate = sampleRate;
            outChannels = channels;
            return true;
        }

        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class CapturingWebRtcAudioOutput : IWebRtcAudioOutput
    {
        public bool IsSupported => true;
        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public void EnsureFormat(int sampleRate, int channels) { SampleRate = sampleRate; Channels = channels; }
        public void WriteSamples(ReadOnlySpan<short> samples) { }
        public void SetVolume(double volume, bool isMuted) { }
        public void Pause() { }
        public void Resume() { }
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class DimensionCapturingOutput : IMediaVideoOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;
        public int PresentedCount { get; private set; }
        public int LastWidth { get; private set; }
        public int LastHeight { get; private set; }
        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
            storageKind == MediaFrameStorageKind.CpuMemory && pixelFormat == MediaPixelFormat.Bgra32;
        public bool TryPresent(IMediaFrameLease frame)
        {
            PresentedCount++;
            LastWidth = frame.Width;
            LastHeight = frame.Height;
            frame.Dispose();
            return true;
        }
    }

    private sealed class TrackingWebRtcAudioOutput : IWebRtcAudioOutput
    {
        public bool IsSupported => true;

        public double Volume { get; private set; }

        public bool IsMuted { get; private set; }

        public void EnsureFormat(int sampleRate, int channels)
        {
        }

        public void WriteSamples(ReadOnlySpan<short> samples)
        {
        }

        public void SetVolume(double volume, bool isMuted)
        {
            Volume = volume;
            IsMuted = isMuted;
        }

        public void Pause()
        {
        }

        public void Resume()
        {
        }

        public void Reset()
        {
        }

        public void Dispose()
        {
        }
    }
    private sealed class DeferredOutputVideoDecoder : IWebRtcVideoDecoder
    {
        public MediaVideoDecodingPolicy DecodingPolicy { get; set; }

        public bool IsHardwareAccelerated => false;

        public bool CanOutputD3D11Texture { get; set; }

        public int DecodeCallCount { get; private set; }

        public bool CanDecode(VideoFormat format) => true;

        public bool TryDecode(
            ReadOnlySpan<byte> encodedPayload,
            VideoFormat format,
            WebRtcFrameBufferPool pool,
            out WebRtcMediaFrameLease? decodedFrame)
        {
            DecodeCallCount++;
            decodedFrame = null;
            return false;
        }

        public void Dispose()
        {
        }
    }

    private sealed class MockGpuVideoOutput : IMediaVideoOutput
    {
        private readonly bool _acceptFrames;

        public MockGpuVideoOutput(bool acceptFrames = true)
        {
            _acceptFrames = acceptFrames;
        }

        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.D3D11Texture;

        public int PresentedFrameCount { get; private set; }

        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat)
        {
            return storageKind == MediaFrameStorageKind.D3D11Texture;
        }

        public bool TryPresent(IMediaFrameLease frame)
        {
            PresentedFrameCount++;
            if (_acceptFrames)
            {
                frame.Dispose();
                return true;
            }
            return false;
        }
    }

    private sealed class MockMediaVideoOutput : IMediaVideoOutput
    {
        private readonly MediaPixelFormat _supportedFormat;
        private readonly bool _acceptFrames;

        public MockMediaVideoOutput(MediaPixelFormat supportedFormat, bool acceptFrames = true)
        {
            _supportedFormat = supportedFormat;
            _acceptFrames = acceptFrames;
        }

        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.CpuMemory;

        public int PresentedFrameCount { get; private set; }

        public MediaPixelFormat LastPresentedFormat { get; private set; }

        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat)
        {
            return storageKind == MediaFrameStorageKind.CpuMemory && pixelFormat == _supportedFormat;
        }

        public bool TryPresent(IMediaFrameLease frame)
        {
            PresentedFrameCount++;
            LastPresentedFormat = frame.PixelFormat;
            if (_acceptFrames)
            {
                frame.Dispose(); // Mock accepts ownership and disposes
                return true;
            }

            return false; // Rejects ownership
        }
    }
}
