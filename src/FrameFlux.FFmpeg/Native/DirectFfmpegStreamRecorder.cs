using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameFlux.FFmpeg;

/// <summary>
/// Zero-reencode packet-level FFmpeg stream recorder.
/// Clones incoming demuxed <c>AVPacket</c> references onto a bounded background writer queue so
/// slow storage never stalls playback, waits for the first video keyframe, rebases PTS/DTS to 0,
/// and remuxes directly to MP4 / MKV / TS containers.
/// </summary>
internal sealed class DirectFfmpegStreamRecorder : IDisposable
{
    private const int AvIoFlagWrite = 2;
    private const int AvPktFlagKey = 1;
    private const long AvNoPtsValue = long.MinValue;
    private const int MaxQueuedPackets = 256;

    private readonly FFmpegApi _api;
    private readonly MediaRecordingOptions _options;
    private readonly string _outputPath;
    private readonly NativeRational _inputVideoTimeBase;
    private readonly NativeRational _inputAudioTimeBase;
    private readonly BlockingCollection<QueuedPacket> _queue = new(MaxQueuedPackets);
    private readonly object _enqueueSync = new();
    private readonly Stopwatch _elapsed = new();

    private IntPtr _outputContext;
    private IntPtr _outVideoStream;
    private IntPtr _outAudioStream;
    private NativeRational _outVideoTimeBase;
    private NativeRational _outAudioTimeBase;
    private bool _hasAudioStream;
    private bool _headerWritten;
    private Thread? _writerThread;

    private bool _receivedKeyframe;
    private long _baseVideoPts = AvNoPtsValue;
    private long _baseVideoDts = AvNoPtsValue;
    private long _lastVideoDts = AvNoPtsValue;
    private long _baseAudioPts = AvNoPtsValue;
    private long _lastAudioDts = AvNoPtsValue;
    private long _videoFramesWritten;
    private long _audioPacketsWritten;
    private long _bytesWritten;
    private long _lastRecordedDurationTicks;
    private volatile bool _acceptingPackets = true;
    private volatile bool _limitReached;
    private int _disposed;

    private readonly record struct QueuedPacket(IntPtr Packet, bool IsVideo);

    internal DirectFfmpegStreamRecorder(
        FFmpegApi api,
        MediaRecordingOptions options,
        IntPtr inputVideoCodecParameters,
        NativeRational inputVideoTimeBase,
        IntPtr inputAudioCodecParameters,
        NativeRational inputAudioTimeBase)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        if (!_api.SupportsRecording)
        {
            throw new NotSupportedException(
                "The loaded native FFmpeg libraries do not expose the required avformat muxing exports.");
        }

        if (inputVideoCodecParameters == IntPtr.Zero)
        {
            throw new InvalidOperationException("Cannot start recording without an active video stream.");
        }

        _outputPath = Path.GetFullPath(options.OutputPath);
        var directory = Path.GetDirectoryName(_outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _inputVideoTimeBase = inputVideoTimeBase.Numerator > 0 && inputVideoTimeBase.Denominator > 0
            ? inputVideoTimeBase
            : new NativeRational(1, 90000);
        _inputAudioTimeBase = inputAudioTimeBase.Numerator > 0 && inputAudioTimeBase.Denominator > 0
            ? inputAudioTimeBase
            : new NativeRational(1, 48000);

        var tryAudio = options.IncludeAudio && inputAudioCodecParameters != IntPtr.Zero;
        if (!TryOpenOutput(inputVideoCodecParameters, tryAudio ? inputAudioCodecParameters : IntPtr.Zero, out var openError))
        {
            // Retry without audio if the container (for example MP4) rejects the stream's audio codec (for example G.711).
            if (!tryAudio || !TryOpenOutput(inputVideoCodecParameters, IntPtr.Zero, out openError))
            {
                throw new InvalidOperationException(openError);
            }
        }

        _elapsed.Start();
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "FrameFlux.FFmpeg.Recorder",
            Priority = ThreadPriority.BelowNormal
        };
        _writerThread.Start();
    }

    internal bool IsActive =>
        Volatile.Read(ref _disposed) == 0 && _acceptingPackets && !_limitReached;

    internal MediaRecordingStatistics GetStatistics()
    {
        var durationTicks = Interlocked.Read(ref _lastRecordedDurationTicks);
        var duration = durationTicks > 0
            ? TimeSpan.FromTicks(durationTicks)
            : _elapsed.Elapsed;
        return new MediaRecordingStatistics(
            IsRecording: IsActive,
            OutputPath: _outputPath,
            Duration: duration,
            BytesWritten: Interlocked.Read(ref _bytesWritten),
            VideoFramesWritten: Interlocked.Read(ref _videoFramesWritten),
            AudioPacketsWritten: Interlocked.Read(ref _audioPacketsWritten));
    }

    internal void TryEnqueuePacket(IntPtr sourcePacket, bool isVideo)
    {
        if (!_acceptingPackets || _limitReached || sourcePacket == IntPtr.Zero)
        {
            return;
        }

        if (!isVideo && !_hasAudioStream)
        {
            return;
        }

        lock (_enqueueSync)
        {
            if (!_acceptingPackets || _limitReached || _queue.IsAddingCompleted)
            {
                return;
            }

            var clone = _api.AvPacketClone(sourcePacket);
            if (clone == IntPtr.Zero)
            {
                return;
            }

            if (!_queue.TryAdd(new QueuedPacket(clone, isVideo)))
            {
                _api.AvPacketFree(ref clone);
            }
        }
    }

    internal MediaRecordingStatistics Stop()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return GetFinalStatistics();
        }

        lock (_enqueueSync)
        {
            _acceptingPackets = false;
            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var thread = _writerThread;
        _writerThread = null;
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(10));
        }

        CloseOutput(writeTrailer: _headerWritten);
        _elapsed.Stop();
        _queue.Dispose();

        return GetFinalStatistics();
    }

    public void Dispose() => _ = Stop();

    private MediaRecordingStatistics GetFinalStatistics()
    {
        var bytes = Interlocked.Read(ref _bytesWritten);
        try
        {
            if (File.Exists(_outputPath))
            {
                var length = new FileInfo(_outputPath).Length;
                if (length > 0)
                {
                    bytes = length;
                    Interlocked.Exchange(ref _bytesWritten, bytes);
                }
            }
        }
        catch
        {
        }

        var durationTicks = Interlocked.Read(ref _lastRecordedDurationTicks);
        var duration = durationTicks > 0 ? TimeSpan.FromTicks(durationTicks) : _elapsed.Elapsed;
        return new MediaRecordingStatistics(
            IsRecording: false,
            OutputPath: _outputPath,
            Duration: duration,
            BytesWritten: bytes,
            VideoFramesWritten: Interlocked.Read(ref _videoFramesWritten),
            AudioPacketsWritten: Interlocked.Read(ref _audioPacketsWritten));
    }

    private bool TryOpenOutput(
        IntPtr inputVideoCodecParameters,
        IntPtr inputAudioCodecParameters,
        out string error)
    {
        error = string.Empty;
        IntPtr ctx = IntPtr.Zero;
        IntPtr ioContext = IntPtr.Zero;
        IntPtr optionsDict = IntPtr.Zero;

        try
        {
            var allocResult = _api.AvFormatAllocOutputContext2!(
                out ctx,
                IntPtr.Zero,
                string.IsNullOrWhiteSpace(_options.ContainerFormat) ? null : _options.ContainerFormat,
                _outputPath);
            if (allocResult < 0 || ctx == IntPtr.Zero)
            {
                error = $"Unable to allocate recording output context for '{_outputPath}': {_api.FormatError(allocResult)}";
                return false;
            }

            var outVideoStream = _api.AvFormatNewStream!(ctx, IntPtr.Zero);
            if (outVideoStream == IntPtr.Zero)
            {
                error = "Unable to create video stream in recording container.";
                return false;
            }

            var outVideoCodecPar = FFmpegAbi.GetCodecParameters(outVideoStream);
            var copyVideoResult = _api.AvCodecParametersCopy!(outVideoCodecPar, inputVideoCodecParameters);
            if (copyVideoResult < 0)
            {
                error = $"Unable to copy video codec parameters: {_api.FormatError(copyVideoResult)}";
                return false;
            }

            // Clear codec_tag (offset 8 in AVCodecParameters) so the output muxer chooses a valid tag.
            Marshal.WriteInt32(outVideoCodecPar, sizeof(int) * 2, 0);

            IntPtr outAudioStream = IntPtr.Zero;
            if (inputAudioCodecParameters != IntPtr.Zero)
            {
                outAudioStream = _api.AvFormatNewStream!(ctx, IntPtr.Zero);
                if (outAudioStream != IntPtr.Zero)
                {
                    var outAudioCodecPar = FFmpegAbi.GetCodecParameters(outAudioStream);
                    if (_api.AvCodecParametersCopy!(outAudioCodecPar, inputAudioCodecParameters) >= 0)
                    {
                        Marshal.WriteInt32(outAudioCodecPar, sizeof(int) * 2, 0);
                    }
                    else
                    {
                        outAudioStream = IntPtr.Zero;
                    }
                }
            }

            var ioResult = _api.AvIoOpen!(out ioContext, _outputPath, AvIoFlagWrite);
            if (ioResult < 0 || ioContext == IntPtr.Zero)
            {
                error = $"Unable to open recording output file '{_outputPath}': {_api.FormatError(ioResult)}";
                return false;
            }

            // AVFormatContext.pb sits at offset IntPtr.Size * 4 across FFmpeg 6/7/8/9.
            Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, ioContext);

            var headerResult = _api.AvFormatWriteHeader!(ctx, ref optionsDict);
            if (headerResult < 0)
            {
                error = $"Unable to write container header for '{_outputPath}': {_api.FormatError(headerResult)}";
                return false;
            }

            var videoTb = FFmpegAbi.GetTimeBase(outVideoStream);
            _outVideoTimeBase = new NativeRational(videoTb.Numerator, videoTb.Denominator);
            _outVideoStream = outVideoStream;
            _outAudioStream = outAudioStream;
            _hasAudioStream = outAudioStream != IntPtr.Zero;
            if (_hasAudioStream)
            {
                var audioTb = FFmpegAbi.GetTimeBase(outAudioStream);
                _outAudioTimeBase = new NativeRational(audioTb.Numerator, audioTb.Denominator);
            }

            _outputContext = ctx;
            _headerWritten = true;
            ctx = IntPtr.Zero;
            ioContext = IntPtr.Zero;
            return true;
        }
        finally
        {
            if (optionsDict != IntPtr.Zero)
            {
                _api.AvDictFree(ref optionsDict);
            }

            if (ctx != IntPtr.Zero)
            {
                var pb = Marshal.ReadIntPtr(ctx, IntPtr.Size * 4);
                if (pb != IntPtr.Zero)
                {
                    _api.AvIoCloseP!(ref pb);
                    Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, IntPtr.Zero);
                }

                _api.AvFormatFreeContext!(ctx);
            }
            else if (ioContext != IntPtr.Zero)
            {
                _api.AvIoCloseP!(ref ioContext);
            }
        }
    }

    private void WriterLoop()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            var pkt = item.Packet;
            try
            {
                if (_limitReached)
                {
                    continue;
                }

                WritePacket(pkt, item.IsVideo);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("FrameFlux FFmpeg recorder failed writing packet: {0}", ex.Message);
            }
            finally
            {
                _api.AvPacketFree(ref pkt);
            }
        }
    }

    private void WritePacket(IntPtr packet, bool isVideo)
    {
        var info = FFmpegAbi.ReadPacket(packet);
        if (info.Size <= 0)
        {
            return;
        }

        if (isVideo)
        {
            if (!_receivedKeyframe)
            {
                if ((info.Flags & AvPktFlagKey) == 0)
                {
                    return;
                }

                _receivedKeyframe = true;
            }

            var dts = info.DecodeTimestamp != AvNoPtsValue ? info.DecodeTimestamp : info.PresentationTimestamp;
            var pts = info.PresentationTimestamp != AvNoPtsValue ? info.PresentationTimestamp : dts;
            if (_baseVideoDts == AvNoPtsValue)
            {
                _baseVideoDts = dts != AvNoPtsValue ? dts : 0;
                _baseVideoPts = pts != AvNoPtsValue ? pts : _baseVideoDts;
            }

            var rebasedDts = dts != AvNoPtsValue ? dts - _baseVideoDts : (_lastVideoDts == AvNoPtsValue ? 0 : _lastVideoDts + 1);
            var rebasedPts = pts != AvNoPtsValue ? pts - _baseVideoPts : rebasedDts;
            if (rebasedDts < 0) rebasedDts = 0;
            if (rebasedPts < rebasedDts) rebasedPts = rebasedDts;
            if (_lastVideoDts != AvNoPtsValue && rebasedDts <= _lastVideoDts)
            {
                rebasedDts = _lastVideoDts + 1;
                if (rebasedPts < rebasedDts) rebasedPts = rebasedDts;
            }

            _lastVideoDts = rebasedDts;

            FFmpegAbi.SetPacketTimestamps(packet, rebasedPts, rebasedDts);
            FFmpegAbi.SetPacketStreamIndex(packet, 0);
            FFmpegAbi.SetPacketPosition(packet, -1);
            _api.AvPacketRescaleTs!(packet, _inputVideoTimeBase, _outVideoTimeBase);

            if (_api.AvInterleavedWriteFrame!(_outputContext, packet) >= 0)
            {
                Interlocked.Increment(ref _videoFramesWritten);
                var totalBytes = Interlocked.Add(ref _bytesWritten, info.Size);
                var recordedSeconds = rebasedPts * (double)_inputVideoTimeBase.Numerator / _inputVideoTimeBase.Denominator;
                if (double.IsFinite(recordedSeconds) && recordedSeconds > 0)
                {
                    Interlocked.Exchange(ref _lastRecordedDurationTicks, TimeSpan.FromSeconds(recordedSeconds).Ticks);
                }

                CheckLimits(recordedSeconds, totalBytes);
            }
        }
        else if (_hasAudioStream && _receivedKeyframe)
        {
            var dts = info.DecodeTimestamp != AvNoPtsValue ? info.DecodeTimestamp : info.PresentationTimestamp;
            var pts = info.PresentationTimestamp != AvNoPtsValue ? info.PresentationTimestamp : dts;
            if (_baseAudioPts == AvNoPtsValue)
            {
                _baseAudioPts = dts != AvNoPtsValue ? dts : 0;
            }

            var rebasedDts = dts != AvNoPtsValue ? dts - _baseAudioPts : (_lastAudioDts == AvNoPtsValue ? 0 : _lastAudioDts + 1);
            var rebasedPts = pts != AvNoPtsValue ? pts - _baseAudioPts : rebasedDts;
            if (rebasedDts < 0) rebasedDts = 0;
            if (rebasedPts < rebasedDts) rebasedPts = rebasedDts;
            if (_lastAudioDts != AvNoPtsValue && rebasedDts <= _lastAudioDts)
            {
                rebasedDts = _lastAudioDts + 1;
                if (rebasedPts < rebasedDts) rebasedPts = rebasedDts;
            }

            _lastAudioDts = rebasedDts;

            FFmpegAbi.SetPacketTimestamps(packet, rebasedPts, rebasedDts);
            FFmpegAbi.SetPacketStreamIndex(packet, 1);
            FFmpegAbi.SetPacketPosition(packet, -1);
            _api.AvPacketRescaleTs!(packet, _inputAudioTimeBase, _outAudioTimeBase);

            if (_api.AvInterleavedWriteFrame!(_outputContext, packet) >= 0)
            {
                Interlocked.Increment(ref _audioPacketsWritten);
                var totalBytes = Interlocked.Add(ref _bytesWritten, info.Size);
                CheckLimits(_elapsed.Elapsed.TotalSeconds, totalBytes);
            }
        }
    }

    private void CheckLimits(double recordedSeconds, long totalBytes)
    {
        if (_options.MaxDuration is { } maxDuration &&
            TimeSpan.FromSeconds(Math.Max(recordedSeconds, _elapsed.Elapsed.TotalSeconds)) >= maxDuration)
        {
            _limitReached = true;
            _acceptingPackets = false;
            return;
        }

        if (_options.MaxFileSizeBytes is { } maxBytes && totalBytes >= maxBytes)
        {
            _limitReached = true;
            _acceptingPackets = false;
        }
    }

    private void CloseOutput(bool writeTrailer)
    {
        var ctx = Interlocked.Exchange(ref _outputContext, IntPtr.Zero);
        if (ctx == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (writeTrailer)
            {
                _ = _api.AvWriteTrailer!(ctx);
            }
        }
        catch
        {
        }
        finally
        {
            var pb = Marshal.ReadIntPtr(ctx, IntPtr.Size * 4);
            if (pb != IntPtr.Zero)
            {
                _api.AvIoCloseP!(ref pb);
                Marshal.WriteIntPtr(ctx, IntPtr.Size * 4, IntPtr.Zero);
            }

            _api.AvFormatFreeContext!(ctx);
        }
    }
}
