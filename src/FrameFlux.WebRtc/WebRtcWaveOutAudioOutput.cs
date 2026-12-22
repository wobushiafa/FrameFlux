#if !ANDROID
using System.Buffers;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace FrameFlux.WebRtc;

/// <summary>
/// Buffered Windows audio output for decoded WebRTC PCM samples.
/// </summary>
public sealed class WebRtcWaveOutAudioOutput : IWebRtcAudioOutput
{
    private static readonly TimeSpan MaximumBufferedDuration = TimeSpan.FromMilliseconds(250);
    private readonly object _sync = new();
    private WaveOutEvent? _output;
    private BufferedWaveProvider? _provider;
    private TimeSpan _configuredBufferDuration = TimeSpan.FromMilliseconds(500);
    private string? _outputDeviceId;
    private string? _lastError;
    private int _sampleRate;
    private int _channels;
    private double _volume = 1d;
    private bool _isMuted;
    private bool _disposed;

    public bool IsSupported => OperatingSystem.IsWindows();

    internal MediaAudioDiagnostics Diagnostics
    {
        get
        {
            lock (_sync)
            {
                return new MediaAudioDiagnostics(
                    Backend: "WaveOut",
                    OutputDeviceId: _outputDeviceId,
                    OutputDeviceName: _outputDeviceId is null ? "Default" : $"Device #{_outputDeviceId}",
                    SampleRate: _sampleRate,
                    Channels: _channels,
                    ConfiguredBufferDuration: _configuredBufferDuration,
                    QueuedDuration: _provider?.BufferedDuration ?? TimeSpan.Zero,
                    IsOperational: _output is not null && !_disposed,
                    RecoveryCount: 0,
                    LastError: _lastError);
            }
        }
    }

    internal void Configure(string? outputDeviceId, TimeSpan bufferDuration)
    {
        lock (_sync)
        {
            var normalizedBuffer = bufferDuration >= TimeSpan.FromMilliseconds(10)
                ? bufferDuration
                : TimeSpan.FromMilliseconds(500);
            var changed = !string.Equals(_outputDeviceId, outputDeviceId, StringComparison.OrdinalIgnoreCase) ||
                          _configuredBufferDuration != normalizedBuffer;
            _outputDeviceId = outputDeviceId;
            _configuredBufferDuration = normalizedBuffer;
            if (changed && _output is not null)
            {
                ReleaseBackendUnsafe();
            }
        }
    }

    public void EnsureFormat(int sampleRate, int channels)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RuntimeCompat.AtLeast(sampleRate, 4000, nameof(sampleRate));
        RuntimeCompat.AtLeast(channels, 1, nameof(channels));

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_output is not null && _sampleRate == sampleRate && _channels == channels)
            {
                return;
            }

            ReleaseBackendUnsafe();

            try
            {
                var bufferMs = Math.Clamp((int)_configuredBufferDuration.TotalMilliseconds, 50, 2000);
                var provider = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, channels))
                {
                    BufferDuration = TimeSpan.FromMilliseconds(Math.Max(bufferMs * 2, 250)),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };
                var deviceNumber = -1;
                if (!string.IsNullOrWhiteSpace(_outputDeviceId) &&
                    int.TryParse(_outputDeviceId, out var parsedDevice) &&
                    parsedDevice >= -1)
                {
                    deviceNumber = parsedDevice;
                }

                var output = new WaveOutEvent
                {
                    DeviceNumber = deviceNumber,
                    DesiredLatency = Math.Clamp(bufferMs, 40, 500),
                    NumberOfBuffers = 3
                };
                output.Init(provider);
                output.Volume = GetEffectiveVolumeUnsafe();

                _sampleRate = sampleRate;
                _channels = channels;
                _provider = provider;
                _output = output;
                _lastError = null;
                output.Play();
            }
            catch (Exception exception)
            {
                _lastError = exception.Message;
                ReleaseBackendUnsafe();
            }
        }
    }

    public void WriteSamples(ReadOnlySpan<short> samples)
    {
        if (!OperatingSystem.IsWindows() || samples.IsEmpty)
        {
            return;
        }

        lock (_sync)
        {
            var provider = _provider;
            if (_disposed || provider is null)
            {
                return;
            }

            // Sender and sound-device clocks drift independently. Drop accumulated
            // latency before the bounded buffer overflows instead of retaining stale audio.
            if (provider.BufferedDuration >= MaximumBufferedDuration)
            {
                provider.ClearBuffer();
            }

            var byteLength = checked(samples.Length * sizeof(short));
            var buffer = ArrayPool<byte>.Shared.Rent(byteLength);
            try
            {
                MemoryMarshal.AsBytes(samples).CopyTo(buffer);
                provider.AddSamples(buffer, 0, byteLength);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    public void SetVolume(double volume, bool isMuted)
    {
        lock (_sync)
        {
            _volume = Math.Clamp(volume, 0d, 1d);
            _isMuted = isMuted;
            if (_output is not null)
            {
                _output.Volume = GetEffectiveVolumeUnsafe();
            }
        }
    }

    public void Pause()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                _output?.Pause();
            }
        }
    }

    public void Resume()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                _output?.Play();
            }
        }
    }

    public void Reset()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_sync)
        {
            if (!_disposed)
            {
                _provider?.ClearBuffer();
            }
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
            ReleaseBackendUnsafe();
        }
    }

    private float GetEffectiveVolumeUnsafe() =>
        _isMuted ? 0f : (float)_volume;

    private void ReleaseBackendUnsafe()
    {
        var output = _output;
        _output = null;
        _provider = null;
        _sampleRate = 0;
        _channels = 0;

        if (output is null)
        {
            return;
        }

        try
        {
            output.Stop();
        }
        catch
        {
            // The audio device may already be unavailable.
        }

        output.Dispose();
    }
}
#endif
