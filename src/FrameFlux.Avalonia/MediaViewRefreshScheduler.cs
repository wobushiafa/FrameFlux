using Avalonia.Threading;

namespace FrameFlux.Avalonia;

/// <summary>
/// Shares a single 200ms UI <see cref="DispatcherTimer"/> across all active <see cref="MediaView"/>
/// instances so multi-view video walls avoid spawning per-control timers.
/// </summary>
internal static class MediaViewRefreshScheduler
{
    private static readonly HashSet<Action> Callbacks = [];
    private static DispatcherTimer? _timer;

    internal static int ActiveSubscriberCount => Callbacks.Count;

    internal static bool IsRunning => _timer?.IsEnabled == true;

    internal static void Register(Action callback)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!Callbacks.Add(callback))
        {
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(200),
                DispatcherPriority.Normal,
                OnTick);
        }

        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    internal static void Unregister(Action callback)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!Callbacks.Remove(callback))
        {
            return;
        }

        if (Callbacks.Count == 0 && _timer is not null && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        if (Callbacks.Count == 0)
        {
            _timer?.Stop();
            return;
        }

        foreach (var callback in Callbacks.ToArray())
        {
            callback();
        }
    }
}
