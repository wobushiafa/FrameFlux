using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameFlux.FFmpeg;

internal interface IHardwareDecoderContext : IDisposable
{
    string BackendName { get; }
    bool SupportsDirectFrameOutput { get; }
    bool IsSharedDevice { get; }
    bool WasAdaptivePoolTrimmed { get; }
    int AllocatedPoolSize { get; }
    bool ShaderResourceBindEnabled { get; }
    long LastTransferTicks { get; }
    bool IsHardwareFrame(IntPtr frame);
    int Transfer(IntPtr source, out IntPtr destination);
    int Export(IntPtr source, out IntPtr destination);
    void ReportDeviceFailure();
}

internal static class HardwareDecoderContextFactory
{
    internal static string PlatformBackendName => GetBackend()?.DisplayName ??
        "hardware acceleration";

    internal static bool TryCreate(
        FFmpegApi api,
        IntPtr decoder,
        IntPtr codecContext,
        out IHardwareDecoderContext? context,
        out string error,
        bool shareHardwareDevice = true,
        MediaHardwareMemoryProfile memoryProfile = MediaHardwareMemoryProfile.Balanced,
        int extraHardwareFrames = 3,
        bool allowAdaptivePoolTrim = true,
        bool preserveHardwareFrames = true)
    {
        var backend = GetBackend();
        if (backend is null)
        {
            context = null;
            error = "no hardware decoder backend is available for this operating system";
            return false;
        }

        var created = FFmpegHardwareDecoderContext.TryCreate(
            api,
            decoder,
            codecContext,
            backend.Value,
            out var hardwareContext,
            out error,
            shareHardwareDevice,
            memoryProfile,
            extraHardwareFrames,
            allowAdaptivePoolTrim,
            preserveHardwareFrames);
        context = hardwareContext;
        return created;
    }

    private static HardwareDecoderBackend? GetBackend()
    {
        if (OperatingSystem.IsWindows())
            return new HardwareDecoderBackend("D3D11VA", "d3d11va", true);
        if (OperatingSystem.IsLinux())
            return new HardwareDecoderBackend("VAAPI", "vaapi", true);
        return null;
    }
}

internal sealed class FFmpegHardwareDecoderContext : IHardwareDecoderContext
{
    private const int HardwareDeviceContextMethod = 0x01;
    private const int D3D11BindShaderResource = 0x08;
    private const int D3D11BindDecoder = 0x200;

    private readonly FFmpegApi _api;
    private readonly FFmpegHardwareApi _hardwareApi;
    private readonly HardwareDecoderBackend _backend;
    private static readonly FFmpegApi.GetFormatDelegate GetFormat = SelectHardwareFormat;
    private static readonly ConcurrentDictionary<IntPtr, FormatSelectionState> Formats = new();
    private IntPtr _codecContext;
    private IntPtr _deviceContext;
    private HardwareDeviceContextPool.Lease? _sharedDeviceLease;
    private IntPtr _transferFrame;
    private int _hardwarePixelFormat = -1;
    private int _drmPrimePixelFormat = -1;
    private volatile bool _wasAdaptivePoolTrimmed;
    private volatile int _allocatedPoolSize;
    private volatile bool _shaderResourceBindEnabled;

    private FFmpegHardwareDecoderContext(
        FFmpegApi api,
        FFmpegHardwareApi hardwareApi,
        HardwareDecoderBackend backend)
    {
        _api = api;
        _hardwareApi = hardwareApi;
        _backend = backend;
    }

    public string BackendName => _backend.DisplayName;
    public bool SupportsDirectFrameOutput => _backend.SupportsDirectFrameOutput;
    public bool IsSharedDevice => _sharedDeviceLease is not null;
    public bool WasAdaptivePoolTrimmed => _wasAdaptivePoolTrimmed;
    public int AllocatedPoolSize => _allocatedPoolSize;
    public bool ShaderResourceBindEnabled => _shaderResourceBindEnabled;
    public long LastTransferTicks { get; private set; }

    internal static bool TryCreate(
        FFmpegApi api,
        IntPtr decoder,
        IntPtr codecContext,
        HardwareDecoderBackend backend,
        out FFmpegHardwareDecoderContext? context,
        out string error,
        bool shareHardwareDevice = true,
        MediaHardwareMemoryProfile memoryProfile = MediaHardwareMemoryProfile.Balanced,
        int extraHardwareFrames = 3,
        bool allowAdaptivePoolTrim = true,
        bool preserveHardwareFrames = true)
    {
        context = null;
        if (!FFmpegAbi.SupportsHardwareDecoderLayout(api.CodecMajorVersion))
        {
            error = $"{backend.DisplayName} ABI is validated for FFmpeg 7, 8 and 9 x64; " +
                $"found avcodec {api.CodecMajorVersion}";
            return false;
        }

        FFmpegHardwareApi hardwareApi;
        try
        {
            hardwareApi = api.Hardware;
        }
        catch (Exception exception) when (IsHardwareApiUnavailable(exception))
        {
            error = $"the local FFmpeg build cannot initialize {backend.DisplayName}: " +
                exception.GetBaseException().Message;
            return false;
        }

        var candidate = new FFmpegHardwareDecoderContext(api, hardwareApi, backend);
        try
        {
            using var deviceTypeName = new NativeUtf8String(backend.DeviceTypeName);
            var deviceType = hardwareApi.AvHardwareDeviceFindTypeByName(deviceTypeName.Pointer);
            if (deviceType < 0)
            {
                error = $"the local FFmpeg build does not expose the {backend.DisplayName} device type";
                return false;
            }

            candidate._hardwarePixelFormat = FindHardwarePixelFormat(hardwareApi, decoder, deviceType);
            if (candidate._hardwarePixelFormat < 0)
            {
                error = $"the selected video decoder does not advertise {backend.DisplayName} support";
                return false;
            }

            IntPtr activeDeviceContext;
            if (shareHardwareDevice)
            {
                if (!HardwareDeviceContextPool.Shared.TryAcquire(
                        backend.DeviceTypeName,
                        (out IntPtr createdDevice) =>
                        {
                            createdDevice = IntPtr.Zero;
                            return hardwareApi.AvHardwareDeviceContextCreate(
                                ref createdDevice,
                                deviceType,
                                IntPtr.Zero,
                                IntPtr.Zero,
                                0);
                        },
                        buffer => hardwareApi.AvBufferReference(buffer),
                        (ref IntPtr buffer) => hardwareApi.AvBufferUnreference(ref buffer),
                        out var sharedLease,
                        out var acquireError) ||
                    sharedLease is null)
                {
                    error = $"av_hwdevice_ctx_create: {api.FormatError(acquireError)} ({acquireError})";
                    return false;
                }

                candidate._sharedDeviceLease = sharedLease;
                activeDeviceContext = sharedLease.DeviceContext;
            }
            else
            {
                var result = hardwareApi.AvHardwareDeviceContextCreate(
                    ref candidate._deviceContext, deviceType,
                    IntPtr.Zero, IntPtr.Zero, 0);
                if (result < 0)
                {
                    error = $"av_hwdevice_ctx_create: {api.FormatError(result)} ({result})";
                    return false;
                }

                activeDeviceContext = candidate._deviceContext;
            }

            candidate._transferFrame = api.AvFrameAlloc();
            if (candidate._transferFrame == IntPtr.Zero)
            {
                error = "av_frame_alloc: out of memory";
                return false;
            }

            var codecDeviceReference = hardwareApi.AvBufferReference(activeDeviceContext);
            if (codecDeviceReference == IntPtr.Zero)
            {
                error = "av_buffer_ref: out of memory";
                return false;
            }

            candidate._codecContext = codecContext;
            Formats[codecContext] = new FormatSelectionState(
                candidate,
                api,
                hardwareApi,
                activeDeviceContext,
                candidate._hardwarePixelFormat,
                string.Equals(backend.DeviceTypeName, "d3d11va", StringComparison.Ordinal),
                memoryProfile,
                Math.Clamp(extraHardwareFrames, 0, 32),
                allowAdaptivePoolTrim,
                preserveHardwareFrames);
            FFmpegAbi.ConfigureHardwareDecoderCodecContext(
                codecContext,
                codecDeviceReference,
                Marshal.GetFunctionPointerForDelegate(GetFormat),
                api.CodecMajorVersion);
            context = candidate;
            error = string.Empty;
            return true;
        }
        finally
        {
            if (context is null) candidate.Dispose();
        }
    }

    public bool IsHardwareFrame(IntPtr frame) =>
        FFmpegAbi.ReadFrameFormat(frame, _api.CodecMajorVersion) == _hardwarePixelFormat;

    public int Transfer(IntPtr source, out IntPtr destination)
    {
        destination = IntPtr.Zero;
        _api.AvFrameUnref(_transferFrame);
        var startedAt = Stopwatch.GetTimestamp();
        var result = _hardwareApi.AvHardwareFrameTransferData(_transferFrame, source, 0);
        LastTransferTicks = Stopwatch.GetTimestamp() - startedAt;
        if (result < 0) return result;

        result = _api.AvFrameCopyProperties(_transferFrame, source);
        if (result >= 0) destination = _transferFrame;
        return result;
    }

    public int Export(IntPtr source, out IntPtr destination)
    {
        destination = _api.AvFrameAlloc();
        if (destination == IntPtr.Zero)
        {
            return -12;
        }

        var drmPrimeFormat = _drmPrimePixelFormat;
        if (drmPrimeFormat < 0)
        {
            using var name = new NativeUtf8String("drm_prime");
            drmPrimeFormat = _hardwareApi.AvGetPixelFormat(name.Pointer);
            if (drmPrimeFormat < 0)
            {
                _api.AvFrameFree(ref destination);
                return -22;
            }

            _drmPrimePixelFormat = drmPrimeFormat;
        }

        FFmpegAbi.WriteFrameFormat(destination, _api.UtilMajorVersion, drmPrimeFormat);
        var result = _hardwareApi.AvHardwareFrameMap(destination, source, 1);
        if (result >= 0)
        {
            result = _api.AvFrameCopyProperties(destination, source);
            if (result >= 0)
            {
                return result;
            }
        }

        _api.AvFrameFree(ref destination);
        return result;
    }

    public void ReportDeviceFailure() => _sharedDeviceLease?.ReportFailure();

    public void Dispose()
    {
        if (_codecContext != IntPtr.Zero) Formats.TryRemove(_codecContext, out _);
        if (_transferFrame != IntPtr.Zero) _api.AvFrameFree(ref _transferFrame);
        if (_sharedDeviceLease is not null)
        {
            _sharedDeviceLease.Dispose();
            _sharedDeviceLease = null;
        }
        if (_deviceContext != IntPtr.Zero) _hardwareApi.AvBufferUnreference(ref _deviceContext);
    }

    [AOT.MonoPInvokeCallback(typeof(FFmpegApi.GetFormatDelegate))]
    private static int SelectHardwareFormat(IntPtr codecContext, IntPtr formats)
    {
        if (formats == IntPtr.Zero || !Formats.TryGetValue(codecContext, out var state)) return -1;
        for (var offset = 0; ; offset += sizeof(int))
        {
            var format = Marshal.ReadInt32(formats, offset);
            if (format == -1) return -1;
            if (format == state.HardwarePixelFormat)
            {
                TryConfigureHardwareFramesContext(codecContext, state);
                return format;
            }
        }
    }

    private static void TryConfigureHardwareFramesContext(
        IntPtr codecContext,
        FormatSelectionState state)
    {
        var getFramesParams = state.HardwareApi.AvCodecGetHwFramesParameters;
        var initFramesCtx = state.HardwareApi.AvHardwareFrameContextInit;
        if (getFramesParams is null || initFramesCtx is null || state.ActiveDeviceContext == IntPtr.Zero)
        {
            return;
        }

        var expectedHwFramesOffset = FFmpegAbi.GetHardwareFramesContextOffset(state.Api.CodecMajorVersion);
        if (!TryVerifyCodecContextOffsets(state.Api, codecContext, expectedHwFramesOffset, out var refsOffset, out var hasBFramesOffset))
        {
            return;
        }

        var codecRefs = refsOffset >= 0 ? Marshal.ReadInt32(codecContext, refsOffset) : 0;
        var hasBFrames = hasBFramesOffset >= 0 ? Marshal.ReadInt32(codecContext, hasBFramesOffset) : 0;
        var wantShaderResourceBind = state.IsD3D11Va && state.PreserveHardwareFrames;

        // First attempt: with D3D11_BIND_SHADER_RESOURCE (if applicable); if an older driver
        // rejects the combined bind flag, retry once with FFmpeg's default bind flags.
        if (TryAllocateAndAttachFramesContext(
                codecContext,
                state,
                getFramesParams,
                initFramesCtx,
                expectedHwFramesOffset,
                codecRefs,
                hasBFrames,
                addShaderResourceBind: wantShaderResourceBind))
        {
            return;
        }

        if (wantShaderResourceBind)
        {
            _ = TryAllocateAndAttachFramesContext(
                codecContext,
                state,
                getFramesParams,
                initFramesCtx,
                expectedHwFramesOffset,
                codecRefs,
                hasBFrames,
                addShaderResourceBind: false);
        }
    }

    private static bool TryAllocateAndAttachFramesContext(
        IntPtr codecContext,
        FormatSelectionState state,
        FFmpegHardwareApi.CodecGetHwFramesParametersDelegate getFramesParams,
        FFmpegHardwareApi.HardwareFrameContextInitDelegate initFramesCtx,
        int hwFramesOffset,
        int codecRefs,
        int hasBFrames,
        bool addShaderResourceBind)
    {
        if (getFramesParams(
                codecContext,
                state.ActiveDeviceContext,
                state.HardwarePixelFormat,
                out var framesRef) < 0 ||
            framesRef == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var framesData = Marshal.ReadIntPtr(framesRef, IntPtr.Size);
            var framesSize = (long)Marshal.ReadIntPtr(framesRef, IntPtr.Size * 2);
            if (framesData == IntPtr.Zero ||
                !HardwareDecodeSurfacePoolPolicy.TryResolveFramesContextLayout(framesSize, out var layout))
            {
                state.HardwareApi.AvBufferUnreference(ref framesRef);
                return false;
            }

            // Self-verify populated fields before mutating anything.
            var actualFormat = Marshal.ReadInt32(framesData, layout.FormatOffset);
            var defaultPoolSize = Marshal.ReadInt32(framesData, layout.InitialPoolSizeOffset);
            var width = Marshal.ReadInt32(framesData, layout.WidthOffset);
            var height = Marshal.ReadInt32(framesData, layout.HeightOffset);
            if (actualFormat != state.HardwarePixelFormat ||
                defaultPoolSize is < 1 or > 128 ||
                width is < 16 or > 32768 ||
                height is < 16 or > 32768)
            {
                state.HardwareApi.AvBufferUnreference(ref framesRef);
                return false;
            }

            var decision = HardwareDecodeSurfacePoolPolicy.ComputeInitialPoolSize(
                state.MemoryProfile,
                defaultPoolSize,
                state.ExtraHardwareFrames,
                codecRefs,
                hasBFrames,
                state.AllowAdaptivePoolTrim);
            Marshal.WriteInt32(framesData, layout.InitialPoolSizeOffset, decision.TargetPoolSize);

            var addedShaderResource = false;
            if (addShaderResourceBind)
            {
                var hwctx = Marshal.ReadIntPtr(framesData, layout.HwCtxOffset);
                if (hwctx != IntPtr.Zero &&
                    Marshal.ReadIntPtr(hwctx, 0) == IntPtr.Zero)
                {
                    var bindFlags = Marshal.ReadInt32(hwctx, IntPtr.Size);
                    if ((bindFlags & D3D11BindDecoder) != 0)
                    {
                        Marshal.WriteInt32(hwctx, IntPtr.Size, bindFlags | D3D11BindShaderResource);
                        addedShaderResource = true;
                    }
                }
            }

            if (initFramesCtx(framesRef) < 0)
            {
                state.HardwareApi.AvBufferUnreference(ref framesRef);
                return false;
            }

            var existingFramesRef = Marshal.ReadIntPtr(codecContext, hwFramesOffset);
            if (existingFramesRef != IntPtr.Zero)
            {
                state.HardwareApi.AvBufferUnreference(ref existingFramesRef);
            }

            Marshal.WriteIntPtr(codecContext, hwFramesOffset, framesRef);
            state.Owner._wasAdaptivePoolTrimmed = decision.IsTrimmed;
            state.Owner._allocatedPoolSize = decision.TargetPoolSize;
            state.Owner._shaderResourceBindEnabled = addedShaderResource;
            return true;
        }
        catch
        {
            if (framesRef != IntPtr.Zero)
            {
                state.HardwareApi.AvBufferUnreference(ref framesRef);
            }

            return false;
        }
    }

    private static bool TryVerifyCodecContextOffsets(
        FFmpegApi api,
        IntPtr codecContext,
        int expectedHwFramesOffset,
        out int refsOffset,
        out int hasBFramesOffset)
    {
        refsOffset = -1;
        hasBFramesOffset = -1;
        var optionOffsetField = IntPtr.Size * 2;

        using var extraHwName = new NativeUtf8String("extra_hw_frames");
        var extraOpt = api.AvOptFind(codecContext, extraHwName.Pointer, IntPtr.Zero, 0, 0);
        if (extraOpt == IntPtr.Zero)
        {
            return false;
        }

        // In AVCodecContext (x64): hw_frames_ctx (+552, 8B), hw_device_ctx (+560, 8B),
        // hwaccel_flags (+568, 4B), extra_hw_frames (+572, 4B).
        var extraOffset = Marshal.ReadInt32(extraOpt, optionOffsetField);
        if (extraOffset - 20 != expectedHwFramesOffset)
        {
            return false;
        }

        using var refsName = new NativeUtf8String("refs");
        var refsOpt = api.AvOptFind(codecContext, refsName.Pointer, IntPtr.Zero, 0, 0);
        if (refsOpt != IntPtr.Zero)
        {
            refsOffset = Marshal.ReadInt32(refsOpt, optionOffsetField);
        }

        using var hasBName = new NativeUtf8String("has_b_frames");
        var hasBOpt = api.AvOptFind(codecContext, hasBName.Pointer, IntPtr.Zero, 0, 0);
        if (hasBOpt != IntPtr.Zero)
        {
            hasBFramesOffset = Marshal.ReadInt32(hasBOpt, optionOffsetField);
        }

        return true;
    }

    private static int FindHardwarePixelFormat(
        FFmpegHardwareApi hardwareApi,
        IntPtr decoder,
        int deviceType)
    {
        for (var index = 0; ; index++)
        {
            var config = hardwareApi.AvCodecGetHardwareConfig(decoder, index);
            if (config == IntPtr.Zero) return -1;

            var descriptor = FFmpegAbi.ReadHardwareConfig(config);
            if (descriptor.DeviceType == deviceType &&
                (descriptor.Methods & HardwareDeviceContextMethod) != 0)
                return descriptor.PixelFormat;
        }
    }

    private static bool IsHardwareApiUnavailable(Exception exception) =>
        exception is DllNotFoundException or
            EntryPointNotFoundException or
            BadImageFormatException or
            TypeInitializationException ||
        exception.InnerException is not null && IsHardwareApiUnavailable(exception.InnerException);

    private sealed class FormatSelectionState(
        FFmpegHardwareDecoderContext owner,
        FFmpegApi api,
        FFmpegHardwareApi hardwareApi,
        IntPtr activeDeviceContext,
        int hardwarePixelFormat,
        bool isD3D11Va,
        MediaHardwareMemoryProfile memoryProfile,
        int extraHardwareFrames,
        bool allowAdaptivePoolTrim,
        bool preserveHardwareFrames)
    {
        public readonly FFmpegHardwareDecoderContext Owner = owner;
        public readonly FFmpegApi Api = api;
        public readonly FFmpegHardwareApi HardwareApi = hardwareApi;
        public readonly IntPtr ActiveDeviceContext = activeDeviceContext;
        public readonly int HardwarePixelFormat = hardwarePixelFormat;
        public readonly bool IsD3D11Va = isD3D11Va;
        public readonly MediaHardwareMemoryProfile MemoryProfile = memoryProfile;
        public readonly int ExtraHardwareFrames = extraHardwareFrames;
        public readonly bool AllowAdaptivePoolTrim = allowAdaptivePoolTrim;
        public readonly bool PreserveHardwareFrames = preserveHardwareFrames;
    }
}

internal readonly record struct HardwareDecoderBackend(
    string DisplayName,
    string DeviceTypeName,
    bool SupportsDirectFrameOutput);

internal readonly record struct HardwareDecoderConfig(
    int PixelFormat,
    int Methods,
    int DeviceType);
