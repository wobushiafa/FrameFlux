using Vortice.Direct3D11;
using Vortice.DXGI;

namespace FrameFlux.Rendering.Windows;

/// <summary>
/// Reference-counted per-(device, width, height) pool for the private non-shared BGRA
/// staging render target used between <c>VideoProcessorBlt</c> (Video Engine) and
/// <c>CopySubresourceRegion</c> (3D Engine). Because each presentation executes both commands
/// atomically under <see cref="WindowsD3D11DeviceSynchronizer"/>, concurrent streams sharing
/// a D3D11 device can safely reuse a single staging texture instead of allocating one per stream.
/// </summary>
internal sealed class WindowsD3D11SharedStagingTexturePool
{
    internal static WindowsD3D11SharedStagingTexturePool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<StagingTextureKey, StagingEntry> _entries = [];

    internal int ActiveTextureCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    internal Lease Acquire(ID3D11Device device, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(device);
        var key = new StagingTextureKey(device.NativePointer, width, height);

        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.ActiveLeases++;
                return new Lease(this, key, existing);
            }

            var privateDescription = new Texture2DDescription
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };
            var texture = device.CreateTexture2D(privateDescription);
            var entry = new StagingEntry(texture) { ActiveLeases = 1 };
            _entries.Add(key, entry);
            return new Lease(this, key, entry);
        }
    }

    private void Release(StagingTextureKey key, StagingEntry entry)
    {
        var shouldDispose = false;
        lock (_sync)
        {
            if (--entry.ActiveLeases <= 0)
            {
                if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }

                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Texture.Dispose();
        }
    }

    internal readonly record struct StagingTextureKey(
        IntPtr DevicePointer,
        int Width,
        int Height);

    internal sealed class StagingEntry(ID3D11Texture2D texture)
    {
        public readonly ID3D11Texture2D Texture = texture;
        public int ActiveLeases;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly WindowsD3D11SharedStagingTexturePool _pool;
        private readonly StagingTextureKey _key;
        private readonly StagingEntry _entry;
        private int _disposed;

        internal Lease(
            WindowsD3D11SharedStagingTexturePool pool,
            StagingTextureKey key,
            StagingEntry entry)
        {
            _pool = pool;
            _key = key;
            _entry = entry;
        }

        internal ID3D11Texture2D Texture => _entry.Texture;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pool.Release(_key, _entry);
        }
    }
}
