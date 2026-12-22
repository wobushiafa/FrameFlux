using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace FrameFlux.Capture;

/// <summary>
/// Local USB camera and capture device implementation of <see cref="IMediaPlayer"/>.
/// </summary>
public sealed class CaptureMediaPlayer : IMediaPlayer
{
    private readonly CapturePlayerOptions _playerOptions;
    private readonly ILogger? _logger;
    private readonly CaptureSessionPool _sessionPool;
    private readonly Func<CaptureFrameBufferPool, ICaptureBackend> _backendFactory;
    private readonly Func<string?, MediaOpenOptions, double, bool, ICaptureAudioLoopback?> _audioFactory;
    private readonly Func<int, CaptureBackendPreference, string?>? _deviceIdResolver;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Stopwatch _playbackStopwatch = new();
    private MediaSource? _source;
    private MediaOpenOptions _options = new();
    private MediaPlaybackState _state = MediaPlaybackState.Idle;
    private IMediaVideoOutput? _videoOutput;
    private CaptureSessionLease? _sessionLease;
    private CaptureSessionSubscriber? _subscriber;
    private MediaSnapshot? _latestSnapshot;
    private EventHandler<MediaVideoFrame>? _frameReceived;
    private volatile EventHandler<MediaVideoFrame>[] _frameReceivedSnapshot = [];
    private TaskCompletionSource<MediaSnapshot?>? _pendingSnapshotTcs;
    private readonly object _recordingSync = new();
    private CaptureStreamRecorder? _recorder;
    private MediaRecordingStatistics _lastRecordingStatistics = MediaRecordingStatistics.Empty;
    private double _volume = 1d;
    private bool _isMuted;
    private long _frameSequence;
    private volatile bool _needsCpuFrameCopy;
    private volatile bool _disposed;

    public CaptureMediaPlayer(CapturePlayerOptions? options = null)
        : this(
            options,
            CaptureSessionPool.Shared,
            CreatePlatformBackend,
            CreatePlatformAudioLoopback,
            (Func<int, CaptureBackendPreference, string?>)ResolvePlatformDeviceIdByIndex)
    {
    }

    internal CaptureMediaPlayer(
        CapturePlayerOptions? options,
        CaptureSessionPool sessionPool,
        Func<CaptureFrameBufferPool, ICaptureBackend> backendFactory,
        Func<string?, MediaOpenOptions, double, bool, ICaptureAudioLoopback?> audioFactory,
        Func<int, string?>? deviceIdResolver = null)
        : this(
            options,
            sessionPool,
            backendFactory,
            audioFactory,
            deviceIdResolver is null ? null : (index, _) => deviceIdResolver(index))
    {
    }

    private CaptureMediaPlayer(
        CapturePlayerOptions? options,
        CaptureSessionPool sessionPool,
        Func<CaptureFrameBufferPool, ICaptureBackend> backendFactory,
        Func<string?, MediaOpenOptions, double, bool, ICaptureAudioLoopback?> audioFactory,
        Func<int, CaptureBackendPreference, string?>? deviceIdResolver)
    {
        _playerOptions = options ?? new CapturePlayerOptions();
        _playerOptions.Validate();
        _logger = _playerOptions.LoggerFactory?.CreateLogger<CaptureMediaPlayer>();
        _sessionPool = sessionPool;
        _backendFactory = backendFactory;
        _audioFactory = audioFactory;
        _deviceIdResolver = deviceIdResolver;
    }

    public MediaSource? Source
    {
        get
        {
            lock (_sync)
            {
                return _source;
            }
        }
    }

    public MediaOpenOptions Options => Volatile.Read(ref _options);

    public MediaPlaybackState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public MediaCapabilities Capabilities { get; } = new(
        IsLive: true,
        CanPause: false,
        CanSeek: false,
        CanChangePlaybackRate: false,
        CanCaptureSnapshots: true)
    {
        CanRecord = true
    };

    public bool IsRecording => Volatile.Read(ref _recorder)?.IsActive == true;

    public MediaRecordingStatistics RecordingStatistics
    {
        get
        {
            lock (_recordingSync)
            {
                return _recorder is { IsActive: true } active
                    ? active.GetStatistics()
                    : _lastRecordingStatistics;
            }
        }
    }

    public MediaDiagnostics Diagnostics
    {
        get
        {
            CaptureSessionLease? lease;
            lock (_sync)
            {
                lease = _sessionLease;
            }

            return lease?.Session.Diagnostics ?? MediaDiagnostics.Empty;
        }
    }

    public MediaStreamInfo StreamInfo
    {
        get
        {
            CaptureSessionLease? lease;
            lock (_sync)
            {
                lease = _sessionLease;
            }

            return lease?.Session.StreamInfo ?? MediaStreamInfo.Empty;
        }
    }

    public double PlaybackRate
    {
        get => 1d;
        set
        {
            if (value != 1d)
            {
                throw new NotSupportedException("Live capture sources do not support playback-rate changes.");
            }
        }
    }

    public double Volume
    {
        get
        {
            lock (_sync)
            {
                return _volume;
            }
        }
        set
        {
            if (value is < 0d or > 1d || double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Volume must be between 0.0 and 1.0.");
            }

            CaptureSessionLease? lease;
            bool muted;
            lock (_sync)
            {
                RuntimeCompat.NotDisposed(_disposed, this);
                _volume = value;
                muted = _isMuted;
                lease = _sessionLease;
            }

            lease?.Session.UpdateAudioLevels(value, muted);
        }
    }

    public bool IsMuted
    {
        get
        {
            lock (_sync)
            {
                return _isMuted;
            }
        }
        set
        {
            CaptureSessionLease? lease;
            double volume;
            lock (_sync)
            {
                RuntimeCompat.NotDisposed(_disposed, this);
                _isMuted = value;
                volume = _volume;
                lease = _sessionLease;
            }

            lease?.Session.UpdateAudioLevels(volume, value);
        }
    }

    public IMediaVideoOutput? VideoOutput
    {
        get => Volatile.Read(ref _videoOutput);
        set
        {
            lock (_sync)
            {
                RuntimeCompat.NotDisposed(_disposed, this);
                Volatile.Write(ref _videoOutput, value);
            }
        }
    }

    public TimeSpan Position => _playbackStopwatch.Elapsed;

    public TimeSpan? Duration => null;

    public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;

    public event EventHandler<MediaPlaybackErrorEventArgs>? Error;

    public event EventHandler<MediaVideoFrame>? FrameReceived
    {
        add
        {
            lock (_sync)
            {
                _frameReceived += value;
                _frameReceivedSnapshot = BuildFrameSubscribersSnapshot(_frameReceived);
                RefreshNeedsCpuFrameCopyLocked();
            }
        }
        remove
        {
            lock (_sync)
            {
                _frameReceived -= value;
                _frameReceivedSnapshot = BuildFrameSubscribersSnapshot(_frameReceived);
                RefreshNeedsCpuFrameCopyLocked();
            }
        }
    }

    public async ValueTask OpenAsync(
        MediaSource source,
        MediaOpenOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(source, nameof(source));
        var resolvedOptions = options ?? new MediaOpenOptions();
        resolvedOptions.Validate();

        var parsed = CaptureSource.Parse(source.Uri);

        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            await ReleaseSessionAsync().ConfigureAwait(false);

            var subscriber = new CaptureSessionSubscriber(
                getVideoOutput: () => VideoOutput,
                getDecodingPolicy: () => Options.Video.DecodingPolicy,
                needsCpuFrame: NeedsCpuFrameCopy,
                onFrame: OnSessionFrame,
                onStateChanged: TransitionTo,
                onError: OnSessionError);

            CaptureSessionLease lease;
            if (resolvedOptions.SessionSharing == MediaSessionSharingMode.Shared)
            {
                string? resolvedDeviceId = parsed.DeviceId;
                if (string.IsNullOrWhiteSpace(resolvedDeviceId) &&
                    !parsed.UsbPortNumber.HasValue &&
                    _deviceIdResolver is not null)
                {
                    try
                    {
                        var effectiveBackend = parsed.BackendPreference ?? _playerOptions.BackendPreference;
                        var autoManageWinUsb = parsed.AutoManageWinUsbDriver ?? _playerOptions.AutoManageWinUsbDriver;
                        if (autoManageWinUsb && effectiveBackend == CaptureBackendPreference.WinUsbUvc)
                        {
                            // When auto-binding is enabled, resolve against the merged device list (both usbvideo and WinUSB)
                            // so indices remain invariant as cameras transition to WinUSB.
                            effectiveBackend = CaptureBackendPreference.Automatic;
                        }

                        resolvedDeviceId = _deviceIdResolver(parsed.DeviceIndex ?? 0, effectiveBackend);
                    }
                    catch
                    {
                        resolvedDeviceId = null;
                    }
                }

                var key = CaptureSessionKey.Create(parsed, resolvedOptions, _playerOptions, resolvedDeviceId);
                lease = _sessionPool.Acquire(
                    key,
                    () => new CapturePhysicalSession(
                        parsed,
                        resolvedOptions,
                        _playerOptions,
                        _backendFactory,
                        _audioFactory));
            }
            else
            {
                var dedicatedSession = new CapturePhysicalSession(
                    parsed,
                    resolvedOptions,
                    _playerOptions,
                    _backendFactory,
                    _audioFactory);
                dedicatedSession.AddPoolReference();
                lease = new CaptureSessionLease(dedicatedSession, dedicatedSession.DisposeAsync);
            }

            lock (_sync)
            {
                _source = source;
                Volatile.Write(ref _options, resolvedOptions);
                _sessionLease = lease;
                _subscriber = subscriber;
                _latestSnapshot = null;
                _frameSequence = 0;
                RefreshNeedsCpuFrameCopyLocked();
            }

            _playbackStopwatch.Reset();

            try
            {
                await lease.Session.OpenAsync(subscriber, _volume, _isMuted, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await ReleaseSessionAsync().ConfigureAwait(false);
                TransitionTo(MediaPlaybackState.Faulted);
                throw;
            }
        }
        finally
        {
            _commands.Release();
        }
    }

    public async ValueTask PlayAsync(CancellationToken cancellationToken = default)
    {
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            CaptureSessionLease lease;
            CaptureSessionSubscriber subscriber;
            double volume;
            bool muted;
            lock (_sync)
            {
                lease = _sessionLease ?? throw new InvalidOperationException("Open a capture source before calling PlayAsync.");
                subscriber = _subscriber ?? throw new InvalidOperationException("Capture session subscriber is missing.");
                volume = _volume;
                muted = _isMuted;
            }

            _playbackStopwatch.Start();
            await lease.Session.StartAsync(subscriber, volume, muted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
        RuntimeCompat.Failure(new NotSupportedException("Live capture sources do not support pausing."));

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _playbackStopwatch.Reset();
            await ReleaseSessionAsync().ConfigureAwait(false);
            TransitionTo(MediaPlaybackState.Stopped);
        }
        finally
        {
            _commands.Release();
        }
    }

    public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) =>
        RuntimeCompat.Failure(new NotSupportedException("Live capture sources do not support seeking."));

    public async ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource<MediaSnapshot?>? waitTcs = null;
        lock (_sync)
        {
            if (_options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame &&
                _latestSnapshot is { } existing)
            {
                return existing with { Data = existing.Data.ToArray() };
            }

            if (_state != MediaPlaybackState.Playing)
            {
                return null;
            }

            _pendingSnapshotTcs ??= new TaskCompletionSource<MediaSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
            RefreshNeedsCpuFrameCopyLocked();
            waitTcs = _pendingSnapshotTcs;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            var captured = await waitTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return captured is null ? null : captured with { Data = captured.Data.ToArray() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pendingSnapshotTcs, waitTcs))
                {
                    _pendingSnapshotTcs = null;
                    RefreshNeedsCpuFrameCopyLocked();
                }
            }

            return null;
        }
    }

    public ValueTask StartRecordingAsync(
        MediaRecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(options, nameof(options));
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_state != MediaPlaybackState.Playing)
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException("Start capture playback before recording."));
            }
        }

        lock (_recordingSync)
        {
            if (_recorder is { IsActive: true })
            {
                return RuntimeCompat.Failure(
                    new InvalidOperationException("Recording is already active for this capture player."));
            }

            if (_recorder is { } stale)
            {
                Volatile.Write(ref _recorder, null);
                stale.Dispose();
            }

            var recorder = new CaptureStreamRecorder(options);
            Volatile.Write(ref _recorder, recorder);
            _lastRecordingStatistics = recorder.GetStatistics();
        }

        lock (_sync)
        {
            RefreshNeedsCpuFrameCopyLocked();
        }

        return default;
    }

    public ValueTask<MediaRecordingStatistics> StopRecordingAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RuntimeCompat.Result(StopRecordingCore());
    }

    private MediaRecordingStatistics StopRecordingCore()
    {
        CaptureStreamRecorder? recorder;
        lock (_recordingSync)
        {
            recorder = Interlocked.Exchange(ref _recorder, null);
            if (recorder is null)
            {
                return _lastRecordingStatistics;
            }
        }

        lock (_sync)
        {
            RefreshNeedsCpuFrameCopyLocked();
        }

        var stats = recorder.Stop();
        lock (_recordingSync)
        {
            _lastRecordingStatistics = stats;
        }

        return stats;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingSnapshotTcs?.TrySetResult(null);
            _pendingSnapshotTcs = null;
            RefreshNeedsCpuFrameCopyLocked();
        }

        await _commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _playbackStopwatch.Reset();
            await ReleaseSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
            _commands.Dispose();
        }
    }

    private bool NeedsCpuFrameCopy() => _needsCpuFrameCopy;

    private void RefreshNeedsCpuFrameCopyLocked()
    {
        _needsCpuFrameCopy = !_disposed &&
            (_frameReceived is not null ||
             _options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame ||
             _pendingSnapshotTcs is not null ||
             Volatile.Read(ref _recorder) is not null);
    }

    private static EventHandler<MediaVideoFrame>[] BuildFrameSubscribersSnapshot(
        EventHandler<MediaVideoFrame>? handlers)
    {
        if (handlers is null)
        {
            return [];
        }

        var list = handlers.GetInvocationList();
        var result = new EventHandler<MediaVideoFrame>[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            result[i] = (EventHandler<MediaVideoFrame>)list[i];
        }

        return result;
    }

    private void OnSessionFrame(CaptureMediaFrameLease? cpuLease, int width, int height)
    {
        if (_disposed || !_needsCpuFrameCopy ||
            cpuLease is null || !cpuLease.TryGetCpuBuffer(out var cpuBuffer) || cpuBuffer.Plane0 == IntPtr.Zero)
        {
            return;
        }

        var rowBytes = checked(width * 4);
        var totalBytes = checked(rowBytes * height);
        if (totalBytes <= 0 || cpuBuffer.Size < totalBytes)
        {
            return;
        }

        var managedCopy = RuntimeCompat.AllocateBytes(totalBytes);
        unsafe
        {
            var src = (byte*)cpuBuffer.Plane0;
            if (cpuBuffer.Plane0Stride == rowBytes)
            {
                fixed (byte* dst = managedCopy)
                {
                    Buffer.MemoryCopy(src, dst, totalBytes, totalBytes);
                }
            }
            else
            {
                fixed (byte* dst = managedCopy)
                {
                    for (var y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            src + ((long)y * cpuBuffer.Plane0Stride),
                            dst + ((long)y * rowBytes),
                            rowBytes,
                            rowBytes);
                    }
                }
            }
        }

        var capturedAt = DateTimeOffset.UtcNow;
        var sequence = Interlocked.Increment(ref _frameSequence);

        var subscribers = _frameReceivedSnapshot;
        TaskCompletionSource<MediaSnapshot?>? snapshotTcs = null;
        MediaSnapshot? snapshot = null;

        if (Volatile.Read(ref _options).Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame ||
            Volatile.Read(ref _pendingSnapshotTcs) is not null)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                subscribers = _frameReceivedSnapshot;
                if (_options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame ||
                    _pendingSnapshotTcs is not null)
                {
                    snapshot = new MediaSnapshot(
                        managedCopy,
                        width,
                        height,
                        rowBytes,
                        MediaPixelFormat.Bgra32,
                        capturedAt);
                    if (_options.Video.SnapshotPolicy == MediaSnapshotPolicy.KeepLatestFrame)
                    {
                        _latestSnapshot = snapshot;
                    }

                    snapshotTcs = _pendingSnapshotTcs;
                    _pendingSnapshotTcs = null;
                    RefreshNeedsCpuFrameCopyLocked();
                }
            }
        }
        else if (_disposed)
        {
            return;
        }

        snapshotTcs?.TrySetResult(snapshot);

        var activeRecorder = Volatile.Read(ref _recorder);
        if (activeRecorder is not null)
        {
            activeRecorder.TryEnqueueBgraFrame(managedCopy, width, height, rowBytes);
            if (!activeRecorder.IsActive)
            {
                lock (_sync)
                {
                    RefreshNeedsCpuFrameCopyLocked();
                }
            }
        }

        if (subscribers.Length > 0)
        {
            var videoFrame = new MediaVideoFrame(
                managedCopy,
                width,
                height,
                rowBytes,
                MediaPixelFormat.Bgra32,
                sequence,
                capturedAt);
            for (var i = 0; i < subscribers.Length; i++)
            {
                try
                {
                    subscribers[i](this, videoFrame);
                }
                catch (Exception exception)
                {
                    if (_logger is not null)
                    {
                        _logger.LogWarning(exception, "CaptureMediaPlayer FrameReceived subscriber failed.");
                    }
                    else
                    {
                        Trace.TraceWarning(
                            "CaptureMediaPlayer FrameReceived subscriber failed: {0}",
                            exception);
                    }
                }
            }
        }
    }

    private async Task ReleaseSessionAsync()
    {
        _ = StopRecordingCore();
        CaptureSessionLease? lease;
        CaptureSessionSubscriber? subscriber;
        lock (_sync)
        {
            lease = _sessionLease;
            _sessionLease = null;
            subscriber = _subscriber;
            _subscriber = null;
            _latestSnapshot = null;
            _pendingSnapshotTcs?.TrySetResult(null);
            _pendingSnapshotTcs = null;
        }

        if (lease is not null)
        {
            if (subscriber is not null)
            {
                await lease.Session.DetachAndMaybeStopAsync(
                    subscriber,
                    stopIfEmpty: _options.SessionSharing == MediaSessionSharingMode.Dedicated)
                    .ConfigureAwait(false);
            }

            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void TransitionTo(MediaPlaybackState newState)
    {
        MediaPlaybackState oldState;
        lock (_sync)
        {
            oldState = _state;
            if (oldState == newState)
            {
                return;
            }

            _state = newState;
            if (newState is MediaPlaybackState.Stopped or MediaPlaybackState.Faulted)
            {
                _playbackStopwatch.Stop();
            }
        }

        StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(oldState, newState));
    }

    private void OnSessionError(MediaPlaybackError error) =>
        Error?.Invoke(this, new MediaPlaybackErrorEventArgs(error));

    private static ICaptureBackend CreatePlatformBackend(CaptureFrameBufferPool pool)
    {
#if !ANDROID
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCaptureBackendRouter(pool);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxV4l2CaptureBackend(pool);
        }
#endif
        throw new PlatformNotSupportedException("Local USB capture devices are currently supported on Windows and Linux only.");
    }

    private static ICaptureAudioLoopback? CreatePlatformAudioLoopback(
        string? audioDeviceId,
        MediaOpenOptions options,
        double volume,
        bool isMuted)
    {
#if !ANDROID
        if (OperatingSystem.IsWindows())
        {
            return new WindowsWasapiAudioBridge(
                audioDeviceId,
                options.Audio.OutputDeviceId,
                options.Audio.BufferDuration,
                volume,
                isMuted,
                options.Audio.GainDecibels);
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxAlsaAudioBridge(
                audioDeviceId,
                options.Audio.OutputDeviceId,
                options.Audio.BufferDuration,
                volume,
                isMuted,
                options.Audio.GainDecibels);
        }
#endif
        return null;
    }

    private static string? ResolvePlatformDeviceIdByIndex(int index, CaptureBackendPreference backendPreference)
    {
#if !ANDROID
        if (index < 0)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            var devices = backendPreference switch
            {
                CaptureBackendPreference.Native => WindowsMediaFoundationEnumerator.GetVideoDevices(includeFormats: false),
                CaptureBackendPreference.WinUsbUvc => WindowsWinUsbDeviceEnumerator.GetVideoDevices(includeFormats: false),
                _ => CaptureDeviceDiscovery.GetVideoDevices(includeFormats: false)
            };
            if (index < devices.Count)
            {
                return devices[index].DeviceId;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var devices = LinuxV4l2DeviceEnumerator.GetVideoDevices(includeFormats: false);
            if (index < devices.Count)
            {
                return devices[index].DeviceId;
            }
        }
#endif
        return null;
    }
}
