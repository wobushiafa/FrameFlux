using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace FrameFlux.Wpf;

/// <summary>
/// Shares a single 200ms <see cref="DispatcherTimer"/> per WPF <see cref="Dispatcher"/> across all
/// active <see cref="MediaView"/> instances to minimize timer overhead on multi-view layouts.
/// </summary>
internal static class MediaViewRefreshScheduler
{
    private static readonly ConditionalWeakTable<Dispatcher, DispatcherBucket> Buckets = new();

    internal static int GetActiveSubscriberCount(Dispatcher dispatcher) =>
        Buckets.TryGetValue(dispatcher, out var bucket) ? bucket.Count : 0;

    internal static bool IsRunning(Dispatcher dispatcher) =>
        Buckets.TryGetValue(dispatcher, out var bucket) && bucket.IsRunning;

    internal static void Register(Dispatcher dispatcher, Action callback)
    {
        dispatcher.VerifyAccess();
        var bucket = Buckets.GetValue(dispatcher, static d => new DispatcherBucket(d));
        bucket.Register(callback);
    }

    internal static void Unregister(Dispatcher dispatcher, Action callback)
    {
        dispatcher.VerifyAccess();
        if (Buckets.TryGetValue(dispatcher, out var bucket))
        {
            bucket.Unregister(callback);
        }
    }

    private sealed class DispatcherBucket
    {
        private readonly HashSet<Action> _callbacks = [];
        private readonly DispatcherTimer _timer;

        internal DispatcherBucket(Dispatcher dispatcher)
        {
            _timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(200),
                DispatcherPriority.Normal,
                OnTick,
                dispatcher);
            _timer.Stop();
        }

        internal int Count => _callbacks.Count;

        internal bool IsRunning => _timer.IsEnabled;

        internal void Register(Action callback)
        {
            if (_callbacks.Add(callback) && !_timer.IsEnabled)
            {
                _timer.Start();
            }
        }

        internal void Unregister(Action callback)
        {
            if (_callbacks.Remove(callback) && _callbacks.Count == 0 && _timer.IsEnabled)
            {
                _timer.Stop();
            }
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_callbacks.Count == 0)
            {
                _timer.Stop();
                return;
            }

            foreach (var callback in _callbacks.ToArray())
            {
                callback();
            }
        }
    }
}
