namespace FrameFlux.Avalonia;

internal readonly record struct SharedLinuxX11EglResources(
    IntPtr XDisplay,
    IntPtr EglDisplay,
    IntPtr EglConfig,
    IntPtr EglContext,
    int NativeVisualId);

/// <summary>
/// Reference-counted pool sharing a single X11 <c>Display</c>, <c>EGLDisplay</c>,
/// opaque <c>EGLConfig</c>, and <c>EGLContext</c> across concurrent Linux
/// <see cref="LinuxX11EglPresenter"/> instances on the Avalonia UI thread.
/// Prevents opening N X11 server connections and N Mesa/NVIDIA GL driver contexts
/// in multi-camera walls while releasing everything cleanly when active leases drop to zero.
/// </summary>
internal sealed class SharedLinuxX11EglDisplayPool
{
    internal static SharedLinuxX11EglDisplayPool Shared { get; } = new();

    private readonly object _sync = new();
    private SharedEntry? _current;
    private long _nextGeneration;

    internal int ActiveEntryCount
    {
        get
        {
            lock (_sync)
            {
                return _current is { Evicted: false } ? 1 : 0;
            }
        }
    }

    internal Lease Acquire(
        Func<SharedLinuxX11EglResources> createResources,
        Action<SharedLinuxX11EglResources> destroyResources)
    {
        ArgumentNullException.ThrowIfNull(createResources);
        ArgumentNullException.ThrowIfNull(destroyResources);

        lock (_sync)
        {
            if (_current is { Evicted: false } existing)
            {
                existing.ActiveLeases++;
                return new Lease(this, existing);
            }

            var resources = createResources();
            var entry = new SharedEntry(resources, ++_nextGeneration, destroyResources)
            {
                ActiveLeases = 1
            };
            _current = entry;
            return new Lease(this, entry);
        }
    }

    private void EvictEntry(SharedEntry entry)
    {
        lock (_sync)
        {
            if (entry.Evicted)
            {
                return;
            }

            entry.Evicted = true;
            if (ReferenceEquals(_current, entry))
            {
                _current = null;
            }
        }
    }

    private void ReleaseLease(SharedEntry entry)
    {
        var shouldDestroy = false;
        lock (_sync)
        {
            if (--entry.ActiveLeases <= 0)
            {
                entry.Evicted = true;
                if (ReferenceEquals(_current, entry))
                {
                    _current = null;
                }

                shouldDestroy = true;
            }
        }

        if (shouldDestroy)
        {
            entry.DestroyResources(entry.Resources);
        }
    }

    internal sealed class SharedEntry(
        SharedLinuxX11EglResources resources,
        long generation,
        Action<SharedLinuxX11EglResources> destroyResources)
    {
        public readonly SharedLinuxX11EglResources Resources = resources;
        public readonly long Generation = generation;
        public readonly Action<SharedLinuxX11EglResources> DestroyResources = destroyResources;
        public int ActiveLeases;
        public bool Evicted;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly SharedLinuxX11EglDisplayPool _pool;
        private readonly SharedEntry _entry;
        private int _disposed;

        internal Lease(SharedLinuxX11EglDisplayPool pool, SharedEntry entry)
        {
            _pool = pool;
            _entry = entry;
        }

        internal SharedLinuxX11EglResources Resources => _entry.Resources;

        internal long Generation => _entry.Generation;

        internal void ReportFailure() => _pool.EvictEntry(_entry);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pool.ReleaseLease(_entry);
        }
    }
}
