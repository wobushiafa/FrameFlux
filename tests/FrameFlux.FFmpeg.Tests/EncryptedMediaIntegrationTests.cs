using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class EncryptedMediaIntegrationTests
{
    private const string TestDecryptionKey = "76a6c65c5ea762046bd749a2e632ccbb";
    private const string TestDecryptionKid = "a7e61c373e219033c21091fa607bf3b8";
    private const string ExpectedUserAgent = "FrameFluxEncryptedPlayer/9.0";
    private const string ExpectedReferer = "https://secure.example.test/player";
    private const string ExpectedToken = "secret-session-42";

    [Fact]
    public async Task EncryptedHttpMp4_DecryptsWithUserAgentHeadersAndRemuxesToPlaintextMp4()
    {
        if (!TryLocateNativeEnvironment(out var nativeDir))
        {
            return;
        }

        FFmpegHelper.RegisterFFmpeg(nativeDir);
        var tempDir = Path.Combine(Path.GetTempPath(), $"frameflux-cenc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var encryptedPath = Path.Combine(tempDir, "encrypted.mp4");
        var recordedPath = Path.Combine(tempDir, "decrypted-recorded.mp4");
        try
        {
            await CreateCencEncryptedMp4Async(encryptedPath, TestDecryptionKey, TestDecryptionKid);
            var encryptedBytes = await File.ReadAllBytesAsync(encryptedPath);
            await using var server = new AuthenticatedRangeHttpServer(
                encryptedBytes,
                ExpectedUserAgent,
                ExpectedReferer,
                ExpectedToken);

            // 1. Missing required User-Agent / Headers must be rejected by server (403).
            await using (var rejectedPlayer = new FfmpegMediaPlayer())
            {
                await rejectedPlayer.OpenAsync(MediaSource.Parse(server.Url), new MediaOpenOptions
                {
                    Network = new MediaNetworkOptions
                    {
                        InitialBufferDuration = TimeSpan.Zero,
                        RebufferDuration = TimeSpan.Zero,
                        Reconnect = new MediaReconnectOptions { IsEnabled = false }
                    },
                    Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly },
                    Audio = new MediaAudioOptions { IsEnabled = false },
                    Decryption = new MediaDecryptionOptions { Key = TestDecryptionKey }
                });
                var rejectedError = new TaskCompletionSource<MediaPlaybackError>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                rejectedPlayer.Error += (_, e) => rejectedError.TrySetResult(e.Error);
                await rejectedPlayer.PlayAsync();
                var error = await rejectedError.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains("403", error.Message, StringComparison.Ordinal);
                Assert.True(server.RejectedRequestCount > 0);
                await rejectedPlayer.StopAsync();
            }

            // 2. Valid UserAgent + Headers + Decryption.Key plays, decodes frames, and records plaintext MP4.
            var openOptions = new MediaOpenOptions
            {
                Network = new MediaNetworkOptions
                {
                    UserAgent = ExpectedUserAgent,
                    Headers = new Dictionary<string, string>
                    {
                        ["Referer"] = ExpectedReferer,
                        ["X-Auth-Token"] = ExpectedToken
                    },
                    InitialBufferDuration = TimeSpan.Zero,
                    RebufferDuration = TimeSpan.Zero,
                    Reconnect = new MediaReconnectOptions { IsEnabled = false }
                },
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly
                },
                Audio = new MediaAudioOptions { IsEnabled = false },
                Decryption = new MediaDecryptionOptions
                {
                    Key = TestDecryptionKey.ToUpperInvariant()
                },
                AdditionalInputOptions = new Dictionary<string, string>
                {
                    ["probesize"] = "2000000"
                }
            };

            await using (var player = new FfmpegMediaPlayer())
            {
                var decodedFrames = 0;
                int lastWidth = 0;
                int lastHeight = 0;
                player.FrameReceived += (_, frame) =>
                {
                    lastWidth = frame.Width;
                    lastHeight = frame.Height;
                    Interlocked.Increment(ref decodedFrames);
                };

                await player.OpenAsync(MediaSource.Parse(server.Url), openOptions);
                await player.PlayAsync();
                Assert.True(
                    SpinWait.SpinUntil(() => Volatile.Read(ref decodedFrames) >= 3, TimeSpan.FromSeconds(10)),
                    $"Expected decrypted frames to decode. Diagnostics error: {player.Diagnostics.LastError}");
                Assert.Equal(128, lastWidth);
                Assert.Equal(96, lastHeight);
                Assert.True(server.AuthorizedRequestCount > 0);
                Assert.All(server.ObservedUserAgentCounts, count => Assert.Equal(1, count));

                await player.StartRecordingAsync(new MediaRecordingOptions
                {
                    OutputPath = recordedPath,
                    IncludeAudio = false
                });
                await player.SeekAsync(TimeSpan.Zero);
                Assert.True(
                    SpinWait.SpinUntil(
                        () => player.RecordingStatistics.VideoFramesWritten >= 3,
                        TimeSpan.FromSeconds(10)),
                    "Expected remuxed plaintext frames to be written.");
                var recordingStats = await player.StopRecordingAsync();
                Assert.True(recordingStats.VideoFramesWritten >= 3);
                Assert.True(File.Exists(recordedPath));
                await player.StopAsync();
            }

            // 3. Recorded MP4 is plaintext and decodes WITHOUT any decryption key.
            using (var plaintextDecoder = new FfmpegDecoder(recordedPath, new FfmpegPlaybackOptions
            {
                VideoDecodingMode = FfmpegVideoDecodingMode.SoftwareOnly,
                EnableAudio = false
            }))
            {
                Assert.True(plaintextDecoder.TryDecodeNextFrame(out var plainFrame));
                using (plainFrame)
                {
                    Assert.NotNull(plainFrame);
                    Assert.Equal(128, plainFrame!.Info.Width);
                    Assert.Equal(96, plainFrame.Info.Height);
                }
            }

            // 4. Packet reader (Android MediaCodec demux path) also forwards InputOptions and decrypts.
            using (var packetReader = new NativeFfmpegPacketReader(
                server.Url,
                new FfmpegPlaybackOptions
                {
                    EnableAudio = false,
                    InputOptions = FFmpegInputOptionPolicy.BuildCustomInputOptions(openOptions)
                },
                CancellationToken.None))
            {
                Assert.Equal(128, packetReader.Width);
                Assert.Equal(96, packetReader.Height);
                Assert.True(packetReader.TryReadPacket(out var packet));
                using (packet)
                {
                    Assert.NotNull(packet);
                    Assert.True(packet!.Info.Size > 0);
                }
            }

            // 5. Multi-KID Decryption.Keys (FFmpeg 9 decryption_keys) decrypts local CENC file by KID.
            var multiKidOptions = new MediaOpenOptions
            {
                Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly },
                Audio = new MediaAudioOptions { IsEnabled = false },
                Decryption = new MediaDecryptionOptions
                {
                    Keys = new Dictionary<string, string>
                    {
                        ["00112233445566778899aabbccddeeff"] = "11111111111111111111111111111111",
                        [TestDecryptionKid.ToUpperInvariant()] = TestDecryptionKey.ToUpperInvariant()
                    }
                }
            };
            using (var multiKidDecoder = new FfmpegDecoder(
                encryptedPath,
                new FfmpegPlaybackOptions
                {
                    VideoDecodingMode = FfmpegVideoDecodingMode.SoftwareOnly,
                    EnableAudio = false,
                    InputOptions = FFmpegInputOptionPolicy.BuildCustomInputOptions(multiKidOptions)
                }))
            {
                Assert.True(multiKidDecoder.TryDecodeNextFrame(out var frame));
                using (frame)
                {
                    Assert.NotNull(frame);
                    Assert.Equal(128, frame!.Info.Width);
                    Assert.Equal(96, frame.Info.Height);
                }
            }

            // 6. Opening the same encrypted MP4 with a wrong decryption key must fail to decode valid frames.
            var wrongKeyOptions = new MediaOpenOptions
            {
                Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly },
                Audio = new MediaAudioOptions { IsEnabled = false },
                Decryption = new MediaDecryptionOptions
                {
                    Key = "00000000000000000000000000000000"
                }
            };
            using (var wrongKeyDecoder = new FfmpegDecoder(
                encryptedPath,
                new FfmpegPlaybackOptions
                {
                    VideoDecodingMode = FfmpegVideoDecodingMode.SoftwareOnly,
                    EnableAudio = false,
                    InputOptions = FFmpegInputOptionPolicy.BuildCustomInputOptions(wrongKeyOptions)
                }))
            {
                var failedOrNoFrame = false;
                try
                {
                    failedOrNoFrame = !wrongKeyDecoder.TryDecodeNextFrame(out var unexpectedFrame);
                    unexpectedFrame?.Dispose();
                }
                catch (FfmpegDecoderRuntimeException)
                {
                    failedOrNoFrame = true;
                }

                Assert.True(failedOrNoFrame, "Encrypted MP4 should not decode with an incorrect decryption key.");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static bool TryLocateNativeEnvironment(out string nativeDir)
    {
        nativeDir = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var candidate = Path.Combine(repoRoot, "native", "artifacts", "runtimes", "win-x64", "native");
        if (!Directory.Exists(candidate))
        {
            return false;
        }

        try
        {
            using var probe = Process.Start(new ProcessStartInfo("ffmpeg", "-version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (probe is null)
            {
                return false;
            }

            probe.WaitForExit(3000);
            if (probe.ExitCode != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        nativeDir = candidate;
        return true;
    }

    private static async Task CreateCencEncryptedMp4Async(
        string outputPath,
        string keyHex,
        string kidHex)
    {
        var encoders = new[] { "libopenh264", "h264_mf", "libx264", "mpeg4" };
        var lastError = string.Empty;
        foreach (var encoder in encoders)
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            using var ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg")
            {
                ArgumentList =
                {
                    "-v", "error",
                    "-f", "lavfi", "-i", "testsrc=size=128x96:rate=10",
                    "-t", "3",
                    "-c:v", encoder, "-pix_fmt", "yuv420p", "-g", "10",
                    "-encryption_scheme", "cenc-aes-ctr",
                    "-encryption_key", keyHex,
                    "-encryption_kid", kidHex,
                    "-movflags", "+faststart",
                    "-y", outputPath
                },
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            })!;

            var stderr = await ffmpeg.StandardError.ReadToEndAsync();
            await ffmpeg.WaitForExitAsync();
            if (ffmpeg.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            {
                return;
            }

            lastError = $"{encoder} (exit {ffmpeg.ExitCode}): {stderr}";
        }

        Assert.Fail($"ffmpeg failed creating encrypted test MP4 with all candidate encoders. Last error: {lastError}");
    }

    private sealed class AuthenticatedRangeHttpServer : IAsyncDisposable
    {
        private readonly byte[] _content;
        private readonly string _expectedUserAgent;
        private readonly string _expectedReferer;
        private readonly string _expectedToken;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _acceptTask;
        private int _authorizedRequests;
        private int _rejectedRequests;

        internal AuthenticatedRangeHttpServer(
            byte[] content,
            string expectedUserAgent,
            string expectedReferer,
            string expectedToken)
        {
            _content = content;
            _expectedUserAgent = expectedUserAgent;
            _expectedReferer = expectedReferer;
            _expectedToken = expectedToken;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/encrypted.mp4";
            _acceptTask = AcceptAsync();
        }

        internal string Url { get; }
        internal int AuthorizedRequestCount => Volatile.Read(ref _authorizedRequests);
        internal int RejectedRequestCount => Volatile.Read(ref _rejectedRequests);
        internal ConcurrentQueue<int> ObservedUserAgentCounts { get; } = new();

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync();
                if (request is null)
                {
                    return;
                }

                var start = 0;
                var userAgents = new List<string>();
                string? referer = null;
                string? token = null;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();

                    if (string.Equals(name, "Range", StringComparison.OrdinalIgnoreCase) &&
                        value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var startText = value[6..].Split('-', 2)[0];
                        if (int.TryParse(startText, out var parsed))
                        {
                            start = Math.Clamp(parsed, 0, _content.Length - 1);
                        }
                    }
                    else if (string.Equals(name, "User-Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        userAgents.Add(value);
                    }
                    else if (string.Equals(name, "Referer", StringComparison.OrdinalIgnoreCase))
                    {
                        referer = value;
                    }
                    else if (string.Equals(name, "X-Auth-Token", StringComparison.OrdinalIgnoreCase))
                    {
                        token = value;
                    }
                }

                var isAuthorized =
                    userAgents.Count == 1 &&
                    string.Equals(userAgents[0], _expectedUserAgent, StringComparison.Ordinal) &&
                    string.Equals(referer, _expectedReferer, StringComparison.Ordinal) &&
                    string.Equals(token, _expectedToken, StringComparison.Ordinal);

                if (!isAuthorized)
                {
                    Interlocked.Increment(ref _rejectedRequests);
                    const string forbidden =
                        "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(forbidden));
                    return;
                }

                ObservedUserAgentCounts.Enqueue(userAgents.Count);
                Interlocked.Increment(ref _authorizedRequests);

                var length = _content.Length - start;
                var partial = start > 0;
                var headers = $"HTTP/1.1 {(partial ? "206 Partial Content" : "200 OK")}\r\n" +
                    "Content-Type: video/mp4\r\nAccept-Ranges: bytes\r\n" +
                    $"Content-Length: {length}\r\n" +
                    (partial ? $"Content-Range: bytes {start}-{_content.Length - 1}/{_content.Length}\r\n" : "") +
                    "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
                if (!request.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase))
                {
                    await stream.WriteAsync(_content.AsMemory(start, length));
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _acceptTask;
            _stop.Dispose();
        }
    }
}
