using System.Diagnostics;
using SIPSorcery.Net;

namespace FrameFlux.WebRtc;

/// <summary>
/// Process-wide pool enabling <see cref="MediaSessionSharingMode.Shared"/> across multiple
/// <see cref="WebRtcMediaPlayer"/> instances pointing at the same stream and options.
/// </summary>
internal sealed class WebRtcSessionPool : IDisposable
{
    internal static WebRtcSessionPool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<SharedWebRtcSessionKey, SharedWebRtcSession> _sessions = [];
    private bool _disposed;

    internal async ValueTask<SharedWebRtcSessionLease> AcquireAsync(
        MediaSource source,
        MediaOpenOptions options,
        WebRtcPlayerOptions webrtcOptions,
        Func<WebRtcPlayerOptions, WebRtcMediaPlayer> physicalFactory,
        CancellationToken cancellationToken)
    {
        var key = SharedWebRtcSessionKey.Create(source, options, webrtcOptions);
        SharedWebRtcSession session;
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (!_sessions.TryGetValue(key, out session!))
            {
                session = new SharedWebRtcSession(
                    key,
                    source,
                    options with { SessionSharing = MediaSessionSharingMode.Dedicated },
                    webrtcOptions,
                    physicalFactory,
                    RemoveSession);
                _sessions.Add(key, session);
            }

            session.AddReference();
        }

        try
        {
            await session.EnsureOpenedAsync(cancellationToken).ConfigureAwait(false);
            return new SharedWebRtcSessionLease(session);
        }
        catch
        {
            await session.ReleaseReferenceAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void RemoveSession(SharedWebRtcSessionKey key, SharedWebRtcSession session)
    {
        lock (_sync)
        {
            if (_sessions.TryGetValue(key, out var existing) && ReferenceEquals(existing, session))
            {
                _sessions.Remove(key);
            }
        }
    }

    public void Dispose()
    {
        List<SharedWebRtcSession> sessions;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            try
            {
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                Trace.TraceWarning("Shared WebRTC session disposal failed: {0}", exception.Message);
            }
        }
    }
}

internal sealed record SharedWebRtcSessionKey(
    string SourceUri,
    MediaVideoDecodingPolicy DecodingPolicy,
    int? MaximumWidth,
    int? MaximumHeight,
    double? MaximumFrameRate,
    bool AudioEnabled,
    string? AuthToken)
{
    internal static SharedWebRtcSessionKey Create(
        MediaSource source,
        MediaOpenOptions options,
        WebRtcPlayerOptions webrtcOptions) =>
        new(
            source.Uri.AbsoluteUri,
            options.Video.DecodingPolicy,
            options.Video.MaximumWidth,
            options.Video.MaximumHeight,
            options.Video.MaximumFrameRate,
            options.Audio.IsEnabled,
            webrtcOptions.AuthToken);
}

internal sealed class SharedWebRtcSession : IAsyncDisposable
{
    private readonly SharedWebRtcSessionKey _key;
    private readonly MediaSource _source;
    private readonly MediaOpenOptions _dedicatedOptions;
    private readonly Action<SharedWebRtcSessionKey, SharedWebRtcSession> _onRemoved;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _subscribersSync = new();
    private readonly HashSet<ISharedWebRtcConsumer> _consumers = [];
    private volatile ISharedWebRtcConsumer[] _consumersSnapshot = [];
    private readonly WebRtcMediaPlayer _physicalPlayer;
    private int _referenceCount;
    private bool _opened;
    private bool _playing;
    private bool _disposed;

    internal SharedWebRtcSession(
        SharedWebRtcSessionKey key,
        MediaSource source,
        MediaOpenOptions dedicatedOptions,
        WebRtcPlayerOptions webrtcOptions,
        Func<WebRtcPlayerOptions, WebRtcMediaPlayer> physicalFactory,
        Action<SharedWebRtcSessionKey, SharedWebRtcSession> onRemoved)
    {
        _key = key;
        _source = source;
        _dedicatedOptions = dedicatedOptions;
        _onRemoved = onRemoved;
        _physicalPlayer = physicalFactory(webrtcOptions);
        _physicalPlayer.VideoOutput = new FanOutVideoOutput(this);
        _physicalPlayer.StateChanged += OnPhysicalStateChanged;
        _physicalPlayer.Error += OnPhysicalError;
        _physicalPlayer.AudioSamplesReceived += OnPhysicalAudioSamples;
    }

    internal MediaPlaybackState State => _physicalPlayer.State;

    internal MediaDiagnostics Diagnostics => _physicalPlayer.Diagnostics;

    internal MediaStreamInfo StreamInfo => _physicalPlayer.StreamInfo;

    internal RTCPeerConnection? PeerConnection => _physicalPlayer.PeerConnection;

    internal bool IsHardwareAccelerated => _physicalPlayer.IsHardwareAccelerated;

    internal TimeSpan Position => _physicalPlayer.Position;

    internal bool IsRecording => _physicalPlayer.IsRecording;

    internal MediaRecordingStatistics RecordingStatistics => _physicalPlayer.RecordingStatistics;

    internal void AddReference() => Interlocked.Increment(ref _referenceCount);

    internal async ValueTask EnsureOpenedAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_opened)
            {
                return;
            }

            await _physicalPlayer.OpenAsync(_source, _dedicatedOptions, cancellationToken).ConfigureAwait(false);
            _opened = true;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async ValueTask AttachConsumerAsync(
        ISharedWebRtcConsumer consumer,
        CancellationToken cancellationToken)
    {
        lock (_subscribersSync)
        {
            _consumers.Add(consumer);
            _consumersSnapshot = [.. _consumers];
        }

        RefreshHardwareOutputPreference();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (!_playing)
            {
                await _physicalPlayer.PlayAsync(cancellationToken).ConfigureAwait(false);
                _playing = true;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal void DetachConsumer(ISharedWebRtcConsumer consumer)
    {
        lock (_subscribersSync)
        {
            if (_consumers.Remove(consumer))
            {
                _consumersSnapshot = [.. _consumers];
            }
        }

        RefreshHardwareOutputPreference();
    }

    internal void RefreshHardwareOutputPreference()
    {
        var consumers = _consumersSnapshot;
        var allSupportHardware = consumers.Length > 0 &&
            (OperatingSystem.IsWindows()
                ? consumers.All(c => c.SupportsD3D11Texture)
                : OperatingSystem.IsLinux() && consumers.All(c => c.SupportsDmaBuf));
        _physicalPlayer.SetHardwareTextureOutputAllowed(allSupportHardware);
    }

    internal void RequestKeyFrame() => _physicalPlayer.RequestKeyFrame();

    internal void SyncAudioControls(double volume, bool isMuted)
    {
        _physicalPlayer.Volume = volume;
        _physicalPlayer.IsMuted = isMuted;
    }

    internal ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken) =>
        _physicalPlayer.CaptureSnapshotAsync(cancellationToken);

    internal ValueTask StartRecordingAsync(
        MediaRecordingOptions options,
        CancellationToken cancellationToken) =>
        _physicalPlayer.StartRecordingAsync(options, cancellationToken);

    internal ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken) =>
        _physicalPlayer.StopRecordingAsync(cancellationToken);

    internal async ValueTask ReleaseReferenceAsync()
    {
        if (Interlocked.Decrement(ref _referenceCount) > 0)
        {
            return;
        }

        _onRemoved(_key, this);
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _physicalPlayer.StateChanged -= OnPhysicalStateChanged;
            _physicalPlayer.Error -= OnPhysicalError;
            _physicalPlayer.AudioSamplesReceived -= OnPhysicalAudioSamples;
            await _physicalPlayer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    private void FanOutFrame(IMediaFrameLease frameLease)
    {
        var consumers = _consumersSnapshot;
        if (consumers.Length == 0)
        {
            frameLease.Dispose();
            return;
        }

        if (consumers.Length == 1)
        {
            consumers[0].DeliverSharedFrame(frameLease);
            return;
        }

        var shared = new RefCountedWebRtcFrameLease(frameLease, consumers.Length);
        for (var i = 0; i < consumers.Length; i++)
        {
            consumers[i].DeliverSharedFrame(shared.CreateHandle());
        }
    }

    private void OnPhysicalStateChanged(object? sender, MediaPlaybackStateChangedEventArgs args)
    {
        if (args.NewState is MediaPlaybackState.Buffering or MediaPlaybackState.Reconnecting or MediaPlaybackState.Faulted or MediaPlaybackState.Playing)
        {
            var consumers = _consumersSnapshot;
            for (var i = 0; i < consumers.Length; i++)
            {
                consumers[i].OnSharedStateChanged(args.NewState);
            }
        }
    }

    private void OnPhysicalError(object? sender, MediaPlaybackErrorEventArgs args)
    {
        var consumers = _consumersSnapshot;
        for (var i = 0; i < consumers.Length; i++)
        {
            consumers[i].OnSharedError(args.Error);
        }
    }

    private void OnPhysicalAudioSamples(object? sender, ReadOnlyMemory<short> samples)
    {
        var consumers = _consumersSnapshot;
        for (var i = 0; i < consumers.Length; i++)
        {
            consumers[i].OnSharedAudioSamples(samples);
        }
    }

    private sealed class FanOutVideoOutput(SharedWebRtcSession owner) : IMediaVideoOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage =>
            OperatingSystem.IsWindows()
                ? MediaFrameStorageKind.D3D11Texture
                : OperatingSystem.IsLinux()
                    ? MediaFrameStorageKind.DmaBuf
                    : MediaFrameStorageKind.CpuMemory;

        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) => true;

        public bool TryPresent(IMediaFrameLease frame)
        {
            owner.FanOutFrame(frame);
            return true;
        }
    }

    private sealed class RefCountedWebRtcFrameLease(IMediaFrameLease inner, int initialRefs)
    {
        private int _remaining = initialRefs;

        internal IMediaFrameLease CreateHandle() => new Handle(this, inner);

        private void Release()
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                inner.Dispose();
            }
        }

        private sealed class Handle(RefCountedWebRtcFrameLease owner, IMediaFrameLease inner) : IMediaFrameLease
        {
            private int _disposed;

            public int Width => inner.Width;
            public int Height => inner.Height;
            public MediaFrameStorageKind StorageKind => inner.StorageKind;
            public MediaPixelFormat PixelFormat => inner.PixelFormat;
            public bool TryGetCpuBuffer(out MediaCpuFrameBuffer buffer) => inner.TryGetCpuBuffer(out buffer);
            public bool TryGetD3D11Texture(out MediaD3D11TextureBuffer texture) => inner.TryGetD3D11Texture(out texture);
            public bool TryGetDmaBuf(out MediaDmaBufFrameBuffer dmaBuf) => inner.TryGetDmaBuf(out dmaBuf);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.Release();
                }
            }
        }
    }
}

internal interface ISharedWebRtcConsumer
{
    bool SupportsD3D11Texture { get; }
    bool SupportsDmaBuf { get; }
    void DeliverSharedFrame(IMediaFrameLease frameLease);
    void OnSharedStateChanged(MediaPlaybackState state);
    void OnSharedError(MediaPlaybackError error);
    void OnSharedAudioSamples(ReadOnlyMemory<short> samples);
}

internal sealed class SharedWebRtcSessionLease(SharedWebRtcSession session) : IAsyncDisposable
{
    private int _disposed;

    internal SharedWebRtcSession Session => session;

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0
            ? session.ReleaseReferenceAsync()
            : default;
}
