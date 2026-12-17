#if !ANDROID
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FrameFlux.Capture.Uvc;
using Microsoft.Win32.SafeHandles;

namespace FrameFlux.Capture;

/// <summary>
/// Generic Windows user-mode WinUSB UVC 1.0/1.1/1.5 isochronous capture backend.
/// Requires the target camera to already be bound to the WinUSB driver (never modifies drivers or registry).
/// Uses standard UVC VS_PROBE/VS_COMMIT negotiation by default, and applies caller-specified
/// alternate setting / packet size / bandwidth caps only when explicitly requested.
/// </summary>
internal sealed unsafe class WindowsWinUsbUvcCaptureBackend : ICaptureBackend, ICaptureLiveDiagnosticsProvider
{
    private const byte UvcRequestTypeSet = 0x21; // Host-to-device, Class, Interface
    private const byte UvcRequestTypeGet = 0xA1; // Device-to-host, Class, Interface
    private const byte UvcSetCur = 0x01;
    private const byte UvcGetCur = 0x81;
    private const byte VsProbeControl = 0x01;
    private const byte VsCommitControl = 0x02;

    private const int RingQueueDepth = 8;
    private const int DefaultPacketsPerTransfer = 64;
    private const int WarmupReadTimeoutMs = 2500;
    private const int SteadyReadTimeoutMs = 1500;
    private const int MaxConsecutiveTransferFailures = 16;

    private readonly CaptureFrameBufferPool _bufferPool;
#if NET8_0_OR_GREATER
    private WindowsCaptureD3D11TexturePool? _d3d11Pool;
#endif
    private readonly object _sync = new();

    private SafeFileHandle? _deviceHandle;
    private IntPtr _controlHandle;
    private IntPtr _streamHandle;
    private bool _ownsStreamHandle;
    private IAsyncDisposable? _managedDriverBinding;
    private byte _endpointAddress;
    private int _packetBytesPerInterval;
    private UvcStreamingAlternateSetting? _selectedAltSetting;
    private MediaCaptureVideoFormat? _nativeFormat;
    private int _nativeWidth;
    private int _nativeHeight;
    private int _targetOutputWidth;
    private int _targetOutputHeight;
    private string _deviceDisplayName = string.Empty;
    private string? _diagnosticsDescription;
    private bool _hardwareActive;
    private Thread? _ioThread;
    private Thread? _decodeThread;
    private UvcLatestFrameMailbox? _frameMailbox;
    private CancellationTokenSource? _cts;
    private int _errorReported;
    private bool _disposed;

    internal WindowsWinUsbUvcCaptureBackend(CaptureFrameBufferPool bufferPool)
    {
        _bufferPool = bufferPool;
    }

    public string? CurrentDiagnosticsDescription => Volatile.Read(ref _diagnosticsDescription);

    public bool? CurrentIsHardwareVideoActive => _hardwareActive;

    public CaptureOpenResult Open(
        ParsedCaptureUri parsedUri,
        MediaOpenOptions openOptions,
        CapturePlayerOptions playerOptions)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The WinUSB UVC capture backend is only supported on Windows.");
        }

        var autoManageDriver = parsedUri.AutoManageWinUsbDriver ?? playerOptions.AutoManageWinUsbDriver;
        IAsyncDisposable? managedBinding = null;
        var target = ResolveOrAutoBindTarget(parsedUri, autoManageDriver, out managedBinding);

        SafeFileHandle? fileHandle = null;
        IntPtr controlHandle = IntPtr.Zero;
        IntPtr streamHandle = IntPtr.Zero;
        var ownsStreamHandle = false;
        var altSettingApplied = false;

        try
        {
            fileHandle = WindowsWinUsbInterop.CreateFileW(
                target.DevicePath,
                WindowsWinUsbInterop.GENERIC_READ | WindowsWinUsbInterop.GENERIC_WRITE,
                WindowsWinUsbInterop.FILE_SHARE_READ | WindowsWinUsbInterop.FILE_SHARE_WRITE,
                IntPtr.Zero,
                WindowsWinUsbInterop.OPEN_EXISTING,
                WindowsWinUsbInterop.FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);
            if (fileHandle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                if (WindowsWinUsbInterop.IsHandleInUseError(err))
                {
                    throw new IOException(
                        $"WinUSB device '{target.DisplayName}' is already in use by another process or player " +
                        $"(winusb.sys allows only one active handle per camera; Win32 error {err}).");
                }

                throw new IOException(
                    $"Failed to open WinUSB device '{target.DisplayName}' (Win32 error {err}: {new Win32Exception(err).Message}).");
            }

            if (!WindowsWinUsbInterop.WinUsb_Initialize(fileHandle, out controlHandle) || controlHandle == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"WinUsb_Initialize failed for '{target.DisplayName}' (Win32 error {err}: {new Win32Exception(err).Message}).");
            }

            var streamingInterfaces = WindowsWinUsbDeviceEnumerator.ReadUvcStreamingInterfaces(controlHandle);
            var vs = streamingInterfaces.FirstOrDefault(static s => s.Frames.Count > 0 && s.AlternateSettings.Count > 0)
                ?? throw new InvalidOperationException(
                    $"WinUSB device '{target.DisplayName}' did not expose a valid UVC VideoStreaming descriptor.");

            (streamHandle, ownsStreamHandle) = OpenStreamingInterfaceHandle(controlHandle, vs, target.DisplayName);

            var allFormats = vs.ToMediaCaptureVideoFormats();
            var supportedFormats = allFormats.Where(IsSupportedPixelFormat).ToList();
            if (supportedFormats.Count == 0)
            {
                throw new NotSupportedException(
                    $"WinUSB UVC device '{target.DisplayName}' does not expose a supported pixel format " +
                    "(MJPEG, YUY2, NV12, YUV420P, or BGRA32).");
            }

            var selectedNative = CaptureFormatSelector.SelectBestFormat(
                supportedFormats,
                parsedUri.Width,
                parsedUri.Height,
                parsedUri.FrameRate,
                parsedUri.PixelFormat,
                openOptions.Video,
                playerOptions)
                ?? throw new InvalidOperationException(
                    $"Unable to select a compatible UVC video format for '{target.DisplayName}'.");

            var matched = vs.FindMatchingFrame(selectedNative)
                ?? throw new InvalidOperationException(
                    $"Selected format {selectedNative.Width}x{selectedNative.Height} {selectedNative.PixelFormat} " +
                    $"could not be mapped to a UVC frame descriptor on '{target.DisplayName}'.");

            var (probeBuffer, activeFrame) = NegotiateProbe(
                streamHandle,
                vs,
                matched.Frame,
                matched.FrameInterval100Ns,
                target.DisplayName);

            var probeMaxPayload = BinaryPrimitives.ReadUInt32LittleEndian(probeBuffer.AsSpan(22, 4));
            var bandwidthRequest = new UvcBandwidthRequest(
                ExplicitAlternateSetting: parsedUri.AlternateSetting ?? playerOptions.PreferredAlternateSetting,
                MaximumPacketSizeBytes: parsedUri.MaximumIsochronousPacketSize ?? playerOptions.MaximumIsochronousPacketSize,
                MaximumBandwidthMbps: parsedUri.MaximumBandwidthMbps ?? playerOptions.MaximumBandwidthMbps,
                AllowFallback: parsedUri.AllowAlternateSettingFallback ?? playerOptions.AllowAlternateSettingFallback);

            var plannedAlts = UvcBandwidthPlanner.PlanIsochronousAlternateSettings(
                vs.AlternateSettings,
                probeMaxPayload,
                bandwidthRequest);

            var (selectedAlt, packetBytes) = CommitAndSelectAlternateSetting(
                streamHandle,
                vs,
                probeBuffer,
                activeFrame,
                probeMaxPayload,
                bandwidthRequest,
                plannedAlts,
                target.DisplayName);
            altSettingApplied = true;

            var acceptedInterval = BinaryPrimitives.ReadUInt32LittleEndian(probeBuffer.AsSpan(4, 4));
            var negotiatedFps = acceptedInterval > 0
                ? Math.Round(10_000_000d / acceptedInterval, 3)
                : selectedNative.FrameRate;
            var negotiatedNative = new MediaCaptureVideoFormat(
                activeFrame.Width,
                activeFrame.Height,
                negotiatedFps,
                activeFrame.PixelFormat);

            var requestedWidth = parsedUri.Width ?? playerOptions.PreferredWidth;
            var requestedHeight = parsedUri.Height ?? playerOptions.PreferredHeight;
            var hasExplicitOutputSize = requestedWidth.HasValue || requestedHeight.HasValue;
            var (finalOutputWidth, finalOutputHeight) = hasExplicitOutputSize
                ? CaptureFormatSelector.ResolveTargetOutputSize(
                    requestedWidth,
                    requestedHeight,
                    activeFrame.Width,
                    activeFrame.Height)
                : (activeFrame.Width, activeFrame.Height);

            var usesCpuResize = finalOutputWidth != activeFrame.Width || finalOutputHeight != activeFrame.Height;
            var allowHardware = openOptions.Video.DecodingPolicy != MediaVideoDecodingPolicy.SoftwareOnly &&
                                playerOptions.EnableHardwareVideoOutput;
            var actualHardwareActive = false;

#if NET8_0_OR_GREATER
            if (allowHardware)
            {
                _d3d11Pool ??= new WindowsCaptureD3D11TexturePool();
                if (_d3d11Pool.TryGetDeviceNativePointer(out var d3d11Ptr))
                {
                    actualHardwareActive = true;
                    Marshal.Release(d3d11Ptr);
                }
            }
#endif

            var outputPixelFormat = !usesCpuResize &&
                                    activeFrame.PixelFormat == MediaCapturePixelFormat.Nv12 &&
                                    actualHardwareActive
                ? MediaCapturePixelFormat.Nv12
                : MediaCapturePixelFormat.Bgra32;

            var diagnostics = BuildDiagnosticsDescription(
                target.DisplayName,
                negotiatedNative,
                finalOutputWidth,
                finalOutputHeight,
                selectedAlt,
                packetBytes,
                outputPixelFormat,
                actualHardwareActive);

            lock (_sync)
            {
                _deviceHandle = fileHandle;
                _controlHandle = controlHandle;
                _streamHandle = streamHandle;
                _ownsStreamHandle = ownsStreamHandle;
                _managedDriverBinding = managedBinding;
                _endpointAddress = selectedAlt.EndpointAddress;
                _packetBytesPerInterval = packetBytes;
                _selectedAltSetting = selectedAlt;
                _nativeFormat = negotiatedNative;
                _nativeWidth = activeFrame.Width;
                _nativeHeight = activeFrame.Height;
                _targetOutputWidth = finalOutputWidth;
                _targetOutputHeight = finalOutputHeight;
                _deviceDisplayName = target.DisplayName;
                _hardwareActive = actualHardwareActive;
                Volatile.Write(ref _diagnosticsDescription, diagnostics);
            }

            fileHandle = null;
            controlHandle = IntPtr.Zero;
            streamHandle = IntPtr.Zero;
            ownsStreamHandle = false;
            managedBinding = null;
            altSettingApplied = false;

            return new CaptureOpenResult(
                target.DevicePath,
                target.DisplayName,
                target.PairedAudioDeviceId,
                new MediaCaptureVideoFormat(
                    finalOutputWidth,
                    finalOutputHeight,
                    negotiatedFps,
                    negotiatedNative.PixelFormat),
                outputPixelFormat,
                diagnostics,
                actualHardwareActive);
        }
        finally
        {
            if (altSettingApplied && streamHandle != IntPtr.Zero)
            {
                _ = WindowsWinUsbInterop.WinUsb_SetCurrentAlternateSetting(streamHandle, 0);
            }

            if (ownsStreamHandle && streamHandle != IntPtr.Zero)
            {
                _ = WindowsWinUsbInterop.WinUsb_Free(streamHandle);
            }

            if (controlHandle != IntPtr.Zero)
            {
                _ = WindowsWinUsbInterop.WinUsb_Free(controlHandle);
            }

            fileHandle?.Dispose();
            DisposeManagedBindingSafely(managedBinding);
        }
    }

    public void Start(
        Func<bool> prefersHardwareFrame,
        Func<bool> needsCpuFrame,
        Action<CaptureDeliveredFrame> onFrame,
        Action<Exception, bool> onError)
    {
        lock (_sync)
        {
            RuntimeCompat.NotDisposed(_disposed, this);
            if (_controlHandle == IntPtr.Zero || _streamHandle == IntPtr.Zero || _nativeFormat is null)
            {
                throw new InvalidOperationException("WinUSB UVC capture backend must be opened before starting.");
            }

            if (_ioThread is not null || _decodeThread is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var mailbox = new UvcLatestFrameMailbox();
            _frameMailbox = mailbox;
            Volatile.Write(ref _errorReported, 0);

            var ctrl = _controlHandle;
            var stream = _streamHandle;
            var endpoint = _endpointAddress;
            var packetBytes = _packetBytesPerInterval;
            var nativeFormat = _nativeFormat;
            var nativeWidth = _nativeWidth;
            var nativeHeight = _nativeHeight;
            var targetWidth = _targetOutputWidth;
            var targetHeight = _targetOutputHeight;

            _decodeThread = new Thread(() =>
                DecodeAndDeliverLoop(
                    mailbox,
                    nativeFormat,
                    nativeWidth,
                    nativeHeight,
                    targetWidth,
                    targetHeight,
                    prefersHardwareFrame,
                    needsCpuFrame,
                    onFrame,
                    onError,
                    token))
            {
                Name = "FrameFlux.WinUsbUvc.Decode",
                IsBackground = true,
                Priority = ThreadPriority.Normal
            };

            _ioThread = new Thread(() =>
                UsbIoAndFrameLoop(
                    ctrl,
                    stream,
                    endpoint,
                    packetBytes,
                    nativeFormat,
                    nativeWidth,
                    nativeHeight,
                    mailbox,
                    onError,
                    token))
            {
                Name = "FrameFlux.WinUsbUvc.Io",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _decodeThread.Start();
            _ioThread.Start();
        }
    }

    public void Stop()
    {
        Thread? ioThread;
        Thread? decodeThread;
        UvcLatestFrameMailbox? mailbox;
        CancellationTokenSource? cts;
        IntPtr streamHandle;
        byte endpoint;

        lock (_sync)
        {
            ioThread = _ioThread;
            _ioThread = null;
            decodeThread = _decodeThread;
            _decodeThread = null;
            mailbox = _frameMailbox;
            _frameMailbox = null;
            cts = _cts;
            _cts = null;
            streamHandle = _streamHandle;
            endpoint = _endpointAddress;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation races.
            }
        }

        mailbox?.SignalWakeup();

        if (streamHandle != IntPtr.Zero && endpoint != 0)
        {
            _ = WindowsWinUsbInterop.WinUsb_AbortPipe(streamHandle, endpoint);
        }

        if (ioThread is not null && !ReferenceEquals(ioThread, Thread.CurrentThread))
        {
            _ = ioThread.Join(millisecondsTimeout: 3000);
        }

        if (decodeThread is not null && !ReferenceEquals(decodeThread, Thread.CurrentThread))
        {
            _ = decodeThread.Join(millisecondsTimeout: 3000);
        }

        mailbox?.Dispose();
        cts?.Dispose();
    }

    public void Dispose()
    {
        Stop();

        SafeFileHandle? fileHandle;
        IntPtr controlHandle;
        IntPtr streamHandle;
        bool ownsStream;
        IAsyncDisposable? managedBinding;
#if NET8_0_OR_GREATER
        WindowsCaptureD3D11TexturePool? d3d11Pool;
#endif

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            fileHandle = _deviceHandle;
            _deviceHandle = null;
            controlHandle = _controlHandle;
            _controlHandle = IntPtr.Zero;
            streamHandle = _streamHandle;
            _streamHandle = IntPtr.Zero;
            ownsStream = _ownsStreamHandle;
            _ownsStreamHandle = false;
            managedBinding = _managedDriverBinding;
            _managedDriverBinding = null;
#if NET8_0_OR_GREATER
            d3d11Pool = _d3d11Pool;
            _d3d11Pool = null;
#endif
        }

        if (streamHandle != IntPtr.Zero)
        {
            // Explicitly drop back to zero-bandwidth alternate setting 0 to release USB host controller bandwidth.
            _ = WindowsWinUsbInterop.WinUsb_SetCurrentAlternateSetting(streamHandle, 0);
            if (ownsStream)
            {
                _ = WindowsWinUsbInterop.WinUsb_Free(streamHandle);
            }
        }

        if (controlHandle != IntPtr.Zero)
        {
            _ = WindowsWinUsbInterop.WinUsb_Free(controlHandle);
        }

        // Close the WinUSB file handle BEFORE releasing any managed driver lease so
        // WindowsWinUsbDeviceBinder sees zero open handles on this device and can cleanly restore usbvideo.sys.
        fileHandle?.Dispose();
#if NET8_0_OR_GREATER
        d3d11Pool?.Dispose();
#endif
        DisposeManagedBindingSafely(managedBinding);
    }

    private static WindowsWinUsbDeviceRecord ResolveOrAutoBindTarget(
        ParsedCaptureUri parsedUri,
        bool autoManageDriver,
        out IAsyncDisposable? managedBinding)
    {
        managedBinding = null;

        if (!autoManageDriver)
        {
            return WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                       parsedUri.DeviceId,
                       parsedUri.DeviceIndex,
                       includeFormats: false)
                   ?? throw new InvalidOperationException(
                       string.IsNullOrWhiteSpace(parsedUri.DeviceId)
                           ? "No WinUSB-bound UVC video capture device was found. Bind the target camera to WinUSB " +
                             "(for example via Zadig, WindowsWinUsbDeviceBinder.BindToWinUsbAsync, or by explicitly " +
                             "enabling AutoManageWinUsbDriver / autoBindWinUsb=true when running as Administrator) " +
                             "before using CaptureBackendPreference.WinUsbUvc."
                           : $"Capture device '{parsedUri.DeviceId}' is not currently bound to a WinUSB UVC interface. " +
                             "Bind the device to WinUSB (or enable AutoManageWinUsbDriver / autoBindWinUsb=true as Administrator) " +
                             "before using CaptureBackendPreference.WinUsbUvc.");
        }

        var allUvcDevices = WindowsWinUsbDeviceBinder.EnumerateUvcUsbDevices(includeDisconnected: false);
        WindowsUvcUsbDeviceInfo? targetUvc = null;

        if (!string.IsNullOrWhiteSpace(parsedUri.DeviceId))
        {
            var normalizedTarget = WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(parsedUri.DeviceId);
            if (!string.IsNullOrWhiteSpace(normalizedTarget))
            {
                targetUvc = allUvcDevices.FirstOrDefault(d =>
                    d.DeviceInstanceId.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase));
            }
        }
        else if (parsedUri.UsbPortNumber is { } targetPort)
        {
            var matches = allUvcDevices.Where(d =>
                d.UsbPortNumber == targetPort &&
                (string.IsNullOrWhiteSpace(parsedUri.UsbHubInstanceId) ||
                 string.Equals(d.ParentHubInstanceId, parsedUri.UsbHubInstanceId, StringComparison.OrdinalIgnoreCase) ||
                 (d.ParentHubInstanceId?.Contains(parsedUri.UsbHubInstanceId, StringComparison.OrdinalIgnoreCase) ?? false)))
                .ToList();
            if (matches.Count > 1 && string.IsNullOrWhiteSpace(parsedUri.UsbHubInstanceId))
            {
                throw new InvalidOperationException(
                    $"Multiple UVC cameras match USB port {targetPort} across different hubs. " +
                    "Specify 'usbHub' together with 'usbPort' to disambiguate.");
            }

            targetUvc = matches.FirstOrDefault();
        }
        else
        {
            var index = parsedUri.DeviceIndex ?? 0;
            if (index >= 0 && index < allUvcDevices.Count)
            {
                targetUvc = allUvcDevices[index];
            }
        }

        if (targetUvc is null)
        {
            var fallback = WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                parsedUri.DeviceId,
                parsedUri.DeviceIndex,
                includeFormats: false);
            if (fallback is not null)
            {
                return fallback;
            }

            throw new InvalidOperationException(
                allUvcDevices.Count == 0
                    ? "No USB Video Class (UVC) camera was found for automatic WinUSB binding."
                    : $"No matching USB Video Class (UVC) camera was found (detected {allUvcDevices.Count} UVC device(s)).");
        }

        var alreadyWinUsb = string.Equals(targetUvc.CurrentDriverService, "WINUSB", StringComparison.OrdinalIgnoreCase);

        // If already bound externally (e.g. Zadig) or already WinUSB while running non-elevated, stream directly
        // without touching drivers. Otherwise acquire a cross-process lease and bind/manage via WinUSB.
        if ((alreadyWinUsb && !targetUvc.IsManagedWinUsb) ||
            (alreadyWinUsb && !WindowsWinUsbInterop.IsUserAnAdmin()))
        {
            return WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                       targetUvc.DeviceInstanceId,
                       deviceIndex: null,
                       includeFormats: false)
                   ?? throw new InvalidOperationException(
                       $"WinUSB UVC device '{targetUvc.DisplayName}' ({targetUvc.DeviceInstanceId}) could not be opened.");
        }

        managedBinding = WindowsWinUsbDeviceBinder
            .AcquireTemporaryBindingAsync([targetUvc.DeviceInstanceId])
            .GetAwaiter()
            .GetResult();

        try
        {
            return WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                       targetUvc.DeviceInstanceId,
                       deviceIndex: null,
                       includeFormats: false)
                   ?? throw new IOException(
                       $"WinUSB driver was bound for '{targetUvc.DisplayName}' ({targetUvc.DeviceInstanceId}), " +
                       "but no accessible UVC interface could be resolved.");
        }
        catch
        {
            DisposeManagedBindingSafely(managedBinding);
            managedBinding = null;
            throw;
        }
    }

    private static void DisposeManagedBindingSafely(IAsyncDisposable? binding)
    {
        if (binding is null)
        {
            return;
        }

        try
        {
            binding.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // Never throw from Dispose / cleanup paths.
        }
    }

    private void UsbIoAndFrameLoop(
        IntPtr ctrlHandle,
        IntPtr streamHandle,
        byte endpointAddress,
        int packetBytes,
        MediaCaptureVideoFormat nativeFormat,
        int nativeWidth,
        int nativeHeight,
        UvcLatestFrameMailbox mailbox,
        Action<Exception, bool> onError,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // High-speed isochronous transfers on Windows must schedule packets in multiples of 8 microframes (1 USB frame).
        var maxPacketsByBlockCap = Math.Max(8, ((1024 * 1024) / Math.Max(1, packetBytes)) & ~7);
        var packetsPerTransfer = Math.Min(DefaultPacketsPerTransfer, maxPacketsByBlockCap);
        var blockBytes = checked(packetsPerTransfer * packetBytes);
        var totalBufferBytes = checked(blockBytes * RingQueueDepth);

        IntPtr dataPtr = IntPtr.Zero;
        WindowsWinUsbInterop.UsbdIsoPacketDescriptor* packetsPtr = null;
        NativeOverlapped* overlappedsPtr = null;
        IntPtr isochHandle = IntPtr.Zero;
        ManualResetEvent[]? events = null;
        var busy = new bool[RingQueueDepth];

        try
        {
            var assembler = new UvcFrameAssembler(nativeFormat.PixelFormat, nativeWidth, nativeHeight);

            dataPtr = Marshal.AllocHGlobal(totalBufferBytes);
            var packetsByteSize = checked(sizeof(WindowsWinUsbInterop.UsbdIsoPacketDescriptor) * packetsPerTransfer * RingQueueDepth);
            packetsPtr = (WindowsWinUsbInterop.UsbdIsoPacketDescriptor*)Marshal.AllocHGlobal(packetsByteSize);
            new Span<byte>(packetsPtr, packetsByteSize).Clear();

            var overlappedByteSize = checked(sizeof(NativeOverlapped) * RingQueueDepth);
            overlappedsPtr = (NativeOverlapped*)Marshal.AllocHGlobal(overlappedByteSize);
            new Span<byte>(overlappedsPtr, overlappedByteSize).Clear();

            events = new ManualResetEvent[RingQueueDepth];
            for (var i = 0; i < RingQueueDepth; i++)
            {
                events[i] = new ManualResetEvent(false);
            }

            if (!WindowsWinUsbInterop.WinUsb_RegisterIsochBuffer(
                    streamHandle,
                    endpointAddress,
                    dataPtr,
                    checked((uint)totalBufferBytes),
                    out isochHandle) ||
                isochHandle == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"WinUsb_RegisterIsochBuffer failed (Win32 error {err}: {new Win32Exception(err).Message}).");
            }

            if (!WindowsWinUsbInterop.WinUsb_GetCurrentFrameNumber(ctrlHandle, out var nextFrame, out _))
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException(
                    $"WinUsb_GetCurrentFrameNumber failed (Win32 error {err}: {new Win32Exception(err).Message}).");
            }

            nextFrame += 20;

            var waitHandles = new WaitHandle[2];
            waitHandles[1] = cancellationToken.WaitHandle;
            var consecutiveTransferFailures = 0;
            var lastFrameTimestamp = Stopwatch.GetTimestamp();

            for (long iteration = 0; !cancellationToken.IsCancellationRequested; iteration++)
            {
                var slot = (int)(iteration % RingQueueDepth);

                if (busy[slot])
                {
                    waitHandles[0] = events[slot];
                    var timeoutMs = iteration < RingQueueDepth * 2 ? WarmupReadTimeoutMs : SteadyReadTimeoutMs;
                    var signaled = WaitHandle.WaitAny(waitHandles, timeoutMs);
                    if (signaled == 1 || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (signaled == WaitHandle.WaitTimeout)
                    {
                        throw new IOException(
                            $"WinUSB UVC isochronous read timed out after {timeoutMs} ms on '{_deviceDisplayName}'.");
                    }

                    busy[slot] = false;
                    var completed = WindowsWinUsbInterop.WinUsb_GetOverlappedResult(
                        ctrlHandle,
                        overlappedsPtr + slot,
                        out _,
                        wait: true);
                    if (!completed)
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (cancellationToken.IsCancellationRequested || err == WindowsWinUsbInterop.ERROR_OPERATION_ABORTED)
                        {
                            break;
                        }

                        consecutiveTransferFailures++;
                        if ((iteration > RingQueueDepth && err == WindowsWinUsbInterop.ERROR_DEVICE_NOT_CONNECTED) ||
                            (iteration > RingQueueDepth + MaxConsecutiveTransferFailures &&
                             consecutiveTransferFailures >= MaxConsecutiveTransferFailures))
                        {
                            throw new IOException(
                                $"WinUSB UVC isochronous transfer failed (Win32 error {err}: {new Win32Exception(err).Message}).");
                        }
                    }
                    else
                    {
                        consecutiveTransferFailures = 0;
                        var blockBase = (byte*)dataPtr + (slot * blockBytes);
                        var packetStart = slot * packetsPerTransfer;
                        var packetEnd = packetStart + packetsPerTransfer;

                        for (var p = packetStart; p < packetEnd; p++)
                        {
                            var pkt = packetsPtr[p];
                            if (pkt.Status != 0 || pkt.Length < 2)
                            {
                                continue;
                            }

                            if (pkt.Offset > (uint)blockBytes || pkt.Length > (uint)blockBytes - pkt.Offset)
                            {
                                continue;
                            }

                            var span = new ReadOnlySpan<byte>(blockBase + (int)pkt.Offset, (int)pkt.Length);
                            assembler.ProcessPacket(span, frame =>
                            {
                                var now = Stopwatch.GetTimestamp();
                                var readMs = RuntimeCompat.Elapsed(lastFrameTimestamp, now).TotalMilliseconds;
                                lastFrameTimestamp = now;
                                return mailbox.Publish(frame.Buffer, frame.Length, readMs);
                            });
                        }
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                events[slot].Reset();
                overlappedsPtr[slot] = new NativeOverlapped
                {
                    EventHandle = events[slot].SafeWaitHandle.DangerousGetHandle()
                };

                var submitted = WindowsWinUsbInterop.WinUsb_ReadIsochPipe(
                    isochHandle,
                    checked((uint)(slot * blockBytes)),
                    checked((uint)blockBytes),
                    ref nextFrame,
                    checked((uint)packetsPerTransfer),
                    packetsPtr + (slot * packetsPerTransfer),
                    overlappedsPtr + slot);
                if (!submitted)
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != WindowsWinUsbInterop.ERROR_IO_PENDING)
                    {
                        // If host frame counter drifted (e.g., after a CPU scheduling stall), resync once.
                        if (!cancellationToken.IsCancellationRequested &&
                            WindowsWinUsbInterop.WinUsb_GetCurrentFrameNumber(ctrlHandle, out var refreshedFrame, out _))
                        {
                            nextFrame = refreshedFrame + 16;
                            events[slot].Reset();
                            overlappedsPtr[slot] = new NativeOverlapped
                            {
                                EventHandle = events[slot].SafeWaitHandle.DangerousGetHandle()
                            };

                            submitted = WindowsWinUsbInterop.WinUsb_ReadIsochPipe(
                                isochHandle,
                                checked((uint)(slot * blockBytes)),
                                checked((uint)blockBytes),
                                ref nextFrame,
                                checked((uint)packetsPerTransfer),
                                packetsPtr + (slot * packetsPerTransfer),
                                overlappedsPtr + slot);
                            if (!submitted && Marshal.GetLastWin32Error() != WindowsWinUsbInterop.ERROR_IO_PENDING)
                            {
                                var retryErr = Marshal.GetLastWin32Error();
                                throw new IOException(
                                    $"WinUsb_ReadIsochPipe failed (Win32 error {retryErr}: {new Win32Exception(retryErr).Message}).");
                            }
                        }
                        else
                        {
                            throw new IOException(
                                $"WinUsb_ReadIsochPipe failed (Win32 error {err}: {new Win32Exception(err).Message}).");
                        }
                    }
                }

                busy[slot] = true;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReportErrorOnce(onError, ex, isRecoverable: true);
        }
        finally
        {
            mailbox.SignalWakeup();

            if (isochHandle != IntPtr.Zero)
            {
                _ = WindowsWinUsbInterop.WinUsb_AbortPipe(streamHandle, endpointAddress);
                if (overlappedsPtr != null)
                {
                    for (var i = 0; i < RingQueueDepth; i++)
                    {
                        if (busy[i])
                        {
                            _ = WindowsWinUsbInterop.WinUsb_GetOverlappedResult(
                                ctrlHandle,
                                overlappedsPtr + i,
                                out _,
                                wait: true);
                        }
                    }
                }

                _ = WindowsWinUsbInterop.WinUsb_UnregisterIsochBuffer(isochHandle);
            }

            if (events is not null)
            {
                for (var i = 0; i < events.Length; i++)
                {
                    events[i]?.Dispose();
                }
            }

            if (overlappedsPtr != null)
            {
                Marshal.FreeHGlobal((IntPtr)overlappedsPtr);
            }

            if (packetsPtr != null)
            {
                Marshal.FreeHGlobal((IntPtr)packetsPtr);
            }

            if (dataPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(dataPtr);
            }
        }
    }

    private void DecodeAndDeliverLoop(
        UvcLatestFrameMailbox mailbox,
        MediaCaptureVideoFormat nativeFormat,
        int nativeWidth,
        int nativeHeight,
        int targetWidth,
        int targetHeight,
        Func<bool> prefersHardwareFrame,
        Func<bool> needsCpuFrame,
        Action<CaptureDeliveredFrame> onFrame,
        Action<Exception, bool> onError,
        CancellationToken cancellationToken)
    {
        WindowsWicJpegDecoder? wicDecoder = null;
        try
        {
            if (nativeFormat.PixelFormat == MediaCapturePixelFormat.Mjpeg)
            {
                wicDecoder = new WindowsWicJpegDecoder();
            }

            var waitHandles = new[] { mailbox.FrameAvailableHandle, cancellationToken.WaitHandle };

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!mailbox.TryTake(out var queued))
                {
                    var signaled = WaitHandle.WaitAny(waitHandles);
                    if (signaled == 1 || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!mailbox.TryTake(out queued))
                    {
                        continue;
                    }
                }

                try
                {
                    DeliverAssembledFrame(
                        new UvcAssembledFrame(queued.Buffer, queued.Length),
                        nativeFormat.PixelFormat,
                        nativeWidth,
                        nativeHeight,
                        targetWidth,
                        targetHeight,
                        queued.ReadMilliseconds,
                        wicDecoder,
                        prefersHardwareFrame,
                        needsCpuFrame,
                        onFrame);
                }
                finally
                {
                    mailbox.Recycle(queued.Buffer);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReportErrorOnce(onError, ex, isRecoverable: false);
        }
        finally
        {
            wicDecoder?.Dispose();
        }
    }

    private void ReportErrorOnce(Action<Exception, bool> onError, Exception exception, bool isRecoverable)
    {
        if (Interlocked.Exchange(ref _errorReported, 1) == 0)
        {
            onError(exception, isRecoverable);
        }
    }

    private void DeliverAssembledFrame(
        UvcAssembledFrame frame,
        MediaCapturePixelFormat nativePixelFormat,
        int nativeWidth,
        int nativeHeight,
        int targetWidth,
        int targetHeight,
        double readMs,
        WindowsWicJpegDecoder? wicDecoder,
        Func<bool> prefersHardwareFrame,
        Func<bool> needsCpuFrame,
        Action<CaptureDeliveredFrame> onFrame)
    {
        var wantHardware = _hardwareActive && prefersHardwareFrame();
        var wantCpu = needsCpuFrame();
        if (!wantHardware && !wantCpu)
        {
            return;
        }

        var decodeStart = Stopwatch.GetTimestamp();
        var needsResize = targetWidth != nativeWidth || targetHeight != nativeHeight;

#if NET8_0_OR_GREATER
        // Zero-color-conversion fast path for native NV12 when no resize is requested and GPU accepts NV12.
        if (nativePixelFormat == MediaCapturePixelFormat.Nv12 && !needsResize && wantHardware && _d3d11Pool is not null)
        {
            var expectedNv12Bytes = checked(nativeWidth * nativeHeight * 3 / 2);
            if (frame.Length < expectedNv12Bytes)
            {
                return;
            }

            CaptureMediaFrameLease? nv12HwLease = null;
            CaptureMediaFrameLease? nv12CpuLease = null;
            fixed (byte* srcPtr = frame.Buffer)
            {
                var yPlane = (IntPtr)srcPtr;
                var uvPlane = (IntPtr)(srcPtr + (nativeWidth * nativeHeight));
                _ = _d3d11Pool.TryUploadNv12Frame(
                    yPlane,
                    nativeWidth,
                    uvPlane,
                    nativeWidth,
                    nativeWidth,
                    nativeHeight,
                    out nv12HwLease);

                if (wantCpu || nv12HwLease is null)
                {
                    var bgraStride = checked(nativeWidth * 4);
                    var bgraSize = checked(bgraStride * nativeHeight);
                    var bgraBuf = _bufferPool.Rent(bgraSize);
                    try
                    {
                        var colorSpace = nativeHeight >= 720
                            ? CaptureYuvColorSpace.Bt709Limited
                            : CaptureYuvColorSpace.Bt601Limited;
                        CapturePixelConverter.Nv12ToBgra32(
                            yPlane,
                            nativeWidth,
                            uvPlane,
                            nativeWidth,
                            bgraBuf,
                            nativeWidth,
                            nativeHeight,
                            bgraStride,
                            colorSpace);
                        nv12CpuLease = CaptureMediaFrameLease.CreateBgraCpu(
                            nativeWidth,
                            nativeHeight,
                            bgraStride,
                            bgraBuf,
                            bgraSize,
                            _bufferPool);
                    }
                    catch
                    {
                        _bufferPool.Return(bgraBuf, bgraSize);
                        nv12HwLease?.Dispose();
                        throw;
                    }
                }
            }

            var nv12DecodeMs = RuntimeCompat.Elapsed(decodeStart).TotalMilliseconds;
            onFrame(new CaptureDeliveredFrame(nv12HwLease, nv12CpuLease, nativeWidth, nativeHeight, readMs, nv12DecodeMs));
            return;
        }
#endif

        var nativeStride = checked(nativeWidth * 4);
        var nativeBgraSize = checked(nativeStride * nativeHeight);
        var nativeBgra = _bufferPool.Rent(nativeBgraSize);
        var finalBgra = IntPtr.Zero;
        var finalStride = nativeStride;
        var finalSize = nativeBgraSize;
        var finalWidth = nativeWidth;
        var finalHeight = nativeHeight;

        try
        {
            if (!TryDecodeToBgra32(
                    frame,
                    nativePixelFormat,
                    nativeWidth,
                    nativeHeight,
                    nativeBgra,
                    nativeBgraSize,
                    nativeStride,
                    wicDecoder))
            {
                _bufferPool.Return(nativeBgra, nativeBgraSize);
                nativeBgra = IntPtr.Zero;
                return;
            }

            if (needsResize)
            {
                finalWidth = targetWidth;
                finalHeight = targetHeight;
                finalStride = checked(targetWidth * 4);
                finalSize = checked(finalStride * targetHeight);
                finalBgra = _bufferPool.Rent(finalSize);
                CapturePixelConverter.ResizeBgra32(
                    nativeBgra,
                    nativeWidth,
                    nativeHeight,
                    nativeStride,
                    finalBgra,
                    targetWidth,
                    targetHeight,
                    finalStride);
                _bufferPool.Return(nativeBgra, nativeBgraSize);
                nativeBgra = IntPtr.Zero;
            }
            else
            {
                finalBgra = nativeBgra;
                nativeBgra = IntPtr.Zero;
            }

            CaptureMediaFrameLease? hwLease = null;
#if NET8_0_OR_GREATER
            if (wantHardware && _d3d11Pool is not null)
            {
                _ = _d3d11Pool.TryUploadBgraFrame(finalBgra, finalWidth, finalHeight, finalStride, out hwLease);
            }
#endif

            CaptureMediaFrameLease? cpuLease = null;
            if (wantCpu || hwLease is null)
            {
                cpuLease = CaptureMediaFrameLease.CreateBgraCpu(
                    finalWidth,
                    finalHeight,
                    finalStride,
                    finalBgra,
                    finalSize,
                    _bufferPool);
                finalBgra = IntPtr.Zero;
            }
            else
            {
                _bufferPool.Return(finalBgra, finalSize);
                finalBgra = IntPtr.Zero;
            }

            var decodeMs = RuntimeCompat.Elapsed(decodeStart).TotalMilliseconds;
            onFrame(new CaptureDeliveredFrame(hwLease, cpuLease, finalWidth, finalHeight, readMs, decodeMs));
        }
        finally
        {
            if (nativeBgra != IntPtr.Zero)
            {
                _bufferPool.Return(nativeBgra, nativeBgraSize);
            }

            if (finalBgra != IntPtr.Zero)
            {
                _bufferPool.Return(finalBgra, finalSize);
            }
        }
    }

    private static bool TryDecodeToBgra32(
        UvcAssembledFrame frame,
        MediaCapturePixelFormat pixelFormat,
        int width,
        int height,
        IntPtr dstBgra,
        int dstSize,
        int dstStride,
        WindowsWicJpegDecoder? wicDecoder)
    {
        switch (pixelFormat)
        {
            case MediaCapturePixelFormat.Mjpeg:
                return wicDecoder is not null &&
                       wicDecoder.TryDecodeToBgra32(
                           frame.Buffer.AsSpan(0, frame.Length),
                           dstBgra,
                           dstSize,
                           width,
                           height,
                           dstStride,
                           out _,
                           out _);

            case MediaCapturePixelFormat.Yuy2:
            {
                var required = checked(width * height * 2);
                if (frame.Length < required)
                {
                    return false;
                }

                var colorSpace = height >= 720 ? CaptureYuvColorSpace.Bt709Limited : CaptureYuvColorSpace.Bt601Limited;
                fixed (byte* src = frame.Buffer)
                {
                    CapturePixelConverter.Yuy2ToBgra32(
                        (IntPtr)src,
                        checked(width * 2),
                        dstBgra,
                        width,
                        height,
                        dstStride,
                        colorSpace);
                }

                return true;
            }

            case MediaCapturePixelFormat.Nv12:
            {
                var ySize = checked(width * height);
                var required = checked(ySize * 3 / 2);
                if (frame.Length < required)
                {
                    return false;
                }

                var colorSpace = height >= 720 ? CaptureYuvColorSpace.Bt709Limited : CaptureYuvColorSpace.Bt601Limited;
                fixed (byte* src = frame.Buffer)
                {
                    CapturePixelConverter.Nv12ToBgra32(
                        (IntPtr)src,
                        width,
                        (IntPtr)(src + ySize),
                        width,
                        dstBgra,
                        width,
                        height,
                        dstStride,
                        colorSpace);
                }

                return true;
            }

            case MediaCapturePixelFormat.Yuv420P:
            {
                var ySize = checked(width * height);
                var uvStride = width / 2;
                var uvSize = checked(uvStride * (height / 2));
                var required = checked(ySize + uvSize * 2);
                if (frame.Length < required)
                {
                    return false;
                }

                var colorSpace = height >= 720 ? CaptureYuvColorSpace.Bt709Limited : CaptureYuvColorSpace.Bt601Limited;
                fixed (byte* src = frame.Buffer)
                {
                    CapturePixelConverter.Yuv420PToBgra32(
                        (IntPtr)src,
                        width,
                        (IntPtr)(src + ySize),
                        uvStride,
                        (IntPtr)(src + ySize + uvSize),
                        uvStride,
                        dstBgra,
                        width,
                        height,
                        dstStride,
                        colorSpace);
                }

                return true;
            }

            case MediaCapturePixelFormat.Bgra32:
            {
                var required = checked(width * height * 4);
                if (frame.Length < required)
                {
                    return false;
                }

                fixed (byte* src = frame.Buffer)
                {
                    CapturePixelConverter.Rgb32ToBgra32(
                        (IntPtr)src,
                        checked(width * 4),
                        dstBgra,
                        width,
                        height,
                        dstStride,
                        forceOpaqueAlpha: true);
                }

                return true;
            }

            default:
                return false;
        }
    }

    private static (IntPtr StreamHandle, bool OwnsHandle) OpenStreamingInterfaceHandle(
        IntPtr controlHandle,
        UvcVideoStreamingInterface vs,
        string displayName)
    {
        if (WindowsWinUsbInterop.WinUsb_QueryInterfaceSettings(controlHandle, 0, out var ctrlDesc) &&
            ctrlDesc.InterfaceNumber == vs.StreamingInterfaceNumber)
        {
            return (controlHandle, false);
        }

        // First try the parsed AssociatedInterfaceIndex.
        if (TryOpenMatchingAssociatedInterface(controlHandle, vs.AssociatedInterfaceIndex, vs.StreamingInterfaceNumber, out var direct))
        {
            return (direct, true);
        }

        // Fallback: scan associated interface indices 0..7 to accommodate composite/IAD groupings.
        IntPtr firstStreamingFallback = IntPtr.Zero;
        for (byte idx = 0; idx < 8; idx++)
        {
            if (idx == vs.AssociatedInterfaceIndex)
            {
                continue;
            }

            if (!WindowsWinUsbInterop.WinUsb_GetAssociatedInterface(controlHandle, idx, out var candidate) ||
                candidate == IntPtr.Zero)
            {
                continue;
            }

            if (WindowsWinUsbInterop.WinUsb_QueryInterfaceSettings(candidate, 0, out var desc))
            {
                if (desc.InterfaceNumber == vs.StreamingInterfaceNumber)
                {
                    if (firstStreamingFallback != IntPtr.Zero)
                    {
                        _ = WindowsWinUsbInterop.WinUsb_Free(firstStreamingFallback);
                    }

                    return (candidate, true);
                }

                if (firstStreamingFallback == IntPtr.Zero &&
                    desc.InterfaceClass == 0x0E &&
                    desc.InterfaceSubClass == 0x02)
                {
                    firstStreamingFallback = candidate;
                    continue;
                }
            }

            _ = WindowsWinUsbInterop.WinUsb_Free(candidate);
        }

        if (firstStreamingFallback != IntPtr.Zero)
        {
            return (firstStreamingFallback, true);
        }

        throw new IOException(
            $"Failed to open UVC VideoStreaming interface #{vs.StreamingInterfaceNumber} on '{displayName}'.");
    }

    private static bool TryOpenMatchingAssociatedInterface(
        IntPtr controlHandle,
        byte associatedIndex,
        byte expectedInterfaceNumber,
        out IntPtr streamHandle)
    {
        streamHandle = IntPtr.Zero;
        if (!WindowsWinUsbInterop.WinUsb_GetAssociatedInterface(controlHandle, associatedIndex, out var candidate) ||
            candidate == IntPtr.Zero)
        {
            return false;
        }

        if (WindowsWinUsbInterop.WinUsb_QueryInterfaceSettings(candidate, 0, out var desc) &&
            desc.InterfaceNumber == expectedInterfaceNumber)
        {
            streamHandle = candidate;
            return true;
        }

        _ = WindowsWinUsbInterop.WinUsb_Free(candidate);
        return false;
    }

    private static (byte[] ProbeBuffer, UvcFrameDescriptor ActiveFrame) NegotiateProbe(
        IntPtr streamHandle,
        UvcVideoStreamingInterface vs,
        UvcFrameDescriptor requestedFrame,
        uint frameInterval100Ns,
        string displayName)
    {
        var candidateLengths = new List<int>(3) { vs.DefaultProbeCommitLength };
        if (!candidateLengths.Contains(34)) candidateLengths.Add(34);
        if (!candidateLengths.Contains(26)) candidateLengths.Add(26);

        Exception? lastException = null;

        foreach (var probeLength in candidateLengths)
        {
            try
            {
                var buffer = new byte[probeLength];
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), 0x0001); // bmHint: dwFrameInterval
                buffer[2] = requestedFrame.FormatIndex;
                buffer[3] = requestedFrame.FrameIndex;
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), frameInterval100Ns);

                SendUvcControlTransfer(streamHandle, set: true, VsProbeControl, vs.StreamingInterfaceNumber, buffer);
                SendUvcControlTransfer(streamHandle, set: false, VsProbeControl, vs.StreamingInterfaceNumber, buffer);

                var activeFrame = requestedFrame;
                var returnedFormat = buffer[2];
                var returnedFrame = buffer[3];
                if (returnedFormat == 0 || returnedFrame == 0)
                {
                    buffer[2] = requestedFrame.FormatIndex;
                    buffer[3] = requestedFrame.FrameIndex;
                }
                else if (returnedFormat != requestedFrame.FormatIndex || returnedFrame != requestedFrame.FrameIndex)
                {
                    var firmwareFrame = vs.Frames.FirstOrDefault(f =>
                        f.FormatIndex == returnedFormat && f.FrameIndex == returnedFrame);
                    if (firmwareFrame is not null && IsSupportedPixelFormat(
                            new MediaCaptureVideoFormat(firmwareFrame.Width, firmwareFrame.Height, 0d, firmwareFrame.PixelFormat)))
                    {
                        activeFrame = firmwareFrame;
                    }
                    else
                    {
                        throw new IOException(
                            $"UVC camera '{displayName}' rejected format/frame ({requestedFrame.FormatIndex}/{requestedFrame.FrameIndex}) " +
                            $"and returned unsupported ({returnedFormat}/{returnedFrame}).");
                    }
                }

                return (buffer, activeFrame);
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        throw new IOException(
            $"UVC VS_PROBE negotiation failed on '{displayName}': {lastException?.Message}",
            lastException);
    }

    private static (UvcStreamingAlternateSetting SelectedAlt, int PacketBytes) CommitAndSelectAlternateSetting(
        IntPtr streamHandle,
        UvcVideoStreamingInterface vs,
        byte[] probeBuffer,
        UvcFrameDescriptor activeFrame,
        uint probeMaxPayload,
        UvcBandwidthRequest bandwidthRequest,
        IReadOnlyList<UvcStreamingAlternateSetting> plannedAlts,
        string displayName)
    {
        var hasExplicitOverride = UvcBandwidthPlanner.HasExplicitBandwidthOverride(bandwidthRequest);

        for (var i = 0; i < plannedAlts.Count; i++)
        {
            var alt = plannedAlts[i];
            var commitBuffer = (byte[])probeBuffer.Clone();
            commitBuffer[2] = activeFrame.FormatIndex;
            commitBuffer[3] = activeFrame.FrameIndex;

            if (hasExplicitOverride || i > 0 || probeMaxPayload == 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(commitBuffer.AsSpan(22, 4), checked((uint)alt.BytesPerInterval));
            }

            SendUvcControlTransfer(streamHandle, set: true, VsCommitControl, vs.StreamingInterfaceNumber, commitBuffer);

            if (WindowsWinUsbInterop.WinUsb_SetCurrentAlternateSetting(streamHandle, alt.AlternateSetting))
            {
                var actualPacketBytes = QueryIsochronousPipeBytesPerInterval(streamHandle, alt);
                return (alt, actualPacketBytes);
            }

            var err = Marshal.GetLastWin32Error();
            if (WindowsWinUsbInterop.IsBandwidthOrResourceError(err) && i + 1 < plannedAlts.Count)
            {
                continue;
            }

            var hint = WindowsWinUsbInterop.IsBandwidthOrResourceError(err)
                ? " USB host controller reported insufficient bandwidth/resources for this alternate setting. " +
                  "Try specifying a lower 'alt', 'maxBandwidthMbps', 'maxPacketSize', or 'allowAltFallback=true'."
                : string.Empty;

            throw new IOException(
                $"Failed to activate UVC Alt {alt.AlternateSetting} ({alt.BytesPerInterval} B/uFrame, " +
                $"{alt.BandwidthMbps.ToString("0.###", CultureInfo.InvariantCulture)} Mbps) on '{displayName}' " +
                $"(Win32 error {err}: {new Win32Exception(err).Message}).{hint}");
        }

        throw new IOException($"No UVC alternate setting could be activated on '{displayName}'.");
    }

    private static int QueryIsochronousPipeBytesPerInterval(IntPtr streamHandle, UvcStreamingAlternateSetting alt)
    {
        for (byte pipeIdx = 0; pipeIdx < 8; pipeIdx++)
        {
            if (!WindowsWinUsbInterop.WinUsb_QueryPipeEx(streamHandle, alt.AlternateSetting, pipeIdx, out var pipeInfo))
            {
                break;
            }

            if (pipeInfo.PipeId == alt.EndpointAddress)
            {
                if (pipeInfo.MaximumBytesPerInterval > 0)
                {
                    return checked((int)pipeInfo.MaximumBytesPerInterval);
                }

                if (pipeInfo.MaximumPacketSize > 0)
                {
                    return pipeInfo.MaximumPacketSize;
                }
            }
        }

        return alt.BytesPerInterval;
    }

    private static void SendUvcControlTransfer(
        IntPtr streamHandle,
        bool set,
        byte controlSelector,
        byte streamingInterfaceNumber,
        byte[] buffer)
    {
        var setup = new WindowsWinUsbInterop.WinUsbSetupPacket
        {
            RequestType = set ? UvcRequestTypeSet : UvcRequestTypeGet,
            Request = set ? UvcSetCur : UvcGetCur,
            Value = (ushort)(controlSelector << 8),
            Index = streamingInterfaceNumber,
            Length = checked((ushort)buffer.Length)
        };

        if (!WindowsWinUsbInterop.WinUsb_ControlTransfer(
                streamHandle,
                setup,
                buffer,
                checked((uint)buffer.Length),
                out var transferred,
                IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            var op = set ? "SET_CUR" : "GET_CUR";
            throw new IOException(
                $"UVC control transfer {op}(0x{controlSelector:X2}) failed (Win32 error {err}: {new Win32Exception(err).Message}).");
        }

        if (transferred < 26)
        {
            throw new IOException(
                $"UVC control transfer returned truncated payload ({transferred} bytes; expected at least 26).");
        }
    }

    private static bool IsSupportedPixelFormat(MediaCaptureVideoFormat format) =>
        format.PixelFormat is
            MediaCapturePixelFormat.Mjpeg or
            MediaCapturePixelFormat.Yuy2 or
            MediaCapturePixelFormat.Nv12 or
            MediaCapturePixelFormat.Yuv420P or
            MediaCapturePixelFormat.Bgra32;

    private static string BuildDiagnosticsDescription(
        string displayName,
        MediaCaptureVideoFormat nativeFormat,
        int outputWidth,
        int outputHeight,
        UvcStreamingAlternateSetting alt,
        int packetBytes,
        MediaCapturePixelFormat outputPixelFormat,
        bool hardwareActive)
    {
        var sizePart = outputWidth == nativeFormat.Width && outputHeight == nativeFormat.Height
            ? $"{nativeFormat.Width}x{nativeFormat.Height}"
            : $"{nativeFormat.Width}x{nativeFormat.Height}->{outputWidth}x{outputHeight}";
        var fpsPart = nativeFormat.FrameRate > 0
            ? $"@{nativeFormat.FrameRate.ToString("0.#", CultureInfo.InvariantCulture)}fps"
            : string.Empty;
        var bwPart = alt.BandwidthMbps.ToString("0.#", CultureInfo.InvariantCulture);
        var pathPart = hardwareActive ? "D3D11 GPU" : "CPU";
        return $"WinUSB-UVC [{displayName}: {sizePart}{fpsPart} {nativeFormat.PixelFormat} " +
               $"(Alt{alt.AlternateSetting} {packetBytes}B {bwPart}Mbps) -> {outputPixelFormat}, {pathPart}]";
    }
}
#endif
