namespace FrameFlux.Capture.Uvc;

internal readonly record struct UvcQueuedFrame(
    byte[] Buffer,
    int Length,
    double ReadMilliseconds);

/// <summary>
/// Bounded single-slot latest-frame mailbox between the USB isochronous I/O + framing thread
/// and the asynchronous decode / GPU upload / presentation thread.
/// <para>
/// Publishing is non-blocking and drop-oldest: if decoding or rendering stalls, older complete
/// frames are recycled immediately without ever stalling USB isochronous URB resubmission.
/// Steady-state operation performs zero buffer copies and zero allocations (reusing up to 3 buffers).
/// </para>
/// </summary>
internal sealed class UvcLatestFrameMailbox : IDisposable
{
    private const int MaxRecycledBuffers = 3;

    private readonly object _sync = new();
    private readonly AutoResetEvent _frameAvailable = new(false);
    private readonly Stack<byte[]> _freeBuffers = new(MaxRecycledBuffers);
    private byte[]? _pendingBuffer;
    private int _pendingLength;
    private double _pendingReadMilliseconds;
    private long _droppedByConsumerCount;
    private bool _disposed;

    internal WaitHandle FrameAvailableHandle => _frameAvailable;

    internal long DroppedByConsumerCount
    {
        get
        {
            lock (_sync)
            {
                return _droppedByConsumerCount;
            }
        }
    }

    /// <summary>
    /// Publishes a completed frame buffer and returns a recycled buffer for the assembler to reuse
    /// (or <c>null</c> if the assembler should allocate a fresh buffer during warmup).
    /// </summary>
    internal byte[]? Publish(byte[] completedBuffer, int length, double readMilliseconds)
    {
        byte[]? replacement;
        lock (_sync)
        {
            if (_disposed)
            {
                return completedBuffer;
            }

            if (_pendingBuffer is not null)
            {
                // Drop oldest unconsumed frame and immediately recycle its buffer back to the producer.
                replacement = _pendingBuffer;
                _droppedByConsumerCount++;
            }
            else
            {
                replacement = _freeBuffers.Count > 0 ? _freeBuffers.Pop() : null;
            }

            _pendingBuffer = completedBuffer;
            _pendingLength = length;
            _pendingReadMilliseconds = readMilliseconds;
        }

        try
        {
            _frameAvailable.Set();
        }
        catch (ObjectDisposedException)
        {
            // Ignore race with Dispose during shutdown.
        }

        return replacement;
    }

    internal bool TryTake(out UvcQueuedFrame frame)
    {
        lock (_sync)
        {
            if (_disposed || _pendingBuffer is null)
            {
                frame = default;
                return false;
            }

            frame = new UvcQueuedFrame(_pendingBuffer, _pendingLength, _pendingReadMilliseconds);
            _pendingBuffer = null;
            _pendingLength = 0;
            _pendingReadMilliseconds = 0d;
            return true;
        }
    }

    internal void Recycle(byte[] buffer)
    {
        if (buffer is null || buffer.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _freeBuffers.Count >= MaxRecycledBuffers)
            {
                return;
            }

            _freeBuffers.Push(buffer);
        }
    }

    internal void SignalWakeup()
    {
        try
        {
            _frameAvailable.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingBuffer = null;
            _freeBuffers.Clear();
        }

        _frameAvailable.Dispose();
    }
}
