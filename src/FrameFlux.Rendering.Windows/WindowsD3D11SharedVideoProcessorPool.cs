using Vortice.Direct3D11;
using Vortice.DXGI;

namespace FrameFlux.Rendering.Windows;

/// <summary>
/// Reference-counted per-device pool for a shared <see cref="ID3D11VideoProcessor"/> and
/// <see cref="ID3D11VideoProcessorEnumerator"/> used as the fallback conversion path when an
/// input texture cannot be sampled directly by <see cref="WindowsD3D11ShaderRenderer"/>
/// (for example, textures lacking <see cref="BindFlags.ShaderResource"/> or exotic YUV formats).
/// Serialized under <see cref="WindowsD3D11DeviceSynchronizer"/> so all fallback streams on a
/// shared D3D11 device avoid multiplying Intel VEBOX driver heaps.
/// </summary>
internal sealed class WindowsD3D11SharedVideoProcessorPool
{
    internal static WindowsD3D11SharedVideoProcessorPool Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, Entry> _entries = [];

    internal int ActiveProcessorCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    internal Lease Acquire(
        ID3D11Device device,
        ID3D11VideoDevice videoDevice,
        ID3D11VideoContext videoContext,
        int nominalInputWidth,
        int nominalInputHeight,
        int nominalOutputWidth,
        int nominalOutputHeight)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(videoDevice);
        ArgumentNullException.ThrowIfNull(videoContext);

        var key = device.NativePointer;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.ActiveLeases++;
                return new Lease(this, key, existing);
            }

            var content = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(30, 1),
                InputWidth = checked((uint)Math.Max(1920, nominalInputWidth)),
                InputHeight = checked((uint)Math.Max(1080, nominalInputHeight)),
                OutputFrameRate = new Rational(30, 1),
                OutputWidth = checked((uint)Math.Max(1920, nominalOutputWidth)),
                OutputHeight = checked((uint)Math.Max(1080, nominalOutputHeight)),
                Usage = VideoUsage.PlaybackNormal
            };

            ID3D11VideoProcessorEnumerator? enumerator = null;
            ID3D11VideoProcessor? processor = null;
            try
            {
                videoDevice.CreateVideoProcessorEnumerator(ref content, out enumerator).CheckError();
                videoDevice.CreateVideoProcessor(enumerator, 0, out processor).CheckError();
                videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);

                var entry = new Entry(enumerator, processor) { ActiveLeases = 1 };
                _entries.Add(key, entry);
                return new Lease(this, key, entry);
            }
            catch
            {
                processor?.Dispose();
                enumerator?.Dispose();
                throw;
            }
        }
    }

    private void Release(IntPtr key, Entry entry)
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
            entry.Processor.Dispose();
            entry.Enumerator.Dispose();
        }
    }

    internal sealed class Entry(
        ID3D11VideoProcessorEnumerator enumerator,
        ID3D11VideoProcessor processor)
    {
        public readonly ID3D11VideoProcessorEnumerator Enumerator = enumerator;
        public readonly ID3D11VideoProcessor Processor = processor;
        public int ActiveLeases;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly WindowsD3D11SharedVideoProcessorPool _pool;
        private readonly IntPtr _key;
        private readonly Entry _entry;
        private int _disposed;

        internal Lease(
            WindowsD3D11SharedVideoProcessorPool pool,
            IntPtr key,
            Entry entry)
        {
            _pool = pool;
            _key = key;
            _entry = entry;
        }

        internal ID3D11VideoProcessorEnumerator Enumerator => _entry.Enumerator;
        internal ID3D11VideoProcessor Processor => _entry.Processor;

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
