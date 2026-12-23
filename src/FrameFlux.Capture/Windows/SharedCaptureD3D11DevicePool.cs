#if NET8_0_OR_GREATER && !ANDROID
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace FrameFlux.Capture;

/// <summary>
/// Reference-counted process-wide D3D11 device pool for Windows local capture pipelines.
/// Prevents creating an independent WDDM <see cref="ID3D11Device"/> per camera while
/// validating device health (<see cref="ID3D11Device.DeviceRemovedReason"/>) on reuse and
/// releasing the device completely once all active capture pools dispose.
/// </summary>
internal sealed class SharedCaptureD3D11DevicePool
{
    internal static SharedCaptureD3D11DevicePool Shared { get; } = new();

    private readonly object _sync = new();
    private SharedEntry? _current;

    internal Lease Acquire()
    {
        lock (_sync)
        {
            if (_current is { Evicted: false } existing && IsHealthy(existing.Device))
            {
                existing.ActiveLeases++;
                return new Lease(this, existing);
            }

            if (_current is { } stale)
            {
                EvictLocked(stale);
            }

            var creationFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            var featureLevels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            };

            D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                creationFlags,
                featureLevels,
                out ID3D11Device? device,
                out ID3D11DeviceContext? context).CheckError();

            ID3D11Multithread? multithread = null;
            try
            {
                multithread = device!.QueryInterfaceOrNull<ID3D11Multithread>() ??
                              context?.QueryInterfaceOrNull<ID3D11Multithread>();
                multithread?.SetMultithreadProtected(true);
            }
            catch
            {
                multithread?.Dispose();
                context?.Dispose();
                device?.Dispose();
                throw;
            }

            var entry = new SharedEntry(device!, context!, multithread)
            {
                ActiveLeases = 1
            };
            _current = entry;
            return new Lease(this, entry);
        }
    }

    private static bool IsHealthy(ID3D11Device device)
    {
        try
        {
            return device.DeviceRemovedReason.Success;
        }
        catch
        {
            return false;
        }
    }

    private void EvictLocked(SharedEntry entry)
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

    private void ReportFailure(SharedEntry entry)
    {
        lock (_sync)
        {
            EvictLocked(entry);
        }
    }

    private void ReleaseLease(SharedEntry entry)
    {
        var shouldDispose = false;
        lock (_sync)
        {
            if (--entry.ActiveLeases <= 0)
            {
                if (ReferenceEquals(_current, entry))
                {
                    _current = null;
                }

                entry.Evicted = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.DisposeResources();
        }
    }

    internal sealed class SharedEntry(
        ID3D11Device device,
        ID3D11DeviceContext context,
        ID3D11Multithread? multithread)
    {
        public readonly ID3D11Device Device = device;
        public readonly ID3D11DeviceContext Context = context;
        public readonly ID3D11Multithread? Multithread = multithread;
        public int ActiveLeases;
        public bool Evicted;

        public void DisposeResources()
        {
            Multithread?.Dispose();
            Context.Dispose();
            Device.Dispose();
        }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly SharedCaptureD3D11DevicePool _pool;
        private readonly SharedEntry _entry;
        private int _disposed;

        internal Lease(SharedCaptureD3D11DevicePool pool, SharedEntry entry)
        {
            _pool = pool;
            _entry = entry;
        }

        internal ID3D11Device Device => _entry.Device;

        internal ID3D11DeviceContext Context => _entry.Context;

        internal ID3D11Multithread? Multithread => _entry.Multithread;

        internal void ReportFailure() => _pool.ReportFailure(_entry);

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
#endif
