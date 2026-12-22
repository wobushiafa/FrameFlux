namespace FrameFlux.WebRtc;

/// <summary>
/// Helper methods for constructing <see cref="MediaSource"/> instances suitable for WebRTC playback.
/// </summary>
public static class WebRtcSource
{
    /// <summary>
    /// Creates a <see cref="MediaSource"/> from a raw SDP string (encoded into a data URI).
    /// </summary>
    public static MediaSource FromSdp(string sdp)
    {
        RuntimeCompat.NotBlank(sdp, nameof(sdp));
        return MediaSource.FromUri(new Uri("data:application/sdp;utf-8," + Uri.EscapeDataString(sdp)));
    }

    /// <summary>
    /// Creates a <see cref="MediaSource"/> from a JSON string containing SDP and/or ICE servers.
    /// </summary>
    public static MediaSource FromJson(string json)
    {
        RuntimeCompat.NotBlank(json, nameof(json));
        return MediaSource.FromUri(new Uri("data:application/json;utf-8," + Uri.EscapeDataString(json)));
    }

    /// <summary>
    /// Creates a <see cref="MediaSource"/> from a WHEP endpoint URL.
    /// </summary>
    public static MediaSource FromWhep(string url)
    {
        RuntimeCompat.NotBlank(url, nameof(url));
        return MediaSource.Parse(url);
    }

    /// <summary>
    /// Creates a <see cref="MediaSource"/> from a WHEP endpoint URI.
    /// </summary>
    public static MediaSource FromWhep(Uri uri)
    {
        RuntimeCompat.NotNull(uri, nameof(uri));
        return MediaSource.FromUri(uri);
    }

    /// <summary>
    /// Creates a <see cref="MediaSource"/> from a local file containing SDP or JSON configuration.
    /// </summary>
    public static MediaSource FromFile(string filePath)
    {
        RuntimeCompat.NotBlank(filePath, nameof(filePath));
        return MediaSource.FromFile(filePath);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="source"/> targets a recognized WebRTC endpoint.
    /// </summary>
    public static bool IsWebRtcSource(MediaSource? source) =>
        source is not null && IsWebRtcSource(source.Uri);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="uri"/> targets a recognized WebRTC endpoint
    /// (such as <c>webrtc://</c>, WebSocket go2rtc signaling, WHEP/WHIP HTTP endpoints, <c>data:</c> URIs,
    /// or local <c>.sdp</c>/<c>.json</c> files).
    /// </summary>
    public static bool IsWebRtcSource(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (uri.Scheme.Equals("webrtc", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("data", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (uri.IsFile)
        {
            var localPath = uri.LocalPath;
            return localPath.EndsWith(".sdp", StringComparison.OrdinalIgnoreCase) ||
                   localPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            var path = uri.AbsolutePath;
            return path.EndsWith("/whep", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith("/whip", StringComparison.OrdinalIgnoreCase) ||
                   path.Equals("/api/ws", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith("/stream.html", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith("/links.html", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
