using System;
using System.Diagnostics;
using System.Threading;

namespace FrameFlux.FFmpeg;

internal sealed partial class FfmpegPlaybackClient
{
    private enum DecodeLoopOutcome
    {
        Reconnect,
        Terminate
    }

    private DecodeLoopOutcome RunPlatformDecodeLoop(
        IPlatformVideoDecoder platformDecoder,
        AudioPlaybackController? audioPlayback,
        FfmpegPerformanceTracker performanceTracker,
        TimeSpan frameInterval,
        CancellationTokenSource threadCancellationTokenSource)
    {
        var cancellationToken = threadCancellationTokenSource.Token;
        var lastFrameAt = 0L;
        while (_isRunning && !threadCancellationTokenSource.IsCancellationRequested)
        {
            if (!_isLive && !_playbackGate.IsSet)
            {
                if (platformDecoder is ISeekablePlatformVideoDecoder pausedDecoder &&
                    ProcessPendingSeek(pausedDecoder))
                {
                    _playbackSynchronizer.ResetPlaybackClock(Position.TotalSeconds);
                    audioPlayback?.Reset();
                }

                _playbackGate.Wait(TimeSpan.FromMilliseconds(25), cancellationToken);
                continue;
            }

            var decodeStart = Stopwatch.GetTimestamp();
            var hasFrame = platformDecoder.TryDecodeNextFrame(out var frame);
            if (platformDecoder is ISeekablePlatformVideoDecoder seekableDecoder &&
                ProcessPendingSeek(seekableDecoder))
            {
                _playbackSynchronizer.ResetPlaybackClock(Position.TotalSeconds);
                audioPlayback?.Reset();
                frame?.Dispose();
                continue;
            }
            _playbackSynchronizer.DrainAudio(
                platformDecoder,
                audioPlayback,
                Volatile.Read(ref _playbackRate));
            var decodeTicks = Stopwatch.GetTimestamp() - decodeStart;
            if (hasFrame && frame is not null)
            {
                RegisterReconnectSuccess();
                if (_isHttpMedia)
                {
                    Volatile.Write(ref _isBuffering, 0);
                    if (_connectionState == PlaybackConnectionState.Buffering)
                    {
                        RaiseConnectionStateChanged(PlaybackConnectionState.Connected);
                    }
                }
                if (!_isLive && frame.PresentationSeconds is { } presentationSeconds)
                {
                    Interlocked.Exchange(ref _positionTicks,
                        TimeSpan.FromSeconds(Math.Max(0, presentationSeconds)).Ticks);
                }
                using (frame)
                {
                    if (!_playbackSynchronizer.SynchronizeVideo(
                            frame.PresentationSeconds,
                            frame.PresentationSeconds,
                            audioPlayback,
                            cancellationToken) ||
                        !_frameDispatcher.IsEnabled ||
                        !FfmpegPlaybackPolicy.ShouldRenderFrame(
                            frameInterval,
                            ref lastFrameAt))
                    {
                        continue;
                    }

                    var dispatchStart = Stopwatch.GetTimestamp();
                    frame.Present();
                    var dispatchTicks = Stopwatch.GetTimestamp() - dispatchStart;
                    performanceTracker.Record(
                        platformDecoder.LastReadTicks,
                        platformDecoder.LastCodecTicks,
                        0,
                        decodeTicks,
                        0,
                        dispatchTicks);
                }

                continue;
            }

            if (!_isRunning || threadCancellationTokenSource.IsCancellationRequested)
            {
                return DecodeLoopOutcome.Terminate;
            }

            if (!_isLive)
            {
                if (Volatile.Read(ref _isLooping) != 0 &&
                    platformDecoder is ISeekablePlatformVideoDecoder loopingDecoder)
                {
                    loopingDecoder.Seek(TimeSpan.Zero);
                    Interlocked.Exchange(ref _positionTicks, 0);
                    audioPlayback?.Reset();
                    _playbackSynchronizer.ResetSession();
                    continue;
                }

                if (Duration is { } completedDuration)
                {
                    Interlocked.Exchange(ref _positionTicks, completedDuration.Ticks);
                }

                RaiseConnectionStateChanged(PlaybackConnectionState.Completed);
                while (_isRunning &&
                       !threadCancellationTokenSource.IsCancellationRequested &&
                       Volatile.Read(ref _pendingSeek) is null &&
                       Volatile.Read(ref _isLooping) == 0)
                {
                    cancellationToken.WaitHandle.WaitOne(25);
                }

                if (!_isRunning || threadCancellationTokenSource.IsCancellationRequested)
                {
                    return DecodeLoopOutcome.Terminate;
                }

                if (platformDecoder is ISeekablePlatformVideoDecoder endedDecoder)
                {
                    if (!ProcessPendingSeek(endedDecoder) && Volatile.Read(ref _isLooping) != 0)
                    {
                        endedDecoder.Seek(TimeSpan.Zero);
                        Interlocked.Exchange(ref _positionTicks, 0);
                    }

                    audioPlayback?.Reset();
                    _playbackSynchronizer.ResetSession();
                    RaiseConnectionStateChanged(PlaybackConnectionState.Connected);
                }
                continue;
            }

            var reconnect = RegisterReconnectFailure();
            RaiseStreamError(new FfmpegPlaybackError(
                FfmpegPlaybackErrorKind.EndOfStream,
                "Stream ended or no frame was received.",
                WillRetry: reconnect.RetryAllowed));
            if (!reconnect.RetryAllowed)
            {
                return DecodeLoopOutcome.Terminate;
            }

            RaiseConnectionStateChanged(PlaybackConnectionState.Reconnecting);
            SleepBeforeReconnect(threadCancellationTokenSource, reconnect.Delay);
            return DecodeLoopOutcome.Reconnect;
        }

        return DecodeLoopOutcome.Terminate;
    }

    private DecodeLoopOutcome RunFfmpegDecodeLoop(
        FfmpegDecoder decoder,
        AudioPlaybackController? audioPlayback,
        FfmpegPerformanceTracker performanceTracker,
        TimeSpan frameInterval,
        CancellationTokenSource threadCancellationTokenSource)
    {
        var cancellationToken = threadCancellationTokenSource.Token;
        var lastFrameAt = 0L;
        var decoderPlaybackRate = double.NaN;
        while (_isRunning && !threadCancellationTokenSource.IsCancellationRequested)
        {
            var playbackRate = Volatile.Read(ref _playbackRate);
            if (playbackRate != decoderPlaybackRate)
            {
                decoder.SetPlaybackRate(playbackRate);
                decoderPlaybackRate = playbackRate;
            }

            if (!_isLive && !_playbackGate.IsSet)
            {
                if (ProcessPendingSeek(decoder))
                {
                    _playbackSynchronizer.ResetPlaybackClock(Position.TotalSeconds);
                    audioPlayback?.Reset();
                }

                _playbackGate.Wait(TimeSpan.FromMilliseconds(25), cancellationToken);
                continue;
            }

            var decodeStart = Stopwatch.GetTimestamp();
            var hasFrame = decoder.TryDecodeNextFrame(out var frame);
            var decoderDiagnostics = decoder.VideoDecoderDiagnostics;
            if (decoderDiagnostics != Volatile.Read(ref _videoDecoderDiagnostics))
            {
                Volatile.Write(ref _videoDecoderDiagnostics, decoderDiagnostics);
            }
            var seekProcessed = ProcessPendingSeek(decoder);
            if (seekProcessed)
            {
                _playbackSynchronizer.ResetPlaybackClock(Position.TotalSeconds);
                audioPlayback?.Reset();
                frame?.Dispose();
                continue;
            }

            _playbackSynchronizer.DrainAudio(
                decoder,
                audioPlayback,
                playbackRate);
            var decodeTicks = Stopwatch.GetTimestamp() - decodeStart;
            if (hasFrame && frame is not null)
            {
                RegisterReconnectSuccess();
                Interlocked.Exchange(ref _positionTicks, decoder.Position.Ticks);
                try
                {
                    if (!_playbackSynchronizer.SynchronizeVideo(
                            frame,
                            decoder.Position.TotalSeconds,
                            audioPlayback,
                            cancellationToken) ||
                        !_frameDispatcher.IsEnabled ||
                        !FfmpegPlaybackPolicy.ShouldRenderFrame(
                            frameInterval,
                            ref lastFrameAt))
                    {
                        continue;
                    }

                    var dispatchMetrics = _frameDispatcher.Dispatch(
                        frame,
                        decoder,
                        _options,
                        OnFrameReceived,
                        OnFrameLeaseReceived,
                        OnSnapshotFrameLeaseReceived);
                    performanceTracker.Record(
                        decoder.LastReadTicks,
                        decoder.LastCodecTicks,
                        decoder.LastHardwareTransferTicks,
                        decodeTicks,
                        dispatchMetrics.ConvertTicks,
                        dispatchMetrics.DispatchTicks);
                }
                finally
                {
                    frame.Dispose();
                }

                continue;
            }

            if (!_isRunning || threadCancellationTokenSource.IsCancellationRequested)
            {
                return DecodeLoopOutcome.Terminate;
            }

            if (!_isLive)
            {
                if (seekProcessed)
                {
                    _playbackSynchronizer.ResetSession();
                    continue;
                }

                if (Volatile.Read(ref _isLooping) != 0)
                {
                    decoder.Seek(TimeSpan.Zero);
                    Interlocked.Exchange(ref _positionTicks, 0);
                    audioPlayback?.Reset();
                    _playbackSynchronizer.ResetSession();
                    continue;
                }

                if (Duration is { } completedDuration)
                {
                    Interlocked.Exchange(ref _positionTicks, completedDuration.Ticks);
                }

                RaiseConnectionStateChanged(PlaybackConnectionState.Completed);
                while (_isRunning &&
                       !threadCancellationTokenSource.IsCancellationRequested &&
                       Volatile.Read(ref _pendingSeek) is null &&
                       Volatile.Read(ref _isLooping) == 0)
                {
                    cancellationToken.WaitHandle.WaitOne(25);
                }

                if (!_isRunning || threadCancellationTokenSource.IsCancellationRequested)
                {
                    return DecodeLoopOutcome.Terminate;
                }

                if (!ProcessPendingSeek(decoder) && Volatile.Read(ref _isLooping) != 0)
                {
                    decoder.Seek(TimeSpan.Zero);
                    Interlocked.Exchange(ref _positionTicks, 0);
                }

                audioPlayback?.Reset();
                _playbackSynchronizer.ResetSession();
                RaiseConnectionStateChanged(PlaybackConnectionState.Connected);
                continue;
            }

            var reconnect = RegisterReconnectFailure();
            RaiseStreamError(new FfmpegPlaybackError(
                FfmpegPlaybackErrorKind.EndOfStream,
                "Stream ended or no frame was received.",
                WillRetry: reconnect.RetryAllowed));
            if (!reconnect.RetryAllowed)
            {
                return DecodeLoopOutcome.Terminate;
            }

            RaiseConnectionStateChanged(PlaybackConnectionState.Reconnecting);
            SleepBeforeReconnect(threadCancellationTokenSource, reconnect.Delay);
            return DecodeLoopOutcome.Reconnect;
        }

        return DecodeLoopOutcome.Terminate;
    }
}
