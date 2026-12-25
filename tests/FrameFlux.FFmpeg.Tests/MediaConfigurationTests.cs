using System.Reflection;
using FrameFlux;
using FrameFlux.FFmpeg;
using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class MediaConfigurationTests
{
    [Fact]
    public void HttpBufferDurations_HaveDefaultsAndValidateBounds()
    {
        var defaults = new MediaNetworkOptions();
        Assert.Equal(TimeSpan.FromSeconds(3), defaults.InitialBufferDuration);
        Assert.Equal(TimeSpan.FromSeconds(2), defaults.RebufferDuration);

        new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                InitialBufferDuration = TimeSpan.Zero,
                RebufferDuration = TimeSpan.FromSeconds(30)
            }
        }.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { InitialBufferDuration = TimeSpan.FromTicks(-1) }
        }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { RebufferDuration = TimeSpan.FromSeconds(31) }
        }.Validate());
    }

    [Theory]
    [InlineData(MediaVideoDecodingPolicy.SoftwareOnly, (int)FfmpegVideoDecodingMode.SoftwareOnly)]
    [InlineData(MediaVideoDecodingPolicy.HardwarePreferred, (int)FfmpegVideoDecodingMode.HardwarePreferred)]
    [InlineData(MediaVideoDecodingPolicy.HardwareRequired, (int)FfmpegVideoDecodingMode.HardwareRequired)]
    public void DecodingPolicy_MapsExplicitModes(
        MediaVideoDecodingPolicy policy,
        int expected)
    {
        Assert.Equal(
            (FfmpegVideoDecodingMode)expected,
            FfmpegPlaybackConfiguration.ResolveVideoDecodingMode(policy));
    }

    [Fact]
    public void DecodingPolicy_AutomaticUsesPlatformDefault()
    {
        var expected = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
            ? FfmpegVideoDecodingMode.HardwarePreferred
            : FfmpegVideoDecodingMode.SoftwareOnly;

        Assert.Equal(
            expected,
            FfmpegPlaybackConfiguration.ResolveVideoDecodingMode(
                MediaVideoDecodingPolicy.Automatic));
    }

    [Fact]
    public void OpenOptions_RejectInvalidNestedConfiguration()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new MediaOpenOptions { Network = null! }.Validate());
        Assert.Throws<ArgumentNullException>(() =>
            new MediaOpenOptions { Video = null! }.Validate());
        Assert.Throws<ArgumentNullException>(() =>
            new MediaOpenOptions { Audio = null! }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                SessionSharing = (MediaSessionSharingMode)int.MaxValue
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Network = new MediaNetworkOptions
                {
                    Transport = (MediaTransport)int.MaxValue
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Network = new MediaNetworkOptions { OpenTimeout = TimeSpan.Zero }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Network = new MediaNetworkOptions
                {
                    Reconnect = new MediaReconnectOptions
                    {
                        InitialDelay = TimeSpan.FromSeconds(2),
                        MaximumDelay = TimeSpan.FromSeconds(1)
                    }
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Network = new MediaNetworkOptions
                {
                    Reconnect = new MediaReconnectOptions { MaximumAttempts = -1 }
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    DecodingPolicy = (MediaVideoDecodingPolicy)int.MaxValue
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions
                {
                    SnapshotPolicy = (MediaSnapshotPolicy)int.MaxValue
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions { MaximumFrameRate = double.NaN }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Audio = new MediaAudioOptions { GainDecibels = double.NaN }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Audio = new MediaAudioOptions { GainDecibels = 24.1d }
            }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new MediaOpenOptions
            {
                Audio = new MediaAudioOptions { OutputDeviceId = " " }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Audio = new MediaAudioOptions
                {
                    BufferDuration = TimeSpan.FromMilliseconds(9)
                }
            }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MediaOpenOptions
            {
                Audio = new MediaAudioOptions
                {
                    BufferDuration = TimeSpan.FromMilliseconds(2001)
                }
            }.Validate());
    }

    [Theory]
    [InlineData(100, true, 500)]
    [InlineData(750, true, 750)]
    [InlineData(100, false, 100)]
    public void HlsAudioBufferDuration_AbsorbsPacingJitter(
        int configuredMilliseconds,
        bool isHls,
        int expectedMilliseconds)
    {
        Assert.Equal(
            expectedMilliseconds,
            FfmpegPlaybackClient.GetAudioBufferDurationMilliseconds(
                configuredMilliseconds,
                isHls));
    }

    [Theory]
    [InlineData(100, 500)]
    [InlineData(750, 750)]
    public void HttpAudioBufferDuration_AbsorbsPacingJitter(
        int configuredMilliseconds,
        int expectedMilliseconds)
    {
        Assert.Equal(
            expectedMilliseconds,
            FfmpegPlaybackClient.GetAudioBufferDurationMilliseconds(
                configuredMilliseconds,
                isHls: false,
                isHttpMedia: true));
    }

    [Fact]
    public void ReconnectPolicy_RespectsDisableAttemptLimitAndDelayCap()
    {
        using var disabledClient = new FfmpegPlaybackClient(
            "rtsp://camera/disabled",
            new FfmpegPlaybackOptions { ReconnectEnabled = false });
        Assert.False(disabledClient.ShouldReconnect(1));

        using var limitedClient = new FfmpegPlaybackClient(
            "rtsp://camera/limited",
            new FfmpegPlaybackOptions
            {
                ReconnectEnabled = true,
                MaximumReconnectAttempts = 2,
                ReconnectInitialDelayMilliseconds = 500,
                ReconnectMaximumDelayMilliseconds = 800
            });

        Assert.True(limitedClient.ShouldReconnect(1));
        Assert.True(limitedClient.ShouldReconnect(2));
        Assert.False(limitedClient.ShouldReconnect(3));
        for (var failureCount = 1; failureCount <= 8; failureCount++)
        {
            Assert.InRange(
                limitedClient.CalculateReconnectDelayMilliseconds(failureCount),
                500,
                800);
        }
    }

    [Fact]
    public void PlayerFactoryOptions_ValidateAndCreateProcessSharedOpenLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FfmpegMediaPlayerFactory(
                new FfmpegMediaPlayerFactoryOptions
                {
                    MaximumConcurrentOpenOperations = 0
                }));

        var firstFactory = new FfmpegMediaSessionFactory(
            options: new FfmpegMediaPlayerFactoryOptions
            {
                MaximumConcurrentOpenOperations = 3
            });
        var secondFactory = new FfmpegMediaSessionFactory(
            options: new FfmpegMediaPlayerFactoryOptions
            {
                MaximumConcurrentOpenOperations = 3
            });
        var semaphoreField = typeof(FfmpegMediaSessionFactory).GetField(
            "_openOperationSemaphore",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var firstSemaphore = Assert.IsType<SemaphoreSlim>(
            semaphoreField?.GetValue(firstFactory));
        var secondSemaphore = Assert.IsType<SemaphoreSlim>(
            semaphoreField?.GetValue(secondFactory));

        Assert.Same(firstSemaphore, secondSemaphore);
        Assert.Equal(3, firstSemaphore.CurrentCount);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(8, 2)]
    [InlineData(9, 3)]
    [InlineData(12, 3)]
    [InlineData(13, 4)]
    [InlineData(64, 4)]
    public void PlayerFactoryOptions_RecommendedOpenLimitScalesFromTwoToFour(
        int processorCount,
        int expected)
    {
        Assert.Equal(
            expected,
            FfmpegMediaPlayerFactoryOptions
                .CalculateRecommendedMaximumConcurrentOpenOperations(processorCount));
    }

    [Theory]
    [InlineData(MediaSnapshotPolicy.Disabled, false)]
    [InlineData(MediaSnapshotPolicy.KeepLatestFrame, true)]
    public void SnapshotPolicy_ControlsGpuSnapshotCopies(
        MediaSnapshotPolicy policy,
        bool expected)
    {
        var session = new FfmpegMediaSession(
            MediaSource.Parse("rtsp://camera/snapshot"),
            new MediaOpenOptions
            {
                Video = new MediaVideoOptions { SnapshotPolicy = policy }
            },
            volume: 1d,
            isMuted: false,
            videoOutput: null);
        var method = typeof(FfmpegMediaSession).GetMethod(
            "CreateEngineOptions",
            BindingFlags.Instance | BindingFlags.NonPublic);

        var options = Assert.IsType<FfmpegPlaybackOptions>(method?.Invoke(session, null));

        Assert.Equal(expected, options.CreateSnapshotFrames);
    }

    [Fact]
    public void OpenOptions_ValidateUserAgentHeadersDecryptionAndAdditionalOptions()
    {
        new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                UserAgent = "FrameFlux/1.0",
                Headers = new Dictionary<string, string>
                {
                    ["Referer"] = "https://example.com/",
                    ["Cookie"] = "sid=abc",
                    ["X-Custom-Header"] = "value"
                }
            },
            Decryption = new MediaDecryptionOptions
            {
                Key = "0123456789ABCDEF0123456789abcdef",
                Keys = new Dictionary<string, string>
                {
                    ["00112233445566778899aabbccddeeff"] = "ffeeddccbbaa99887766554433221100"
                }
            },
            AdditionalInputOptions = new Dictionary<string, string>
            {
                ["probesize"] = "5000000",
                ["headers"] = "X-Raw: 1\r\n"
            }
        }.Validate();

        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { UserAgent = "   " }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { UserAgent = "Bad\r\nAgent" }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Headers = new Dictionary<string, string> { ["Bad Header"] = "value" }
            }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Headers = new Dictionary<string, string> { ["Referer:Injected"] = "value" }
            }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Headers = new Dictionary<string, string>
                {
                    ["Referer"] = "https://a.example",
                    ["referer"] = "https://b.example"
                }
            }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Headers = new Dictionary<string, string> { ["Referer"] = "https://a.example\r\nX-Evil: 1" }
            }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Decryption = new MediaDecryptionOptions { Key = "abc" }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Decryption = new MediaDecryptionOptions { Key = "0x0123456789abcdef0123456789abcdef" }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            Decryption = new MediaDecryptionOptions
            {
                Keys = new Dictionary<string, string>
                {
                    ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"] = "11111111111111111111111111111111",
                    ["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"] = "22222222222222222222222222222222"
                }
            }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            AdditionalInputOptions = new Dictionary<string, string> { [" "] = "1" }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            AdditionalInputOptions = new Dictionary<string, string> { ["bad\nkey"] = "1" }
        }.Validate());
        Assert.Throws<ArgumentException>(() => new MediaOpenOptions
        {
            AdditionalInputOptions = new Dictionary<string, string> { ["probesize"] = null! }
        }.Validate());
    }

    [Fact]
    public void OpenOptions_ValueEqualityAndRedactedToStringWorkForDictionariesAndSecrets()
    {
        var first = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                UserAgent = "FrameFlux/1.0",
                Headers = new Dictionary<string, string>
                {
                    ["Referer"] = "https://example.com",
                    ["Authorization"] = "Bearer super-secret-token"
                }
            },
            Decryption = new MediaDecryptionOptions
            {
                Key = "0123456789abcdef0123456789abcdef",
                Keys = new Dictionary<string, string>
                {
                    ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"] = "11111111111111111111111111111111"
                }
            },
            AdditionalInputOptions = new Dictionary<string, string>
            {
                ["probesize"] = "5000000",
                ["cookies"] = "session=top-secret"
            }
        };
        var second = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                UserAgent = "FrameFlux/1.0",
                Headers = new Dictionary<string, string>
                {
                    ["authorization"] = "Bearer super-secret-token",
                    ["referer"] = "https://example.com"
                }
            },
            Decryption = new MediaDecryptionOptions
            {
                Key = "0123456789ABCDEF0123456789ABCDEF",
                Keys = new Dictionary<string, string>
                {
                    ["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"] = "11111111111111111111111111111111"
                }
            },
            AdditionalInputOptions = new Dictionary<string, string>
            {
                ["cookies"] = "session=top-secret",
                ["probesize"] = "5000000"
            }
        };

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());

        var defaultWithEmpty = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { Headers = new Dictionary<string, string>() },
            Decryption = new MediaDecryptionOptions { Keys = new Dictionary<string, string>() },
            AdditionalInputOptions = new Dictionary<string, string>()
        };
        Assert.Equal(new MediaOpenOptions(), defaultWithEmpty);
        Assert.Equal(new MediaOpenOptions().GetHashCode(), defaultWithEmpty.GetHashCode());

        var text = first.ToString();
        Assert.DoesNotContain("0123456789abcdef", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1111111111111111", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("super-secret-token", text, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret", text, StringComparison.Ordinal);
        Assert.Contains("[Redacted]", text, StringComparison.Ordinal);
    }
}
