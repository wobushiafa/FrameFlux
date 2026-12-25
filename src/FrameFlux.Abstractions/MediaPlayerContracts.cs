using System.Text;

namespace FrameFlux;

public interface IMediaPlayer : IAsyncDisposable
{
    MediaSource? Source { get; }

    MediaOpenOptions Options { get; }

    MediaPlaybackState State { get; }

    MediaCapabilities Capabilities { get; }

    MediaDiagnostics Diagnostics { get; }

    double PlaybackRate
    {
        get => 1d;
        set
        {
            if (value != 1d)
                throw new NotSupportedException("This media player does not support playback-rate changes.");
        }
    }

    bool IsLooping
    {
        get => false;
        set
        {
            if (value)
                throw new NotSupportedException("This media player does not support looping playback.");
        }
    }

    MediaStreamInfo StreamInfo => MediaStreamInfo.Empty;

    bool IsRecording => false;

    MediaRecordingStatistics RecordingStatistics => MediaRecordingStatistics.Empty;

    double Volume { get; set; }

    bool IsMuted { get; set; }

    IMediaVideoOutput? VideoOutput { get; set; }

    TimeSpan Position { get; }

    TimeSpan? Duration { get; }

    event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;

    event EventHandler<MediaPlaybackErrorEventArgs>? Error;

    event EventHandler<MediaVideoFrame>? FrameReceived;

    ValueTask OpenAsync(
        MediaSource source,
        MediaOpenOptions? options = null,
        CancellationToken cancellationToken = default);

    ValueTask PlayAsync(CancellationToken cancellationToken = default);

    ValueTask PauseAsync(CancellationToken cancellationToken = default);

    ValueTask StopAsync(CancellationToken cancellationToken = default);

    ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);

    ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default);

    ValueTask StartRecordingAsync(
        MediaRecordingOptions options,
        CancellationToken cancellationToken = default) =>
        RuntimeCompat.Failure(
            new NotSupportedException("This media player does not support recording."));

    ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default) =>
        RuntimeCompat.Result(MediaRecordingStatistics.Empty);
}

public interface IMediaPlayerFactory
{
    IMediaPlayer Create();
}

public sealed record MediaOpenOptions
{
    public MediaSessionSharingMode SessionSharing { get; init; } = MediaSessionSharingMode.Dedicated;

    public MediaNetworkOptions Network { get; init; } = new();

    public MediaVideoOptions Video { get; init; } = new();

    public MediaAudioOptions Audio { get; init; } = new();

    /// <summary>
    /// Optional decryption configuration for encrypted media containers or streams
    /// (for example MP4/fMP4 CENC streams decrypted by FFmpeg).
    /// </summary>
    public MediaDecryptionOptions? Decryption { get; init; }

    /// <summary>
    /// Optional backend-specific input, protocol, or demuxer options forwarded when opening the stream
    /// (for example FFmpeg <c>avformat_open_input</c> options such as <c>probesize</c>,
    /// <c>analyzeduration</c>, <c>cookies</c>, or <c>http_proxy</c>).
    /// Engines that do not recognize an option ignore it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? AdditionalInputOptions { get; init; }

    public void Validate()
    {
        RuntimeCompat.NotNull(Network, nameof(Network));
        RuntimeCompat.NotNull(Video, nameof(Video));
        RuntimeCompat.NotNull(Audio, nameof(Audio));
        if (!RuntimeCompat.IsDefined(SessionSharing))
        {
            throw new ArgumentOutOfRangeException(
                nameof(SessionSharing),
                SessionSharing,
                "Unsupported session sharing mode.");
        }

        Network.Validate();
        Video.Validate();
        Audio.Validate();
        Decryption?.Validate();
        ValidateAdditionalInputOptions(AdditionalInputOptions);
    }

    public bool Equals(MediaOpenOptions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return SessionSharing == other.SessionSharing &&
            EqualityComparer<MediaNetworkOptions>.Default.Equals(Network, other.Network) &&
            EqualityComparer<MediaVideoOptions>.Default.Equals(Video, other.Video) &&
            EqualityComparer<MediaAudioOptions>.Default.Equals(Audio, other.Audio) &&
            EqualityComparer<MediaDecryptionOptions?>.Default.Equals(
                MediaDecryptionOptions.NormalizeForEquality(Decryption),
                MediaDecryptionOptions.NormalizeForEquality(other.Decryption)) &&
            MediaOptionHelpers.DictionaryEquals(
                AdditionalInputOptions,
                other.AdditionalInputOptions,
                StringComparer.Ordinal,
                StringComparer.Ordinal);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SessionSharing);
        hash.Add(Network);
        hash.Add(Video);
        hash.Add(Audio);
        hash.Add(MediaDecryptionOptions.NormalizeForEquality(Decryption));
        hash.Add(MediaOptionHelpers.GetDictionaryHashCode(
            AdditionalInputOptions,
            StringComparer.Ordinal,
            StringComparer.Ordinal));
        return hash.ToHashCode();
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SessionSharing = ").Append(SessionSharing);
        builder.Append(", Network = ").Append(Network);
        builder.Append(", Video = ").Append(Video);
        builder.Append(", Audio = ").Append(Audio);
        builder.Append(", Decryption = ").Append(Decryption);
        builder.Append(", AdditionalInputOptions = ");
        MediaOptionHelpers.AppendRedactedDictionary(builder, AdditionalInputOptions);
        return true;
    }

    private static void ValidateAdditionalInputOptions(
        IReadOnlyDictionary<string, string>? options)
    {
        if (options is null)
        {
            return;
        }

        foreach (var pair in options)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw new ArgumentException(
                    "Additional input option names cannot be null, empty, or whitespace.",
                    nameof(AdditionalInputOptions));
            }

            if (MediaOptionHelpers.ContainsLineBreakOrNull(pair.Key))
            {
                throw new ArgumentException(
                    $"Additional input option name '{pair.Key}' contains invalid control characters.",
                    nameof(AdditionalInputOptions));
            }

            if (pair.Value is null)
            {
                throw new ArgumentException(
                    $"Additional input option '{pair.Key}' cannot have a null value.",
                    nameof(AdditionalInputOptions));
            }

            if (pair.Value.IndexOf('\0') >= 0)
            {
                throw new ArgumentException(
                    $"Additional input option '{pair.Key}' cannot contain null characters.",
                    nameof(AdditionalInputOptions));
            }
        }
    }
}

/// <summary>
/// Decryption parameters for encrypted media containers or streams
/// (for example MP4/fMP4 CENC streams decrypted by FFmpeg).
/// </summary>
public sealed record MediaDecryptionOptions
{
    /// <summary>
    /// Optional default hexadecimal decryption key (for example a 32-character / 16-byte AES-128 CENC key),
    /// mapped to FFmpeg's <c>decryption_key</c> option.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// Optional per-KID hexadecimal decryption keys (<c>KID -&gt; Key</c>),
    /// mapped to FFmpeg's <c>decryption_keys</c> option.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Keys { get; init; }

    internal bool IsEmpty => Key is null && (Keys is null || Keys.Count == 0);

    internal static MediaDecryptionOptions? NormalizeForEquality(MediaDecryptionOptions? options) =>
        options is { IsEmpty: false } ? options : null;

    internal void Validate()
    {
        if (Key is not null)
        {
            ValidateHexKey(Key, nameof(Key));
        }

        if (Keys is not null)
        {
            var seenKids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Keys)
            {
                ValidateHexKey(pair.Key, nameof(Keys));
                ValidateHexKey(pair.Value, nameof(Keys));
                if (!seenKids.Add(pair.Key))
                {
                    throw new ArgumentException(
                        "Duplicate decryption key identifier detected.",
                        nameof(Keys));
                }
            }
        }
    }

    public bool Equals(MediaDecryptionOptions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase) &&
            MediaOptionHelpers.DictionaryEquals(
                Keys,
                other.Keys,
                StringComparer.OrdinalIgnoreCase,
                StringComparer.OrdinalIgnoreCase);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Key, StringComparer.OrdinalIgnoreCase);
        hash.Add(MediaOptionHelpers.GetDictionaryHashCode(
            Keys,
            StringComparer.OrdinalIgnoreCase,
            StringComparer.OrdinalIgnoreCase));
        return hash.ToHashCode();
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key is null ? "null" : "[Redacted]");
        builder.Append(", Keys = ");
        MediaOptionHelpers.AppendRedactedDictionary(builder, Keys);
        return true;
    }

    private static void ValidateHexKey(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                "Decryption keys must be non-empty even-length hexadecimal strings.",
                parameterName);
        }

        if ((value.Length & 1) != 0)
        {
            throw new ArgumentException(
                "Decryption keys must have an even number of hexadecimal characters.",
                parameterName);
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (!IsHexDigit(value[i]))
            {
                throw new ArgumentException(
                    "Decryption keys must contain only hexadecimal characters (0-9, a-f, A-F).",
                    parameterName);
            }
        }
    }

    private static bool IsHexDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
}

public sealed record MediaNetworkOptions
{
    public MediaTransport Transport { get; init; } = MediaTransport.Automatic;
    public TimeSpan? OpenTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan? EndpointProbeTimeout { get; init; }
    public TimeSpan? ReadTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>HTTP file playback duration to buffer before starting. Zero starts immediately.</summary>
    public TimeSpan InitialBufferDuration { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>HTTP file playback duration to buffer after the packet queue runs dry. Zero resumes immediately.</summary>
    public TimeSpan RebufferDuration { get; init; } = TimeSpan.FromSeconds(2);
    public MediaReconnectOptions Reconnect { get; init; } = new();
    public MediaLatencyMode LatencyMode { get; init; } = MediaLatencyMode.Default;

    /// <summary>
    /// Optional custom User-Agent string sent with network requests (for example HTTP/HTTPS/RTSP).
    /// </summary>
    public string? UserAgent { get; init; }

    /// <summary>
    /// Optional custom HTTP request headers (for example <c>Referer</c>, <c>Cookie</c>, or <c>Authorization</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    internal void Validate()
    {
        ValidateEnum(Transport, nameof(Transport));
        ValidateEnum(LatencyMode, nameof(LatencyMode));
        ValidatePositiveTimeout(OpenTimeout, nameof(OpenTimeout));
        ValidatePositiveTimeout(EndpointProbeTimeout, nameof(EndpointProbeTimeout));
        ValidatePositiveTimeout(ReadTimeout, nameof(ReadTimeout));
        ValidateBufferDuration(InitialBufferDuration, nameof(InitialBufferDuration));
        ValidateBufferDuration(RebufferDuration, nameof(RebufferDuration));
        RuntimeCompat.NotNull(Reconnect, nameof(Reconnect));
        Reconnect.Validate();
        ValidateUserAgent(UserAgent);
        ValidateHeaders(Headers);
    }

    public bool Equals(MediaNetworkOptions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Transport == other.Transport &&
            OpenTimeout == other.OpenTimeout &&
            EndpointProbeTimeout == other.EndpointProbeTimeout &&
            ReadTimeout == other.ReadTimeout &&
            InitialBufferDuration == other.InitialBufferDuration &&
            RebufferDuration == other.RebufferDuration &&
            EqualityComparer<MediaReconnectOptions>.Default.Equals(Reconnect, other.Reconnect) &&
            LatencyMode == other.LatencyMode &&
            string.Equals(UserAgent, other.UserAgent, StringComparison.Ordinal) &&
            MediaOptionHelpers.DictionaryEquals(
                Headers,
                other.Headers,
                StringComparer.OrdinalIgnoreCase,
                StringComparer.Ordinal);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Transport);
        hash.Add(OpenTimeout);
        hash.Add(EndpointProbeTimeout);
        hash.Add(ReadTimeout);
        hash.Add(InitialBufferDuration);
        hash.Add(RebufferDuration);
        hash.Add(Reconnect);
        hash.Add(LatencyMode);
        hash.Add(UserAgent, StringComparer.Ordinal);
        hash.Add(MediaOptionHelpers.GetDictionaryHashCode(
            Headers,
            StringComparer.OrdinalIgnoreCase,
            StringComparer.Ordinal));
        return hash.ToHashCode();
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Transport = ").Append(Transport);
        builder.Append(", OpenTimeout = ").Append(OpenTimeout);
        builder.Append(", EndpointProbeTimeout = ").Append(EndpointProbeTimeout);
        builder.Append(", ReadTimeout = ").Append(ReadTimeout);
        builder.Append(", InitialBufferDuration = ").Append(InitialBufferDuration);
        builder.Append(", RebufferDuration = ").Append(RebufferDuration);
        builder.Append(", Reconnect = ").Append(Reconnect);
        builder.Append(", LatencyMode = ").Append(LatencyMode);
        builder.Append(", UserAgent = ").Append(UserAgent);
        builder.Append(", Headers = ");
        MediaOptionHelpers.AppendRedactedDictionary(builder, Headers);
        return true;
    }

    private static void ValidateUserAgent(string? userAgent)
    {
        if (userAgent is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(userAgent))
        {
            throw new ArgumentException(
                "User-Agent cannot be empty or whitespace.",
                nameof(UserAgent));
        }

        if (MediaOptionHelpers.ContainsLineBreakOrNull(userAgent))
        {
            throw new ArgumentException(
                "User-Agent cannot contain CR, LF, or null characters.",
                nameof(UserAgent));
        }
    }

    private static void ValidateHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in headers)
        {
            if (string.IsNullOrEmpty(pair.Key) || !IsValidHttpHeaderName(pair.Key))
            {
                throw new ArgumentException(
                    $"Invalid HTTP header name '{pair.Key}'.",
                    nameof(Headers));
            }

            if (!seenNames.Add(pair.Key))
            {
                throw new ArgumentException(
                    $"Duplicate HTTP header name '{pair.Key}'.",
                    nameof(Headers));
            }

            if (pair.Value is null)
            {
                throw new ArgumentException(
                    $"HTTP header '{pair.Key}' cannot have a null value.",
                    nameof(Headers));
            }

            if (MediaOptionHelpers.ContainsLineBreakOrNull(pair.Value))
            {
                throw new ArgumentException(
                    $"HTTP header '{pair.Key}' cannot contain CR, LF, or null characters.",
                    nameof(Headers));
            }
        }
    }

    private static bool IsValidHttpHeaderName(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var isTokenChar =
                c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or
                    '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or
                    '^' or '_' or '`' or '|' or '~';
            if (!isTokenChar)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateBufferDuration(TimeSpan value, string parameterName)
    {
        if (value < TimeSpan.Zero || value > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(parameterName, value,
                "HTTP media buffer duration must be between zero and 30 seconds.");
    }

    private static void ValidatePositiveTimeout(TimeSpan? value, string parameterName)
    {
        if (value is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(parameterName, timeout, "Timeout must be greater than zero.");
    }

    private static void ValidateEnum<TEnum>(TEnum value, string parameterName) where TEnum : struct, Enum
    {
        if (!RuntimeCompat.IsDefined(value))
            throw new ArgumentOutOfRangeException(parameterName, value, "Unsupported enum value.");
    }
}

internal static class MediaOptionHelpers
{
    internal static bool ContainsLineBreakOrNull(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is '\r' or '\n' or '\0')
            {
                return true;
            }
        }

        return false;
    }

    internal static bool DictionaryEquals(
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right,
        StringComparer keyComparer,
        StringComparer valueComparer)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (leftCount == 0)
        {
            return true;
        }

        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return ContainsAllEntries(left!, right!, keyComparer, valueComparer) &&
            ContainsAllEntries(right!, left!, keyComparer, valueComparer);
    }

    private static bool ContainsAllEntries(
        IReadOnlyDictionary<string, string> source,
        IReadOnlyDictionary<string, string> target,
        StringComparer keyComparer,
        StringComparer valueComparer)
    {
        foreach (var pair in source)
        {
            if (!TryGetValueWithComparer(target, pair.Key, keyComparer, out var targetValue) ||
                !valueComparer.Equals(pair.Value, targetValue))
            {
                return false;
            }
        }

        return true;
    }

    internal static int GetDictionaryHashCode(
        IReadOnlyDictionary<string, string>? dictionary,
        StringComparer keyComparer,
        StringComparer valueComparer)
    {
        if (dictionary is null || dictionary.Count == 0)
        {
            return 0;
        }

        var sum = 0;
        foreach (var pair in dictionary)
        {
            var entryHash = HashCode.Combine(
                pair.Key is null ? 0 : keyComparer.GetHashCode(pair.Key),
                pair.Value is null ? 0 : valueComparer.GetHashCode(pair.Value));
            unchecked
            {
                sum += entryHash;
            }
        }

        return HashCode.Combine(dictionary.Count, sum);
    }

    internal static void AppendRedactedDictionary(
        StringBuilder builder,
        IReadOnlyDictionary<string, string>? dictionary)
    {
        if (dictionary is null)
        {
            builder.Append("null");
            return;
        }

        if (dictionary.Count == 0)
        {
            builder.Append("[]");
            return;
        }

        builder.Append('[').Append(dictionary.Count).Append(" redacted]");
    }

    private static bool TryGetValueWithComparer(
        IReadOnlyDictionary<string, string> dictionary,
        string key,
        StringComparer keyComparer,
        out string? value)
    {
        if (dictionary is Dictionary<string, string> concrete &&
            Equals(concrete.Comparer, keyComparer))
        {
            return concrete.TryGetValue(key, out value);
        }

        if (dictionary.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var pair in dictionary)
        {
            if (keyComparer.Equals(pair.Key, key))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}

public sealed record MediaReconnectOptions
{
    public bool IsEnabled { get; init; } = true;
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan MaximumDelay { get; init; } = TimeSpan.FromMinutes(1);
    public int? MaximumAttempts { get; init; }

    internal void Validate()
    {
        if (InitialDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(InitialDelay), InitialDelay, "Delay cannot be negative.");
        if (MaximumDelay < InitialDelay)
            throw new ArgumentOutOfRangeException(nameof(MaximumDelay), MaximumDelay, "Maximum delay cannot be less than the initial delay.");
        if (MaximumAttempts < 0)
            throw new ArgumentOutOfRangeException(nameof(MaximumAttempts), MaximumAttempts, "Maximum attempts cannot be negative.");
    }
}

public sealed record MediaVideoOptions
{
    internal const int MaximumExtraHardwareFrames = 32;

    public MediaVideoDecodingPolicy DecodingPolicy { get; init; } = MediaVideoDecodingPolicy.Automatic;
    public int? MaximumWidth { get; init; }
    public int? MaximumHeight { get; init; }
    public double? MaximumFrameRate { get; init; }
    public MediaSnapshotPolicy SnapshotPolicy { get; init; } = MediaSnapshotPolicy.Disabled;

    /// <summary>
    /// High-level hardware memory and rendering preset balancing single-stream headroom
    /// (<see cref="MediaHardwareMemoryProfile.HighQuality"/>) and multi-stream density
    /// (<see cref="MediaHardwareMemoryProfile.LowMemory"/>). Both <see cref="MediaHardwareMemoryProfile.Balanced"/>
    /// and <see cref="MediaHardwareMemoryProfile.HighQuality"/> preserve native source resolution.
    /// Defaults to <see cref="MediaHardwareMemoryProfile.Balanced"/>.
    /// </summary>
    public MediaHardwareMemoryProfile HardwareMemoryProfile { get; init; } =
        MediaHardwareMemoryProfile.Balanced;

    /// <summary>
    /// Controls whether hardware decoder devices (such as Windows D3D11 or Linux VAAPI)
    /// are shared across streams or isolated per stream. Defaults to
    /// <see cref="MediaHardwareDeviceSharing.Automatic"/>, which shares a hardware device
    /// across streams with automatic failure recovery; set to
    /// <see cref="MediaHardwareDeviceSharing.Dedicated"/> to isolate each stream on its own device.
    /// </summary>
    public MediaHardwareDeviceSharing HardwareDeviceSharing { get; init; } =
        MediaHardwareDeviceSharing.Automatic;

    /// <summary>
    /// Controls how intermediate GPU composition textures are sized relative to the source
    /// frame and control viewport. Defaults to
    /// <see cref="MediaCompositionScalingMode.Automatic"/>, which follows
    /// <see cref="HardwareMemoryProfile"/>.
    /// </summary>
    public MediaCompositionScalingMode CompositionScalingMode { get; init; } =
        MediaCompositionScalingMode.Automatic;

    /// <summary>
    /// Optional explicit number of extra hardware decoder surfaces reserved for queued/presented
    /// frames (0..32). When <c>null</c>, FrameFlux picks a lean default based on
    /// <see cref="HardwareMemoryProfile"/> and <see cref="MediaOpenOptions.SessionSharing"/>.
    /// </summary>
    public int? ExtraHardwareFrames { get; init; }

    public MediaHardwareDeviceSharing ResolveHardwareDeviceSharing() =>
        HardwareDeviceSharing == MediaHardwareDeviceSharing.Dedicated
            ? MediaHardwareDeviceSharing.Dedicated
            : MediaHardwareDeviceSharing.Shared;

    public MediaCompositionScalingMode ResolveCompositionScalingMode() =>
        CompositionScalingMode != MediaCompositionScalingMode.Automatic
            ? CompositionScalingMode
            : HardwareMemoryProfile == MediaHardwareMemoryProfile.LowMemory
                ? MediaCompositionScalingMode.ViewportAdaptive
                : MediaCompositionScalingMode.SourceResolution;

    public int ResolveExtraHardwareFrames(
        MediaSessionSharingMode sessionSharing = MediaSessionSharingMode.Dedicated) =>
        ExtraHardwareFrames ?? (HardwareMemoryProfile, sessionSharing) switch
        {
            (MediaHardwareMemoryProfile.HighQuality, _) => 8,
            (MediaHardwareMemoryProfile.LowMemory, MediaSessionSharingMode.Shared) => 4,
            (MediaHardwareMemoryProfile.LowMemory, _) => 2,
            (_, MediaSessionSharingMode.Shared) => 8,
            _ => 3
        };

    internal void Validate()
    {
        ValidateEnum(DecodingPolicy, nameof(DecodingPolicy));
        ValidateEnum(SnapshotPolicy, nameof(SnapshotPolicy));
        ValidateEnum(HardwareMemoryProfile, nameof(HardwareMemoryProfile));
        ValidateEnum(HardwareDeviceSharing, nameof(HardwareDeviceSharing));
        ValidateEnum(CompositionScalingMode, nameof(CompositionScalingMode));
        ValidatePositive(MaximumWidth, nameof(MaximumWidth));
        ValidatePositive(MaximumHeight, nameof(MaximumHeight));
        if (ExtraHardwareFrames is < 0 or > MaximumExtraHardwareFrames)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ExtraHardwareFrames),
                ExtraHardwareFrames,
                $"Extra hardware frames must be between 0 and {MaximumExtraHardwareFrames}.");
        }
        if (MaximumFrameRate is { } frameRate &&
            (frameRate <= 0 || double.IsNaN(frameRate) || double.IsInfinity(frameRate)))
            throw new ArgumentOutOfRangeException(nameof(MaximumFrameRate), frameRate, "Maximum frame rate must be finite and greater than zero.");
    }

    private static void ValidatePositive(int? value, string parameterName)
    {
        if (value is <= 0)
            throw new ArgumentOutOfRangeException(parameterName, value, "Value must be greater than zero.");
    }

    private static void ValidateEnum<TEnum>(TEnum value, string parameterName) where TEnum : struct, Enum
    {
        if (!RuntimeCompat.IsDefined(value))
            throw new ArgumentOutOfRangeException(parameterName, value, "Unsupported enum value.");
    }
}

public sealed record MediaAudioOptions
{
    public bool IsEnabled { get; init; } = true;

    public double GainDecibels { get; init; }

    public string? OutputDeviceId { get; init; }

    public TimeSpan BufferDuration { get; init; } = TimeSpan.FromMilliseconds(100);

    internal void Validate()
    {
        if (!double.IsFinite(GainDecibels) ||
            GainDecibels is < -60d or > 24d)
        {
            throw new ArgumentOutOfRangeException(
                nameof(GainDecibels),
                GainDecibels,
                "Audio gain must be finite and between -60 dB and +24 dB.");
        }

        if (OutputDeviceId is not null && string.IsNullOrWhiteSpace(OutputDeviceId))
        {
            throw new ArgumentException(
                "Audio output device ID cannot be empty or whitespace.",
                nameof(OutputDeviceId));
        }

        if (BufferDuration < TimeSpan.FromMilliseconds(10) ||
            BufferDuration > TimeSpan.FromSeconds(2))
        {
            throw new ArgumentOutOfRangeException(
                nameof(BufferDuration),
                BufferDuration,
                "Audio buffer duration must be between 10 milliseconds and 2 seconds.");
        }
    }
}

public enum MediaSessionSharingMode
{
    Dedicated,
    Shared
}

public enum MediaTransport
{
    Automatic,
    Tcp,
    Udp,
    HttpTunnel,
    HttpsTunnel
}

public enum MediaLatencyMode
{
    Default,
    Low
}

public enum MediaVideoDecodingPolicy
{
    Automatic,
    SoftwareOnly,
    HardwarePreferred,
    HardwareRequired
}

public enum MediaHardwareMemoryProfile
{
    Balanced,
    HighQuality,
    LowMemory
}

public enum MediaHardwareDeviceSharing
{
    Automatic,
    Shared,
    Dedicated
}

public enum MediaCompositionScalingMode
{
    Automatic,
    SourceResolution,
    ViewportAdaptive
}

public enum MediaSnapshotPolicy
{
    Disabled,
    KeepLatestFrame,
    OnDemand
}

public enum MediaVideoPresentationMode
{
    Automatic,
    SoftwareBitmap,
    NativeSurface,
    GpuComposition
}

public sealed record MediaCapabilities(
    bool IsLive,
    bool CanPause,
    bool CanSeek,
    bool CanChangePlaybackRate,
    bool CanCaptureSnapshots)
{
    public bool CanLoop => !IsLive && CanSeek;

    public bool CanRecord { get; init; }

    public static MediaCapabilities None { get; } = new(false, false, false, false, false);
}

public sealed record MediaStreamInfo(
    int VideoWidth,
    int VideoHeight,
    double VideoFrameRate,
    string? VideoCodec,
    string? AudioCodec,
    int AudioSampleRate,
    int AudioChannels,
    int VideoRotationDegrees = 0)
{
    public static MediaStreamInfo Empty { get; } = new(0, 0, 0d, null, null, 0, 0, 0);
}

public enum MediaPixelFormat
{
    Unknown,
    Bgra32,
    Yuv420P,
    Nv12,
    Nv21
}

public enum MediaFrameStorageKind
{
    CpuMemory,
    D3D11Texture,
    DmaBuf
}

public readonly record struct MediaCpuFrameBuffer(
    IntPtr Buffer,
    int Size,
    IntPtr Plane0,
    IntPtr Plane1,
    IntPtr Plane2,
    int Plane0Stride,
    int Plane1Stride,
    int Plane2Stride);

public readonly record struct MediaD3D11TextureBuffer(
    IntPtr Texture,
    int ArraySlice);

public readonly record struct MediaDmaBufObject(
    int FileDescriptor,
    long Size,
    ulong FormatModifier);

public readonly record struct MediaDmaBufPlane(
    int ObjectIndex,
    int Offset,
    int Pitch);

public readonly record struct MediaDmaBufLayer(
    uint Format,
    ReadOnlyMemory<MediaDmaBufPlane> Planes);

public readonly record struct MediaDmaBufFrameBuffer(
    ReadOnlyMemory<MediaDmaBufObject> Objects,
    ReadOnlyMemory<MediaDmaBufLayer> Layers);

public interface IMediaFrameLease : IDisposable
{
    int Width { get; }

    int Height { get; }

    MediaFrameStorageKind StorageKind { get; }

    MediaPixelFormat PixelFormat { get; }

    bool TryGetCpuBuffer(out MediaCpuFrameBuffer buffer);

    bool TryGetD3D11Texture(out MediaD3D11TextureBuffer texture);

    bool TryGetDmaBuf(out MediaDmaBufFrameBuffer dmaBuf)
    {
        dmaBuf = default;
        return false;
    }
}

public interface IMediaVideoOutput
{
    MediaFrameStorageKind PreferredFrameStorage { get; }

    bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat);

    // Return true only after accepting ownership. On false or exception, the caller retains ownership.
    bool TryPresent(IMediaFrameLease frame);
}

public sealed record MediaVideoFrame(
    ReadOnlyMemory<byte> Data,
    int Width,
    int Height,
    int Stride,
    MediaPixelFormat PixelFormat,
    long Sequence,
    DateTimeOffset CapturedAt);

public sealed record MediaSnapshot(
    ReadOnlyMemory<byte> Data,
    int Width,
    int Height,
    int Stride,
    MediaPixelFormat PixelFormat,
    DateTimeOffset CapturedAt)
{
    public byte[] EncodePng() => MediaSnapshotEncoder.EncodePng(this);

    public byte[] EncodeBmp() => MediaSnapshotEncoder.EncodeBmp(this);

    public ValueTask SavePngAsync(string path, CancellationToken cancellationToken = default) =>
        MediaSnapshotEncoder.SavePngAsync(this, path, cancellationToken);

    public ValueTask SaveBmpAsync(string path, CancellationToken cancellationToken = default) =>
        MediaSnapshotEncoder.SaveBmpAsync(this, path, cancellationToken);

    public ValueTask SaveAsync(string path, CancellationToken cancellationToken = default) =>
        MediaSnapshotEncoder.SaveAsync(this, path, cancellationToken);
}

public sealed record MediaDiagnostics(
    bool IsHardwareVideoDecodingActive,
    string VideoDecoderDiagnostics,
    double ReadMilliseconds,
    double DecodeMilliseconds,
    int PerformanceSampleCount,
    string? LastError)
{
    public MediaAudioDiagnostics Audio { get; init; } = MediaAudioDiagnostics.Empty;

    public MediaSynchronizationDiagnostics Synchronization { get; init; } =
        MediaSynchronizationDiagnostics.Empty;

    public MediaReconnectDiagnostics Reconnect { get; init; } =
        MediaReconnectDiagnostics.Empty;

    public static MediaDiagnostics Empty { get; } = new(
        false,
        "N/A",
        0,
        0,
        0,
        null);
}

public sealed record MediaReconnectDiagnostics(
    int ConsecutiveFailures,
    int TotalAttempts,
    int RecoveryCount,
    TimeSpan NextDelay)
{
    public static MediaReconnectDiagnostics Empty { get; } = new(
        0,
        0,
        0,
        TimeSpan.Zero);
}

public sealed record MediaSynchronizationDiagnostics(
    TimeSpan? AudioPosition,
    TimeSpan? VideoPosition,
    TimeSpan? AudioVideoOffset,
    int DroppedVideoFrames,
    int DelayedVideoFrames,
    int ClockResetCount)
{
    public static MediaSynchronizationDiagnostics Empty { get; } = new(
        null,
        null,
        null,
        0,
        0,
        0);
}

public sealed record MediaAudioDiagnostics(
    string Backend,
    string? OutputDeviceId,
    string? OutputDeviceName,
    int SampleRate,
    int Channels,
    TimeSpan ConfiguredBufferDuration,
    TimeSpan QueuedDuration,
    bool IsOperational,
    int RecoveryCount,
    string? LastError)
{
    public static MediaAudioDiagnostics Empty { get; } = new(
        "None",
        null,
        null,
        0,
        0,
        TimeSpan.Zero,
        TimeSpan.Zero,
        false,
        0,
        null);
}
