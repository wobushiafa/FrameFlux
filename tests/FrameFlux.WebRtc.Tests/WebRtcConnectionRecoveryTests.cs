using System.Reflection;
using SIPSorcery.Net;
using Xunit;

namespace FrameFlux.WebRtc.Tests;

public sealed class WebRtcConnectionRecoveryTests
{
    private const string Offer = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Test\r\nt=0 0\r\na=ice-ufrag:test\r\na=ice-pwd:testpassword123456789012345\r\na=fingerprint:sha-256 00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=setup:actpass\r\na=rtpmap:96 H264/90000\r\na=sendonly\r\n";

    [Fact]
    public async Task TransientIceDisconnectKeepsBufferingAliveButTerminalFailureFaultsWithoutEverReportingPlaying()
    {
        await using var player = new WebRtcMediaPlayer();
        var states = new List<MediaPlaybackState>();
        player.StateChanged += (_, args) => states.Add(args.NewState);
        await player.OpenAsync(WebRtcSource.FromSdp(Offer));
        await player.PlayAsync();
        Assert.Equal(MediaPlaybackState.Buffering, player.State);

        var pc = player.PeerConnection!;
        var iceState = typeof(RtpIceChannel).GetProperty(nameof(RtpIceChannel.IceConnectionState))!;
        var change = typeof(RTCPeerConnection).GetMethod("IceConnectionStateChange", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MediaPlaybackError? error = null;
        player.Error += (_, args) => error = args.Error;

        // Reproduce the library reporting peer=failed while ICE=disconnected before first frame arrives.
        iceState.SetValue(pc.GetRtpChannel(), RTCIceConnectionState.disconnected);
        change.Invoke(pc, [RTCIceConnectionState.disconnected]);
        Assert.Equal(RTCPeerConnectionState.failed, pc.connectionState);
        Assert.Equal(MediaPlaybackState.Buffering, player.State);
        Assert.Null(error);

        iceState.SetValue(pc.GetRtpChannel(), RTCIceConnectionState.failed);
        change.Invoke(pc, [RTCIceConnectionState.failed]);
        Assert.Equal(MediaPlaybackState.Faulted, player.State);
        Assert.Equal("ConnectionFailed", error?.Code);
        Assert.DoesNotContain(MediaPlaybackState.Playing, states);
    }

    [Fact]
    public async Task TransientIceDisconnectKeepsPlaybackAliveAfterFirstFrameButTerminalFailureFaults()
    {
        await using var player = new WebRtcMediaPlayer();
        await player.OpenAsync(WebRtcSource.FromSdp(Offer));
        await player.PlayAsync();

        var buffer = player.FrameBufferPool.Rent(16 * 16 * 4);
        var lease = new WebRtcMediaFrameLease(buffer, 16 * 16 * 4, player.FrameBufferPool);
        lease.ResetBgra(16, 16, 16 * 4);
        player.DeliverFrame(lease);
        Assert.Equal(MediaPlaybackState.Playing, player.State);

        var pc = player.PeerConnection!;
        var iceState = typeof(RtpIceChannel).GetProperty(nameof(RtpIceChannel.IceConnectionState))!;
        var change = typeof(RTCPeerConnection).GetMethod("IceConnectionStateChange", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MediaPlaybackError? error = null;
        player.Error += (_, args) => error = args.Error;

        // Reproduce the library reporting peer=failed while ICE=disconnected during active playback.
        iceState.SetValue(pc.GetRtpChannel(), RTCIceConnectionState.disconnected);
        change.Invoke(pc, [RTCIceConnectionState.disconnected]);
        Assert.Equal(RTCPeerConnectionState.failed, pc.connectionState);
        Assert.Equal(MediaPlaybackState.Playing, player.State);
        Assert.Null(error);

        iceState.SetValue(pc.GetRtpChannel(), RTCIceConnectionState.failed);
        change.Invoke(pc, [RTCIceConnectionState.failed]);
        Assert.Equal(MediaPlaybackState.Faulted, player.State);
        Assert.Equal("ConnectionFailed", error?.Code);
    }
}
