using AwAUI.Threading;

namespace FrameFlux.AwAUI;

/// <summary>
/// Shares a single 200ms refresh timer across all active AwAUI <see cref="MediaViewController"/>
/// instances so multi-view video walls avoid spawning per-control timers.
/// </summary>
internal static class MediaViewRefreshScheduler
{
    private const int IntervalMilliseconds = 200;
    private static readonly object Sync = new();
    private static readonly Dictionary<Action, IDispatcher?> Subscribers = [];
    private static Timer? _timer;
    private static bool _running;

    internal static int ActiveSubscriberCount
    {
        get
        {
            lock (Sync)
            {
                return Subscribers.Count;
            }
        }
    }

    internal static bool IsRunning
    {
        get
        {
            lock (Sync)
            {
                return _running;
            }
        }
    }

    internal static void Register(Action callback, IDispatcher? dispatcher)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (Sync)
        {
            Subscribers[callback] = dispatcher;
            if (_timer is null)
            {
                _timer = new Timer(OnTick, null, IntervalMilliseconds, IntervalMilliseconds);
                _running = true;
            }
            else if (!_running)
            {
                _timer.Change(IntervalMilliseconds, IntervalMilliseconds);
                _running = true;
            }
        }
    }

    internal static void Unregister(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (Sync)
        {
            if (!Subscribers.Remove(callback))
            {
                return;
            }

            if (Subscribers.Count == 0 && _running && _timer is not null)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _running = false;
            }
        }
    }

    private static void OnTick(object? state)
    {
        KeyValuePair<Action, IDispatcher?>[] snapshot;
        lock (Sync)
        {
            if (Subscribers.Count == 0)
            {
                if (_running && _timer is not null)
                {
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                    _running = false;
                }

                return;
            }

            snapshot = [.. Subscribers];
        }

        foreach (var (callback, dispatcher) in snapshot)
        {
            try
            {
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    callback();
                }
                else
                {
                    dispatcher.Post(callback);
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceError(
                    "FrameFlux AwAUI refresh scheduler callback failed: {0}",
                    exception);
            }
        }
    }
}
