using System.Diagnostics;

namespace FrameFlux.FFmpeg;

internal sealed class NativeDecodedFrame : IDisposable
{
    private DirectVideoFrame? _frame;

    internal NativeDecodedFrame(DirectVideoFrame frame, NativeFrameInfo info)
    {
        _frame = frame;
        Info = info;
    }

    internal NativeFrameInfo Info { get; }

    internal DirectVideoFrame Frame =>
        _frame ?? throw new ObjectDisposedException(nameof(NativeDecodedFrame));

    internal DirectVideoFrame DetachFrame()
    {
        var frame = Frame;
        _frame = null;
        return frame;
    }

    public void Dispose()
    {
        _frame?.Dispose();
        _frame = null;
    }
}

internal sealed class FfmpegDecoder : IDisposable
{
    private readonly FfmpegPlaybackOptions _options;
    private readonly NativeFfmpegSessionHandle _session;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private readonly NativeStreamInfo _streamInfo;
    private readonly TimeSpan _fallbackFrameDuration;
    private bool _hasPlaybackPosition;
    private bool _disposed;

    internal FfmpegDecoder(
        string url,
        FfmpegPlaybackOptions options,
        CancellationToken cancellationToken = default,
        Action<bool>? bufferingChanged = null)
    {
        RuntimeCompat.NotBlank(url, nameof(url));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        using var nativeUrl = new NativeUtf8String(url);
        using var nativeTransport = new NativeUtf8String(
            string.IsNullOrWhiteSpace(options.Transport) ? "tcp" : options.Transport);
        var nativeOptions = new NativeFfmpegOptions
        {
            Url = nativeUrl.Pointer,
            Transport = nativeTransport.Pointer,
            OpenTimeoutMilliseconds = options.OpenTimeoutMilliseconds,
            ReadTimeoutMilliseconds = options.ReadTimeoutMilliseconds,
            InitialBufferDurationMilliseconds = options.InitialBufferDurationMilliseconds,
            RebufferDurationMilliseconds = options.RebufferDurationMilliseconds,
            LowLatency = options.LowLatency ? 1 : 0,
            UseHardwareAcceleration =
                FfmpegPlaybackConfiguration.UsesHardwareDecoding(options.VideoDecodingMode) ? 1 : 0,
            FallbackToSoftware =
                FfmpegPlaybackConfiguration.AllowsSoftwareFallback(options.VideoDecodingMode) ? 1 : 0,
            PreserveHardwareFrames =
                (OperatingSystem.IsWindows() &&
                 options.FrameDeliveryMode == FfmpegFrameDeliveryMode.D3D11Texture) ||
                (OperatingSystem.IsLinux() &&
                 options.FrameDeliveryMode == FfmpegFrameDeliveryMode.DmaBuf)
                    ? 1
                    : 0,
            EnableAudio = options.EnableAudio ? 1 : 0,
            MaxFramesPerSecond = options.MaxFramesPerSecond,
            ShareHardwareDevice = options.ShareHardwareDevice ? 1 : 0,
            ExtraHardwareFrames = options.ExtraHardwareFrames,
            HardwareMemoryProfile = (int)options.HardwareMemoryProfile
        };

        var result = FrameFluxFFmpegNative.OpenDecoder(
            nativeOptions,
            options.InputOptions,
            cancellationToken,
            out var session);
        _session = session;
        if (cancellationToken.IsCancellationRequested)
        {
            session.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (result < 0 || session.IsInvalid)
        {
            var message = session.IsInvalid
                ? $"Unable to open media source (native error {result})."
                : FrameFluxFFmpegNative.GetError(session);
            session.Dispose();
            throw new ApplicationException(message);
        }

        FrameFluxFFmpegNative.SetBufferingCallback(session, bufferingChanged);

        _cancellationRegistration = cancellationToken.Register(
            static state => FrameFluxFFmpegNative.Cancel((NativeFfmpegSessionHandle)state!),
            session);
        if (FrameFluxFFmpegNative.GetStreamInfo(session, out _streamInfo) < 0)
        {
            session.Dispose();
            throw new ApplicationException("Unable to read media stream information.");
        }
        Duration = ToTimeSpan(_streamInfo.DurationTimestamp);
        MediaStreamInfo = FrameFluxFFmpegNative.GetMediaStreamInfo(session);
        _fallbackFrameDuration = GetFallbackFrameDuration(_streamInfo);
    }

    public bool IsHardwareVideoDecodingActive =>
        !_disposed && FrameFluxFFmpegNative.IsHardwareActive(_session) != 0;

    internal MediaStreamInfo MediaStreamInfo { get; }

    public bool IsLinuxVaapiActive =>
        OperatingSystem.IsLinux() && IsHardwareVideoDecodingActive;

    public string VideoDecoderDiagnostics =>
        _disposed ? "Unavailable" : FrameFluxFFmpegNative.GetVideoDecoderDiagnostics(_session);

    internal bool HasAudio => FrameFluxFFmpegNative.HasAudio(_session);

    internal bool IsRecording => !_disposed && FrameFluxFFmpegNative.IsRecording(_session);

    internal MediaRecordingStatistics RecordingStatistics =>
        _disposed ? MediaRecordingStatistics.Empty : FrameFluxFFmpegNative.GetRecordingStatistics(_session);

    internal void StartRecording(MediaRecordingOptions options)
    {
        RuntimeCompat.NotDisposed(_disposed, this);
        FrameFluxFFmpegNative.StartRecording(_session, options);
    }

    internal MediaRecordingStatistics StopRecording() =>
        _disposed ? MediaRecordingStatistics.Empty : FrameFluxFFmpegNative.StopRecording(_session);

    internal TimeSpan Position { get; private set; }

    internal TimeSpan? Duration { get; }

    internal bool TryDequeueAudioFrame(out NativeAudioFrame? frame) =>
        FrameFluxFFmpegNative.TryDequeueAudioFrame(_session, out frame);

    public long LastReadTicks { get; private set; }

    public long LastCodecTicks { get; private set; }

    public long LastHardwareTransferTicks =>
        _disposed ? 0 : FrameFluxFFmpegNative.GetLastHardwareTransferTicks(_session);

    internal bool TryDecodeNextFrame(out NativeDecodedFrame? frame)
    {
        RuntimeCompat.NotDisposed(_disposed, this);
        var startedAt = Stopwatch.GetTimestamp();
        var result = FrameFluxFFmpegNative.ReadDirectFrame(_session, out var directFrame);
        LastReadTicks = Stopwatch.GetTimestamp() - startedAt;
        LastCodecTicks = LastReadTicks;
        if (result != NativeReadResult.Ok || directFrame is null)
        {
            directFrame?.Dispose();
            frame = null;
            if (result == NativeReadResult.Error)
            {
                throw CreateRuntimeException(FrameFluxFFmpegNative.GetError(_session));
            }

            return false;
        }

        var info = directFrame.GetInfo();
        if (info.Width <= 0 || info.Height <= 0)
        {
            directFrame.Dispose();
            throw CreateRuntimeException(
                "The native FFmpeg decoder returned an invalid video frame.");
        }

        Position = ResolvePlaybackPosition(
            info,
            _streamInfo,
            Position,
            _hasPlaybackPosition,
            _fallbackFrameDuration);
        _hasPlaybackPosition = true;

        frame = new NativeDecodedFrame(directFrame, info);
        return true;
    }

    internal void Seek(TimeSpan position)
    {
        RuntimeCompat.NotDisposed(_disposed, this);
        if (position < TimeSpan.Zero || Duration is { } duration && position > duration)
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        var timestamp = GetSeekTimestamp(position, _streamInfo);
        if (FrameFluxFFmpegNative.Seek(_session, timestamp) < 0)
        {
            throw CreateRuntimeException(FrameFluxFFmpegNative.GetError(_session));
        }

        Position = position;
        _hasPlaybackPosition = false;
    }

    internal void SetPlaybackRate(double playbackRate)
    {
        RuntimeCompat.NotDisposed(_disposed, this);
        FrameFluxFFmpegNative.SetPlaybackRate(_session, playbackRate);
    }

    internal static TimeSpan? GetRelativePosition(
        NativeFrameInfo frameInfo,
        NativeStreamInfo streamInfo)
    {
        if (frameInfo.PresentationTimestamp == long.MinValue ||
            frameInfo.TimeBaseDenominator <= 0)
        {
            return null;
        }

        var startTimestamp = streamInfo.StartTimestamp == long.MinValue
            ? 0L
            : streamInfo.StartTimestamp;
        var seconds = (frameInfo.PresentationTimestamp - (double)startTimestamp) *
            frameInfo.TimeBaseNumerator / frameInfo.TimeBaseDenominator;
        return TimeSpan.FromSeconds(Math.Max(0d, seconds));
    }

    internal static long GetSeekTimestamp(TimeSpan position, NativeStreamInfo streamInfo)
    {
        var numerator = Math.Max(1, streamInfo.TimeBaseNumerator);
        var relativeTimestamp = checked((long)Math.Round(
            position.TotalSeconds * streamInfo.TimeBaseDenominator / numerator));
        var startTimestamp = streamInfo.StartTimestamp == long.MinValue
            ? 0L
            : streamInfo.StartTimestamp;
        return checked(relativeTimestamp + startTimestamp);
    }

    internal static TimeSpan ResolvePlaybackPosition(
        NativeFrameInfo frameInfo,
        NativeStreamInfo streamInfo,
        TimeSpan previousPosition,
        bool hasPlaybackPosition,
        TimeSpan fallbackFrameDuration)
    {
        var timestampPosition = GetRelativePosition(frameInfo, streamInfo);
        if (!hasPlaybackPosition && timestampPosition is not null)
        {
            return timestampPosition.Value;
        }

        return timestampPosition > previousPosition
            ? timestampPosition.Value
            : previousPosition + fallbackFrameDuration;
    }

    internal static TimeSpan GetFallbackFrameDuration(NativeStreamInfo streamInfo)
    {
        var frameRate = streamInfo.FrameRateDenominator > 0
            ? streamInfo.FrameRateNumerator / (double)streamInfo.FrameRateDenominator
            : 0d;
        return TimeSpan.FromSeconds(
            double.IsFinite(frameRate) && frameRate > 0d ? 1d / frameRate : 1d / 30d);
    }

    private TimeSpan? ToTimeSpan(long timestamp) =>
        timestamp > 0
            ? TimeSpan.FromSeconds(timestamp * (double)_streamInfo.TimeBaseNumerator / _streamInfo.TimeBaseDenominator)
            : null;

    internal void ConvertFrameToBgra(
        NativeDecodedFrame frame,
        IntPtr destination,
        int destinationWidth,
        int destinationHeight,
        int destinationStride)
    {
        var result = FrameFluxFFmpegNative.CopyDirectFrameToBgra(
            _session,
            frame.Frame,
            destination,
            destinationWidth,
            destinationHeight,
            destinationStride,
            (int)_options.ScaleQuality,
            _options.ForceOpaqueAlpha ? 1 : 0);
        if (result < 0)
        {
            throw CreateRuntimeException(
                $"Unable to convert the decoded frame to BGRA (native error {result}).");
        }
    }

    private FfmpegDecoderRuntimeException CreateRuntimeException(string message) =>
        new(message, null, IsHardwareVideoDecodingActive);

    internal bool TryGetNativePixelFormat(
        NativeDecodedFrame frame,
        out FfmpegNativePixelFormat pixelFormat)
    {
        pixelFormat = frame.Info.PixelFormat switch
        {
            NativePixelFormat.Bgra32 => FfmpegNativePixelFormat.Bgra32,
            NativePixelFormat.Yuv420P => FfmpegNativePixelFormat.Yuv420P,
            NativePixelFormat.Nv12 => FfmpegNativePixelFormat.Nv12,
            NativePixelFormat.Nv21 => FfmpegNativePixelFormat.Nv21,
            NativePixelFormat.D3D11Texture => FfmpegNativePixelFormat.D3D11Texture,
            NativePixelFormat.DmaBuf => FfmpegNativePixelFormat.DmaBuf,
            _ => default
        };
        return frame.Info.PixelFormat is NativePixelFormat.Bgra32 or
            NativePixelFormat.Yuv420P or NativePixelFormat.Nv12 or NativePixelFormat.Nv21 or
            NativePixelFormat.D3D11Texture or NativePixelFormat.DmaBuf;
    }

    internal FfmpegMediaFrameLease CreateNativeFrameLease(
        NativeDecodedFrame frame,
        FfmpegNativePixelFormat pixelFormat)
    {
        var info = frame.Info;
        var directFrame = frame.DetachFrame();
        var lease = new FfmpegMediaFrameLease(directFrame);
        if (pixelFormat == FfmpegNativePixelFormat.D3D11Texture)
        {
            lease.ResetD3D11(info.Width, info.Height, info.Plane0, checked((int)info.Plane1));
            return lease;
        }
        if (pixelFormat == FfmpegNativePixelFormat.DmaBuf)
        {
            lease.ResetDmaBuf(
                info.Width,
                info.Height,
                DmaBufDescriptorReader.Read(info.DmaBufDescriptor));
            return lease;
        }

        lease.ResetNativeDirect(
            info.Width,
            info.Height,
            pixelFormat,
            info.Plane0,
            info.Plane1,
            info.Plane2,
            info.Stride0,
            info.Stride1,
            info.Stride2);
        return lease;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellationRegistration.Dispose();
        _session.Dispose();
        GC.SuppressFinalize(this);
    }
}

public static class FFmpegHelper
{
    public static void RegisterFFmpeg(string libraryPath = "")
    {
        FrameFluxFFmpegNative.ConfigureLibraryDirectory(libraryPath);
        _ = FrameFluxFFmpegNative.GetVersion();
    }
}
