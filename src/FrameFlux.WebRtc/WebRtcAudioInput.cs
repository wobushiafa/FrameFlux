using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameFlux.WebRtc;

/// <summary>
/// No-op fallback <see cref="IWebRtcAudioInput"/> for platforms without a microphone backend.
/// </summary>
public sealed class NullWebRtcAudioInput : IWebRtcAudioInput
{
    public static NullWebRtcAudioInput Instance { get; } = new();

    private NullWebRtcAudioInput()
    {
    }

    public bool IsSupported => false;

    public int SampleRate => 48000;

    public int Channels => 1;

    public bool IsCapturing => false;

    public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured
    {
        add { }
        remove { }
    }

    public void Start() => throw new PlatformNotSupportedException("No local microphone capture backend is available on this platform.");

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

#if !ANDROID
/// <summary>
/// Windows microphone capture using <c>NAudio.WinMM</c> (<c>WaveInEvent</c>).
/// Opens the capture device ONLY while <see cref="Start"/> is active and releases it immediately on <see cref="Stop"/>.
/// </summary>
public sealed class WebRtcWaveInAudioInput : IWebRtcAudioInput
{
    private readonly object _sync = new();
    private readonly string? _deviceId;
    private NAudio.Wave.WaveInEvent? _waveIn;
    private bool _disposed;

    public WebRtcWaveInAudioInput(int sampleRate = 48000, int channels = 1, string? deviceId = null)
    {
        SampleRate = sampleRate > 0 ? sampleRate : 48000;
        Channels = channels is 1 or 2 ? channels : 1;
        _deviceId = deviceId;
    }

    public bool IsSupported => OperatingSystem.IsWindows() && NAudio.Wave.WaveInEvent.DeviceCount > 0;

    public int SampleRate { get; }

    public int Channels { get; }

    public bool IsCapturing
    {
        get
        {
            lock (_sync)
            {
                return _waveIn is not null;
            }
        }
    }

    public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

    public void Start()
    {
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_waveIn is not null)
            {
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("WaveIn microphone capture is only supported on Windows.");
            }

            var deviceNumber = ResolveDeviceNumber(_deviceId);
            var waveIn = new NAudio.Wave.WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new NAudio.Wave.WaveFormat(SampleRate, 16, Channels),
                BufferMilliseconds = 20,
                NumberOfBuffers = 3
            };
            waveIn.DataAvailable += OnDataAvailable;
            try
            {
                waveIn.StartRecording();
                _waveIn = waveIn;
            }
            catch
            {
                waveIn.DataAvailable -= OnDataAvailable;
                waveIn.Dispose();
                throw;
            }
        }
    }

    public void Stop()
    {
        NAudio.Wave.WaveInEvent? waveIn;
        lock (_sync)
        {
            waveIn = _waveIn;
            _waveIn = null;
        }

        if (waveIn is null)
        {
            return;
        }

        waveIn.DataAvailable -= OnDataAvailable;
        try
        {
            waveIn.StopRecording();
        }
        catch
        {
        }
        finally
        {
            waveIn.Dispose();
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
        }

        Stop();
    }

    private void OnDataAvailable(object? sender, NAudio.Wave.WaveInEventArgs e)
    {
        var handlers = SamplesCaptured;
        if (handlers is null || e.BytesRecorded < 2)
        {
            return;
        }

        var sampleCount = e.BytesRecorded / 2;
        var pcm = new short[sampleCount];
        Buffer.BlockCopy(e.Buffer, 0, pcm, 0, sampleCount * 2);

        foreach (EventHandler<ReadOnlyMemory<short>> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(this, pcm);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("WebRtcWaveInAudioInput subscriber failed: {0}", ex.Message);
            }
        }
    }

    private static int ResolveDeviceNumber(string? deviceId)
    {
        var count = NAudio.Wave.WaveInEvent.DeviceCount;
        if (count <= 0)
        {
            throw new InvalidOperationException("No audio capture device is available.");
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return 0;
        }

        if (int.TryParse(deviceId, out var index) && index >= 0 && index < count)
        {
            return index;
        }

        for (var i = 0; i < count; i++)
        {
            var caps = NAudio.Wave.WaveInEvent.GetCapabilities(i);
            if (caps.ProductName.IndexOf(deviceId, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return i;
            }
        }

        return 0;
    }
}
#else
/// <summary>
/// Compatibility microphone capture for applications that construct the desktop input
/// type on Android. Capture is routed to <see cref="WebRtcAudioRecordInput"/>.
/// </summary>
public sealed class WebRtcWaveInAudioInput : IWebRtcAudioInput
{
    private readonly WebRtcAudioRecordInput _input;

    public WebRtcWaveInAudioInput(int sampleRate = 48000, int channels = 1, string? deviceId = null)
    {
        _ = deviceId;
        _input = new WebRtcAudioRecordInput(sampleRate, channels);
        _input.SamplesCaptured += OnSamplesCaptured;
    }

    public bool IsSupported => _input.IsSupported;

    public int SampleRate => _input.SampleRate;

    public int Channels => _input.Channels;

    public bool IsCapturing => _input.IsCapturing;

    public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

    public void Start() => _input.Start();

    public void Stop() => _input.Stop();

    public void Dispose()
    {
        _input.SamplesCaptured -= OnSamplesCaptured;
        _input.Dispose();
    }

    private void OnSamplesCaptured(object? sender, ReadOnlyMemory<short> samples)
    {
        SamplesCaptured?.Invoke(this, samples);
    }
}
#endif

/// <summary>
/// Linux ALSA microphone capture via <c>libasound.so.2</c>.
/// Opens the capture PCM handle ONLY while <see cref="Start"/> is active and closes it immediately on <see cref="Stop"/>.
/// </summary>
public sealed class WebRtcAlsaAudioInput : IWebRtcAudioInput
{
    private const int SndPcmStreamCapture = 1;
    private const int SndPcmFormatS16Le = 2;
    private const int SndPcmAccessRwInterleaved = 3;

    private static readonly Lazy<AlsaCaptureApi?> Api = new(LoadApi);
    private readonly object _sync = new();
    private readonly string _deviceName;
    private IntPtr _pcm;
    private Thread? _captureThread;
    private volatile bool _running;
    private bool _disposed;

    public WebRtcAlsaAudioInput(int sampleRate = 48000, int channels = 1, string? deviceId = null)
    {
        SampleRate = sampleRate > 0 ? sampleRate : 48000;
        Channels = channels is 1 or 2 ? channels : 1;
        _deviceName = string.IsNullOrWhiteSpace(deviceId) ? "default" : deviceId;
    }

    public bool IsSupported => OperatingSystem.IsLinux() && Api.Value is not null;

    public int SampleRate { get; }

    public int Channels { get; }

    public bool IsCapturing => _running;

    public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

    public void Start()
    {
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_running)
            {
                return;
            }

            var api = Api.Value ?? throw new PlatformNotSupportedException("ALSA (libasound.so.2) is unavailable.");
            if (api.Open(out var pcm, _deviceName, SndPcmStreamCapture, 0) < 0 || pcm == IntPtr.Zero)
            {
                throw new InvalidOperationException($"Unable to open ALSA capture device '{_deviceName}'.");
            }

            if (api.SetParams(pcm, SndPcmFormatS16Le, SndPcmAccessRwInterleaved, (uint)Channels, (uint)SampleRate, 1, 40000) < 0)
            {
                api.Close(pcm);
                throw new InvalidOperationException($"Unable to configure ALSA capture device '{_deviceName}'.");
            }

            _pcm = pcm;
            _running = true;
            _captureThread = new Thread(() => CaptureLoop(api, pcm))
            {
                IsBackground = true,
                Name = "FrameFlux.WebRtc.AlsaCapture"
            };
            _captureThread.Start();
        }
    }

    public void Stop()
    {
        Thread? thread;
        IntPtr pcm;
        lock (_sync)
        {
            if (!_running && _pcm == IntPtr.Zero)
            {
                return;
            }

            _running = false;
            thread = _captureThread;
            _captureThread = null;
            pcm = _pcm;
            _pcm = IntPtr.Zero;
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        if (pcm != IntPtr.Zero)
        {
            Api.Value?.Close(pcm);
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
        }

        Stop();
    }

    private unsafe void CaptureLoop(AlsaCaptureApi api, IntPtr pcm)
    {
        var framesPerChunk = Math.Max(160, SampleRate / 50); // 20 ms
        var buffer = new short[framesPerChunk * Channels];
        while (_running)
        {
            long framesRead;
            fixed (short* ptr = buffer)
            {
                framesRead = api.ReadI(pcm, (IntPtr)ptr, (nuint)framesPerChunk);
            }

            if (framesRead < 0)
            {
                if (!_running)
                {
                    break;
                }

                api.Prepare(pcm);
                continue;
            }

            if (framesRead == 0)
            {
                continue;
            }

            var handlers = SamplesCaptured;
            if (handlers is null)
            {
                continue;
            }

            var totalSamples = (int)framesRead * Channels;
            var copy = new short[totalSamples];
            Array.Copy(buffer, 0, copy, 0, totalSamples);
            foreach (EventHandler<ReadOnlyMemory<short>> subscriber in handlers.GetInvocationList())
            {
                try
                {
                    subscriber(this, copy);
                }
                catch
                {
                }
            }
        }
    }

    private static AlsaCaptureApi? LoadApi()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        if (!NativeLibrary.TryLoad("libasound.so.2", out var handle) &&
            !NativeLibrary.TryLoad("libasound.so", out handle))
        {
            return null;
        }

        try
        {
            return new AlsaCaptureApi(
                Marshal.GetDelegateForFunctionPointer<SndPcmOpen>(NativeLibrary.GetExport(handle, "snd_pcm_open")),
                Marshal.GetDelegateForFunctionPointer<SndPcmSetParams>(NativeLibrary.GetExport(handle, "snd_pcm_set_params")),
                Marshal.GetDelegateForFunctionPointer<SndPcmReadi>(NativeLibrary.GetExport(handle, "snd_pcm_readi")),
                Marshal.GetDelegateForFunctionPointer<SndPcmPrepare>(NativeLibrary.GetExport(handle, "snd_pcm_prepare")),
                Marshal.GetDelegateForFunctionPointer<SndPcmClose>(NativeLibrary.GetExport(handle, "snd_pcm_close")));
        }
        catch
        {
            return null;
        }
    }

    private sealed record AlsaCaptureApi(
        SndPcmOpen Open,
        SndPcmSetParams SetParams,
        SndPcmReadi ReadI,
        SndPcmPrepare Prepare,
        SndPcmClose Close);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SndPcmOpen(out IntPtr pcm, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int stream, int mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SndPcmSetParams(IntPtr pcm, int format, int access, uint channels, uint rate, int softResample, uint latencyUs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint SndPcmReadi(IntPtr pcm, IntPtr buffer, nuint size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SndPcmPrepare(IntPtr pcm);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SndPcmClose(IntPtr pcm);
}

#if ANDROID
/// <summary>
/// Android microphone capture using <see cref="global::Android.Media.AudioRecord"/>.
/// Acquires the microphone ONLY while <see cref="Start"/> is active and releases it immediately on <see cref="Stop"/>.
/// </summary>
public sealed class WebRtcAudioRecordInput : IWebRtcAudioInput
{
    private readonly object _sync = new();
    private global::Android.Media.AudioRecord? _record;
    private Thread? _captureThread;
    private volatile bool _running;
    private bool _disposed;

    public WebRtcAudioRecordInput(int sampleRate = 48000, int channels = 1)
    {
        SampleRate = sampleRate > 0 ? sampleRate : 48000;
        Channels = channels is 1 or 2 ? channels : 1;
    }

    public bool IsSupported => true;

    public int SampleRate { get; }

    public int Channels { get; }

    public bool IsCapturing => _running;

    public event EventHandler<ReadOnlyMemory<short>>? SamplesCaptured;

    public void Start()
    {
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_running)
            {
                return;
            }

            var channelConfig = Channels == 1
                ? global::Android.Media.ChannelIn.Mono
                : global::Android.Media.ChannelIn.Stereo;
            var minBuffer = global::Android.Media.AudioRecord.GetMinBufferSize(
                SampleRate,
                channelConfig,
                global::Android.Media.Encoding.Pcm16bit);
            var chunkBytes = (SampleRate / 50) * Channels * 2;
            var bufferSize = Math.Max(minBuffer, chunkBytes * 4);

            var record = new global::Android.Media.AudioRecord(
                global::Android.Media.AudioSource.VoiceCommunication,
                SampleRate,
                channelConfig,
                global::Android.Media.Encoding.Pcm16bit,
                bufferSize);
            if (record.State != global::Android.Media.State.Initialized)
            {
                record.Release();
                record.Dispose();
                throw new InvalidOperationException("Unable to initialize Android AudioRecord microphone capture.");
            }

            record.StartRecording();
            _record = record;
            _running = true;
            _captureThread = new Thread(() => CaptureLoop(record))
            {
                IsBackground = true,
                Name = "FrameFlux.WebRtc.AndroidAudioCapture"
            };
            _captureThread.Start();
        }
    }

    public void Stop()
    {
        Thread? thread;
        global::Android.Media.AudioRecord? record;
        lock (_sync)
        {
            if (!_running && _record is null)
            {
                return;
            }

            _running = false;
            thread = _captureThread;
            _captureThread = null;
            record = _record;
            _record = null;
        }

        try
        {
            record?.Stop();
        }
        catch
        {
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        try
        {
            record?.Release();
        }
        catch
        {
        }
        finally
        {
            record?.Dispose();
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
        }

        Stop();
    }

    private void CaptureLoop(global::Android.Media.AudioRecord record)
    {
        var chunkSamples = Math.Max(160, (SampleRate / 50) * Channels);
        var buffer = new short[chunkSamples];
        while (_running)
        {
            var read = record.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                continue;
            }

            var handlers = SamplesCaptured;
            if (handlers is null)
            {
                continue;
            }

            var copy = new short[read];
            Array.Copy(buffer, 0, copy, 0, read);
            foreach (EventHandler<ReadOnlyMemory<short>> subscriber in handlers.GetInvocationList())
            {
                try
                {
                    subscriber(this, copy);
                }
                catch
                {
                }
            }
        }
    }
}
#endif
