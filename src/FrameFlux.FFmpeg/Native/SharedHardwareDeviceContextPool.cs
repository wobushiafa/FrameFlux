using System.Globalization;

namespace FrameFlux.FFmpeg;

/// <summary>
/// Reference-counted pool for sharing FFmpeg <c>AVHWDeviceContext</c> instances
/// (such as Windows D3D11VA or Linux VAAPI) across concurrent decoder sessions.
/// Releases the underlying device cleanly when active leases drop to zero and
/// supports generation-safe eviction on device loss / initialization failures.
/// </summary>
internal sealed class HardwareDeviceContextPool
{
    internal static HardwareDeviceContextPool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<string, SharedDeviceEntry> _entries = new(StringComparer.Ordinal);
    private long _nextGeneration;

    internal delegate int CreateDeviceDelegate(out IntPtr deviceContext);
    internal delegate IntPtr AddReferenceDelegate(IntPtr deviceContext);
    internal delegate void ReleaseReferenceDelegate(ref IntPtr deviceContext);

    internal bool TryAcquire(
        string key,
        CreateDeviceDelegate createDevice,
        AddReferenceDelegate addReference,
        ReleaseReferenceDelegate releaseReference,
        out Lease? lease,
        out int errorCode)
    {
        RuntimeCompat.NotBlank(key, nameof(key));
        RuntimeCompat.NotNull(createDevice, nameof(createDevice));
        RuntimeCompat.NotNull(addReference, nameof(addReference));
        RuntimeCompat.NotNull(releaseReference, nameof(releaseReference));

        lease = null;
        errorCode = 0;

        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing) &&
                !existing.Evicted &&
                existing.MasterRef != IntPtr.Zero)
            {
                var sharedCallerRef = addReference(existing.MasterRef);
                if (sharedCallerRef != IntPtr.Zero)
                {
                    existing.ActiveLeases++;
                    lease = new Lease(this, key, existing, sharedCallerRef, releaseReference);
                    return true;
                }

                errorCode = -12; // ENOMEM
                return false;
            }

            var createResult = createDevice(out var masterRef);
            if (createResult < 0 || masterRef == IntPtr.Zero)
            {
                errorCode = createResult < 0 ? createResult : -12;
                return false;
            }

            var callerRef = addReference(masterRef);
            if (callerRef == IntPtr.Zero)
            {
                releaseReference(ref masterRef);
                errorCode = -12; // ENOMEM
                return false;
            }

            var entry = new SharedDeviceEntry(
                masterRef,
                ++_nextGeneration,
                releaseReference)
            {
                ActiveLeases = 1
            };
            _entries[key] = entry;
            lease = new Lease(this, key, entry, callerRef, releaseReference);
            return true;
        }
    }

    internal int ActiveEntryCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    private void ReleaseLease(string key, SharedDeviceEntry entry)
    {
        IntPtr masterToRelease = IntPtr.Zero;
        ReleaseReferenceDelegate? releaseDelegate = null;

        lock (_sync)
        {
            if (--entry.ActiveLeases <= 0)
            {
                if (!entry.Evicted &&
                    _entries.TryGetValue(key, out var current) &&
                    ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }

                entry.Evicted = true;
                masterToRelease = entry.MasterRef;
                entry.MasterRef = IntPtr.Zero;
                releaseDelegate = entry.ReleaseReference;
            }
        }

        if (masterToRelease != IntPtr.Zero && releaseDelegate is not null)
        {
            releaseDelegate(ref masterToRelease);
        }
    }

    private void EvictEntry(string key, SharedDeviceEntry entry)
    {
        IntPtr masterToRelease = IntPtr.Zero;
        ReleaseReferenceDelegate? releaseDelegate = null;

        lock (_sync)
        {
            if (entry.Evicted)
            {
                return;
            }

            entry.Evicted = true;
            if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(key);
            }

            masterToRelease = entry.MasterRef;
            entry.MasterRef = IntPtr.Zero;
            releaseDelegate = entry.ReleaseReference;
        }

        if (masterToRelease != IntPtr.Zero && releaseDelegate is not null)
        {
            releaseDelegate(ref masterToRelease);
        }
    }

    internal sealed class SharedDeviceEntry(
        IntPtr masterRef,
        long generation,
        ReleaseReferenceDelegate releaseReference)
    {
        public IntPtr MasterRef = masterRef;
        public readonly long Generation = generation;
        public readonly ReleaseReferenceDelegate ReleaseReference = releaseReference;
        public int ActiveLeases;
        public bool Evicted;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly HardwareDeviceContextPool _pool;
        private readonly string _key;
        private readonly SharedDeviceEntry _entry;
        private readonly ReleaseReferenceDelegate _releaseReference;
        private IntPtr _deviceContext;
        private int _disposed;

        internal Lease(
            HardwareDeviceContextPool pool,
            string key,
            SharedDeviceEntry entry,
            IntPtr deviceContext,
            ReleaseReferenceDelegate releaseReference)
        {
            _pool = pool;
            _key = key;
            _entry = entry;
            _deviceContext = deviceContext;
            _releaseReference = releaseReference;
        }

        internal IntPtr DeviceContext => Volatile.Read(ref _deviceContext);

        internal long Generation => _entry.Generation;

        internal void ReportFailure() => _pool.EvictEntry(_key, _entry);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var handle = Interlocked.Exchange(ref _deviceContext, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                _releaseReference(ref handle);
            }

            _pool.ReleaseLease(_key, _entry);
        }

        public override string ToString() =>
            string.Format(
                CultureInfo.InvariantCulture,
                "{0}#gen{1}",
                _key,
                _entry.Generation);
    }
}
