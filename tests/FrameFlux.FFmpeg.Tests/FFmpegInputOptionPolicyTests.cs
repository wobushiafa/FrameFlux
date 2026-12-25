using Xunit;

namespace FrameFlux.FFmpeg.Tests;

public sealed class FFmpegInputOptionPolicyTests
{
    [Fact]
    public void LowLatencyUsesReferenceFrameSafeOptions()
    {
        var options = FFmpegInputOptionPolicy.GetLowLatencyOptions(enabled: true);

        Assert.Equal("low_delay", Assert.Single(options, option => option.Key == "flags").Value);
        Assert.Equal("500000", Assert.Single(options, option => option.Key == "max_delay").Value);
        Assert.DoesNotContain(options, option =>
            option.Key == "fflags" && option.Value.Contains("nobuffer", StringComparison.Ordinal));
    }

    [Fact]
    public void HlsDoesNotUseRtspLowLatencyOptions()
    {
        Assert.Empty(FFmpegInputOptionPolicy.GetLowLatencyOptions(
            enabled: true,
            isHls: true));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    public void PacketPrefetch_IncludesHlsAndHttpMedia(
        bool isHls,
        bool isHttpMedia,
        bool isPacketReader,
        bool expected)
    {
        Assert.Equal(
            expected,
            FFmpegInputOptionPolicy.ShouldPrefetchPackets(isHls, isHttpMedia, isPacketReader));
    }

    [Fact]
    public void HttpMediaDoesNotUseRtspLowLatencyOptions()
    {
        Assert.Empty(FFmpegInputOptionPolicy.GetLowLatencyOptions(
            enabled: true,
            isHls: false,
            isHttpMedia: true));
    }

    [Fact]
    public void DisabledLowLatencyDoesNotAddOptions()
    {
        Assert.Empty(FFmpegInputOptionPolicy.GetLowLatencyOptions(enabled: false));
    }

    [Fact]
    public void BuildCustomInputOptions_MapsUserAgentHeadersDecryptionAndAdditionalOptions()
    {
        var options = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                UserAgent = "FrameFluxTest/1.0",
                Headers = new Dictionary<string, string>
                {
                    ["Referer"] = "https://example.com/watch",
                    ["User-Agent"] = "DuplicateUaShouldBeSkipped/0.1",
                    ["X-Token"] = "abc123"
                }
            },
            Decryption = new MediaDecryptionOptions
            {
                Key = "76A6C65C5EA762046BD749A2E632CCBB",
                Keys = new Dictionary<string, string>
                {
                    ["BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"] = "22222222222222222222222222222222",
                    ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"] = "11111111111111111111111111111111"
                }
            },
            AdditionalInputOptions = new Dictionary<string, string>
            {
                ["probesize"] = "5000000",
                ["user_agent"] = "ShouldBeOverriddenByTypedUserAgent",
                ["decryption_key"] = "00000000000000000000000000000000"
            }
        };

        var built = FFmpegInputOptionPolicy.BuildCustomInputOptions(options);
        var map = built.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        Assert.Equal("5000000", map["probesize"]);
        Assert.Equal("FrameFluxTest/1.0", map["user_agent"]);
        Assert.Equal("76a6c65c5ea762046bd749a2e632ccbb", map["decryption_key"]);
        Assert.Equal(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa=11111111111111111111111111111111:" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb=22222222222222222222222222222222",
            map["decryption_keys"]);
        Assert.Contains("Referer: https://example.com/watch\r\n", map["headers"], StringComparison.Ordinal);
        Assert.Contains("X-Token: abc123\r\n", map["headers"], StringComparison.Ordinal);
        Assert.DoesNotContain("User-Agent:", map["headers"], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("\r\n", map["headers"], StringComparison.Ordinal);
    }

    [Fact]
    public void BuildCustomInputOptions_PromotesUserAgentFromHeadersWhenTypedUserAgentUnset()
    {
        var options = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                Headers = new Dictionary<string, string>
                {
                    ["user-agent"] = "HeaderUA/2.0",
                    ["Referer"] = "https://cdn.example.com"
                }
            }
        };

        var map = FFmpegInputOptionPolicy.BuildCustomInputOptions(options)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        Assert.Equal("HeaderUA/2.0", map["user_agent"]);
        Assert.Equal("Referer: https://cdn.example.com\r\n", map["headers"]);
    }

    [Fact]
    public void BuildOpenInputOptions_AllowsAdditionalOptionsOverrideAndProtectsAndroidCaBundle()
    {
        var custom = FFmpegInputOptionPolicy.BuildCustomInputOptions(new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { UserAgent = "Player/3.0" },
            Decryption = new MediaDecryptionOptions { Key = "0123456789abcdef0123456789abcdef" },
            AdditionalInputOptions = new Dictionary<string, string>
            {
                ["reconnect"] = "0",
                ["ca_file"] = "",
                ["probesize"] = "1048576"
            }
        });

        var effective = FFmpegInputOptionPolicy.BuildOpenInputOptions(
            url: "https://example.com/encrypted.mp4",
            transport: "tcp",
            openTimeoutMilliseconds: 5000,
            readTimeoutMilliseconds: 8000,
            lowLatency: false,
            androidCaBundlePath: "/tmp/android-ca.pem",
            customInputOptions: custom);

        var map = effective.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("0", map["reconnect"]);
        Assert.Equal("1048576", map["probesize"]);
        Assert.Equal("/tmp/android-ca.pem", map["ca_file"]);
        Assert.Equal("Player/3.0", map["user_agent"]);
        Assert.Equal("0123456789abcdef0123456789abcdef", map["decryption_key"]);
        Assert.Equal("5000000", map["timeout"]);
        Assert.Equal("8000000", map["rw_timeout"]);
    }

    [Fact]
    public void CreateImmutableOptionsSnapshot_IsolatesCallerDictionaryMutations()
    {
        var headers = new Dictionary<string, string> { ["Referer"] = "https://initial.example" };
        var keys = new Dictionary<string, string>
        {
            ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"] = "11111111111111111111111111111111"
        };
        var extra = new Dictionary<string, string> { ["probesize"] = "1000" };
        var original = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions { Headers = headers },
            Decryption = new MediaDecryptionOptions { Keys = keys },
            AdditionalInputOptions = extra
        };

        var snapshot = FFmpegInputOptionPolicy.CreateImmutableOptionsSnapshot(original);
        headers["Referer"] = "https://mutated.example";
        keys["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"] = "ffffffffffffffffffffffffffffffff";
        extra["probesize"] = "9999";

        Assert.Equal("https://initial.example", snapshot.Network.Headers!["Referer"]);
        Assert.Equal(
            "11111111111111111111111111111111",
            snapshot.Decryption!.Keys!["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]);
        Assert.Equal("1000", snapshot.AdditionalInputOptions!["probesize"]);
    }
}
