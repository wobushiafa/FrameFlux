using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace FrameFlux.FFmpeg;

internal static class FFmpegInputOptionPolicy
{
    // `fflags=nobuffer` can discard packets queued during stream probing, leaving
    // inter-frame codecs without the reference frames required to begin decoding.
    private static readonly KeyValuePair<string, string>[] SafeLowLatencyOptions =
    [
        new("flags", "low_delay"),
        new("max_delay", "500000")
    ];

    internal static IReadOnlyList<KeyValuePair<string, string>> GetLowLatencyOptions(
        bool enabled,
        bool isHls = false,
        bool isHttpMedia = false) =>
        enabled && !isHls && !isHttpMedia ? SafeLowLatencyOptions : [];

    internal static bool ShouldPrefetchPackets(bool isHls, bool isPacketReader) =>
        ShouldPrefetchPackets(isHls, isHttpMedia: false, isPacketReader);

    internal static bool ShouldPrefetchPackets(bool isHls, bool isHttpMedia, bool isPacketReader) =>
        (isHls || isHttpMedia) && !isPacketReader;

    internal static MediaOpenOptions CreateImmutableOptionsSnapshot(MediaOpenOptions options)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        var headers = CopyDictionary(options.Network.Headers, StringComparer.OrdinalIgnoreCase);
        var decryptionKeys = options.Decryption is { } decryption
            ? CopyDictionary(decryption.Keys, StringComparer.OrdinalIgnoreCase)
            : null;
        var additionalOptions = CopyDictionary(
            options.AdditionalInputOptions,
            StringComparer.Ordinal);
        return options with
        {
            Network = options.Network with { Headers = headers },
            Decryption = options.Decryption is null
                ? null
                : options.Decryption with { Keys = decryptionKeys },
            AdditionalInputOptions = additionalOptions
        };
    }

    internal static IReadOnlyList<KeyValuePair<string, string>> BuildCustomInputOptions(
        MediaOpenOptions options)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        var entries = new List<KeyValuePair<string, string>>();
        if (options.AdditionalInputOptions is { Count: > 0 } additional)
        {
            foreach (var pair in additional)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                {
                    SetOrUpdate(entries, pair.Key, pair.Value);
                }
            }
        }

        string? resolvedUserAgent = options.Network.UserAgent;
        string? headerUserAgent = null;
        StringBuilder? headerBuilder = null;
        if (options.Network.Headers is { Count: > 0 } headers)
        {
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    if (resolvedUserAgent is null && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        headerUserAgent = pair.Value;
                        continue;
                    }

                    if (resolvedUserAgent is not null)
                    {
                        continue;
                    }
                }

                headerBuilder ??= new StringBuilder();
                headerBuilder.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
            }
        }

        resolvedUserAgent ??= headerUserAgent;
        if (!string.IsNullOrWhiteSpace(resolvedUserAgent))
        {
            SetOrUpdate(entries, "user_agent", resolvedUserAgent);
        }

        if (headerBuilder is { Length: > 0 })
        {
            SetOrUpdate(entries, "headers", headerBuilder.ToString());
        }

        if (options.Decryption is { } decryption)
        {
            if (!string.IsNullOrWhiteSpace(decryption.Key))
            {
                SetOrUpdate(entries, "decryption_key", decryption.Key.ToLowerInvariant());
            }

            if (decryption.Keys is { Count: > 0 } keys)
            {
                var keyEntries = keys
                    .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair =>
                        $"{pair.Key.ToLowerInvariant()}={pair.Value.ToLowerInvariant()}");
                SetOrUpdate(entries, "decryption_keys", string.Join(":", keyEntries));
            }
        }

        return entries.Count == 0 ? [] : entries.ToArray();
    }

    internal static IReadOnlyList<KeyValuePair<string, string>> BuildOpenInputOptions(
        string? url,
        string? transport,
        int openTimeoutMilliseconds,
        int readTimeoutMilliseconds,
        bool lowLatency,
        string? androidCaBundlePath,
        IReadOnlyList<KeyValuePair<string, string>>? customInputOptions = null)
    {
        var entries = new List<KeyValuePair<string, string>>();
        var hasUri = Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var isHls = hasUri && uri is not null && FfmpegSource.IsHls(uri);
        var isHttpMedia = hasUri && uri is not null && FfmpegSource.IsHttpMedia(uri);
        var resolvedTransport = string.IsNullOrWhiteSpace(transport) ? "tcp" : transport;

        if (hasUri && uri is not null && uri.Scheme is "rtsp" or "rtsps")
        {
            SetOrUpdate(entries, "rtsp_transport", resolvedTransport);
            if (!string.IsNullOrWhiteSpace(androidCaBundlePath) &&
                (uri.Scheme is "rtsps" ||
                 string.Equals(resolvedTransport, "https", StringComparison.OrdinalIgnoreCase)))
            {
                SetOrUpdate(entries, "ca_file", androidCaBundlePath);
            }
        }

        if (hasUri && uri is not null && uri.Scheme is "http" or "https")
        {
            SetOrUpdate(entries, "buffer_size", "4194304");
            SetOrUpdate(entries, "reconnect", "1");
            SetOrUpdate(entries, "reconnect_streamed", "1");
            SetOrUpdate(entries, "reconnect_delay_max", "5");
            if (!string.IsNullOrWhiteSpace(androidCaBundlePath) && uri.Scheme is "https")
            {
                SetOrUpdate(entries, "ca_file", androidCaBundlePath);
            }
        }

        if (openTimeoutMilliseconds > 0)
        {
            SetOrUpdate(
                entries,
                "timeout",
                checked((long)openTimeoutMilliseconds * 1000).ToString(CultureInfo.InvariantCulture));
        }

        if (readTimeoutMilliseconds > 0)
        {
            SetOrUpdate(
                entries,
                "rw_timeout",
                checked((long)readTimeoutMilliseconds * 1000).ToString(CultureInfo.InvariantCulture));
        }

        foreach (var option in GetLowLatencyOptions(lowLatency, isHls, isHttpMedia))
        {
            SetOrUpdate(entries, option.Key, option.Value);
        }

        if (customInputOptions is { Count: > 0 })
        {
            for (var i = 0; i < customInputOptions.Count; i++)
            {
                var option = customInputOptions[i];
                if (string.IsNullOrWhiteSpace(option.Key) || option.Value is null)
                {
                    continue;
                }

                if (string.Equals(option.Key, "ca_file", StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(option.Value) &&
                    !string.IsNullOrWhiteSpace(androidCaBundlePath))
                {
                    continue;
                }

                SetOrUpdate(entries, option.Key, option.Value);
            }
        }

        return entries;
    }

    private static IReadOnlyDictionary<string, string>? CopyDictionary(
        IReadOnlyDictionary<string, string>? source,
        StringComparer keyComparer)
    {
        if (source is null || source.Count == 0)
        {
            return null;
        }

        var copy = new Dictionary<string, string>(source.Count, keyComparer);
        foreach (var pair in source)
        {
            copy[pair.Key] = pair.Value;
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }

    private static void SetOrUpdate(
        List<KeyValuePair<string, string>> entries,
        string key,
        string value)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Key, key, StringComparison.Ordinal))
            {
                entries[i] = new KeyValuePair<string, string>(key, value);
                return;
            }
        }

        entries.Add(new KeyValuePair<string, string>(key, value));
    }
}
