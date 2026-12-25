namespace FrameFlux.AwAUI.Rendering.Linux;

internal readonly record struct LinuxX11EglDisplayResources(
    IntPtr XDisplay,
    IntPtr EglDisplay,
    IntPtr EglContext,
    IntPtr EglConfig,
    int NativeVisualId);

/// <summary>
/// Reference-counted shared Linux X11 Display / EGLDisplay / EGLContext pool so multi-stream
/// native surfaces share a single driver context instead of duplicating per-stream Mesa heaps.
/// </summary>
internal sealed class LinuxSharedX11EglDisplayPool
{
    internal static LinuxSharedX11EglDisplayPool Shared { get; } = new();

    private readonly object _sync = new();
    private Entry? _entry;

    internal Lease Acquire(
        Func<LinuxX11EglDisplayResources> create,
        Action<LinuxX11EglDisplayResources> destroy)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(destroy);

        lock (_sync)
        {
            if (_entry is not null)
            {
                _entry.RefCount++;
                return new Lease(this, _entry, destroy);
            }

            var resources = create();
            var created = new Entry(resources) { RefCount = 1 };
            _entry = created;
            return new Lease(this, created, destroy);
        }
    }

    private void Release(Entry entry, Action<LinuxX11EglDisplayResources> destroy)
    {
        var shouldDestroy = false;
        lock (_sync)
        {
            if (--entry.RefCount <= 0)
            {
                if (ReferenceEquals(_entry, entry))
                {
                    _entry = null;
                }

                shouldDestroy = true;
            }
        }

        if (shouldDestroy)
        {
            destroy(entry.Resources);
        }
    }

    internal sealed class Entry(LinuxX11EglDisplayResources resources)
    {
        internal readonly LinuxX11EglDisplayResources Resources = resources;
        internal int RefCount;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly LinuxSharedX11EglDisplayPool _pool;
        private readonly Entry _entry;
        private readonly Action<LinuxX11EglDisplayResources> _destroy;
        private int _disposed;

        internal Lease(
            LinuxSharedX11EglDisplayPool pool,
            Entry entry,
            Action<LinuxX11EglDisplayResources> destroy)
        {
            _pool = pool;
            _entry = entry;
            _destroy = destroy;
        }

        internal LinuxX11EglDisplayResources Resources => _entry.Resources;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pool.Release(_entry, _destroy);
        }
    }
}
