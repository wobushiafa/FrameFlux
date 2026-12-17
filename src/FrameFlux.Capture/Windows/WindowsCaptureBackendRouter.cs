#if !ANDROID
namespace FrameFlux.Capture;

/// <summary>
/// Routes Windows capture requests between the native Media Foundation backend and the
/// explicit user-mode WinUSB UVC backend according to <see cref="CaptureBackendPreference"/>
/// and the target device's currently bound driver.
/// </summary>
internal sealed class WindowsCaptureBackendRouter : ICaptureBackend, ICaptureLiveDiagnosticsProvider
{
    private readonly CaptureFrameBufferPool _bufferPool;
    private ICaptureBackend? _activeBackend;

    internal WindowsCaptureBackendRouter(CaptureFrameBufferPool bufferPool)
    {
        _bufferPool = bufferPool;
    }

    public string? CurrentDiagnosticsDescription =>
        (_activeBackend as ICaptureLiveDiagnosticsProvider)?.CurrentDiagnosticsDescription;

    public bool? CurrentIsHardwareVideoActive =>
        (_activeBackend as ICaptureLiveDiagnosticsProvider)?.CurrentIsHardwareVideoActive;

    public CaptureOpenResult Open(
        ParsedCaptureUri parsedUri,
        MediaOpenOptions openOptions,
        CapturePlayerOptions playerOptions)
    {
        var preference = parsedUri.BackendPreference ?? playerOptions.BackendPreference;
        var autoManageWinUsb = parsedUri.AutoManageWinUsbDriver ?? playerOptions.AutoManageWinUsbDriver;
        if (preference == CaptureBackendPreference.Automatic && autoManageWinUsb)
        {
            preference = CaptureBackendPreference.WinUsbUvc;
        }

        var (backend, effectiveUri) = ResolveBackend(parsedUri, preference, autoManageWinUsb);
        try
        {
            var result = backend.Open(effectiveUri, openOptions, playerOptions);
            _activeBackend = backend;
            return result;
        }
        catch
        {
            backend.Dispose();
            throw;
        }
    }

    public void Start(
        Func<bool> prefersHardwareFrame,
        Func<bool> needsCpuFrame,
        Action<CaptureDeliveredFrame> onFrame,
        Action<Exception, bool> onError)
    {
        var active = _activeBackend
            ?? throw new InvalidOperationException("Capture backend must be opened before starting.");
        active.Start(prefersHardwareFrame, needsCpuFrame, onFrame, onError);
    }

    public void Stop() => _activeBackend?.Stop();

    public void Dispose()
    {
        var active = Interlocked.Exchange(ref _activeBackend, null);
        active?.Dispose();
    }

    private (ICaptureBackend Backend, ParsedCaptureUri EffectiveUri) ResolveBackend(
        ParsedCaptureUri parsedUri,
        CaptureBackendPreference preference,
        bool autoManageWinUsb)
    {
        if (string.IsNullOrWhiteSpace(parsedUri.DeviceId) && parsedUri.UsbPortNumber is { } targetPort)
        {
            if (preference == CaptureBackendPreference.WinUsbUvc && autoManageWinUsb)
            {
                return (new WindowsWinUsbUvcCaptureBackend(_bufferPool), parsedUri);
            }

            return ResolveByUsbTopology(parsedUri, preference, parsedUri.UsbHubInstanceId, targetPort);
        }

        switch (preference)
        {
            case CaptureBackendPreference.Native:
                return (new WindowsMediaFoundationCaptureBackend(_bufferPool), parsedUri);

            case CaptureBackendPreference.WinUsbUvc:
                return (new WindowsWinUsbUvcCaptureBackend(_bufferPool), parsedUri);

            default:
            {
                if (!string.IsNullOrWhiteSpace(parsedUri.DeviceId))
                {
                    if (WindowsWinUsbDeviceEnumerator.IsWinUsbBoundDevice(parsedUri.DeviceId))
                    {
                        return (new WindowsWinUsbUvcCaptureBackend(_bufferPool), parsedUri);
                    }

                    return (new WindowsMediaFoundationCaptureBackend(_bufferPool), parsedUri);
                }

                var merged = CaptureDeviceDiscovery.GetWindowsVideoDevices(includeFormats: false);
                var index = parsedUri.DeviceIndex ?? 0;
                if (index < 0 || index >= merged.Count)
                {
                    throw new InvalidOperationException(
                        merged.Count == 0
                            ? "No local video capture devices were detected."
                            : $"Capture device index {index} is out of range (0..{merged.Count - 1}).");
                }

                var entry = merged[index];
                var resolvedUri = parsedUri with
                {
                    DeviceId = entry.Device.DeviceId,
                    DeviceIndex = null
                };

                ICaptureBackend backend = entry.IsWinUsb
                    ? new WindowsWinUsbUvcCaptureBackend(_bufferPool)
                    : new WindowsMediaFoundationCaptureBackend(_bufferPool);
                return (backend, resolvedUri);
            }
        }
    }

    private (ICaptureBackend Backend, ParsedCaptureUri EffectiveUri) ResolveByUsbTopology(
        ParsedCaptureUri parsedUri,
        CaptureBackendPreference preference,
        string? usbHub,
        int usbPort)
    {
        var candidates = preference switch
        {
            CaptureBackendPreference.Native => WindowsMediaFoundationEnumerator
                .GetVideoDevices(includeFormats: false)
                .Select(static d => new CaptureDeviceDiscovery.WindowsDiscoveredVideoDevice(d, IsWinUsb: false))
                .ToList(),
            CaptureBackendPreference.WinUsbUvc => WindowsWinUsbDeviceEnumerator
                .GetVideoDevices(includeFormats: false)
                .Select(static d => new CaptureDeviceDiscovery.WindowsDiscoveredVideoDevice(d, IsWinUsb: true))
                .ToList(),
            _ => CaptureDeviceDiscovery.GetWindowsVideoDevices(includeFormats: false)
        };

        var matches = candidates.Where(c =>
            c.Device.UsbPortNumber == usbPort &&
            (string.IsNullOrWhiteSpace(usbHub) ||
             string.Equals(c.Device.UsbHubInstanceId, usbHub, StringComparison.OrdinalIgnoreCase) ||
             (c.Device.UsbHubInstanceId?.Contains(usbHub, StringComparison.OrdinalIgnoreCase) ?? false)))
            .ToList();

        if (matches.Count == 0)
        {
            var hubDesc = string.IsNullOrWhiteSpace(usbHub) ? "any hub" : $"hub '{usbHub}'";
            throw new InvalidOperationException(
                $"No video capture device was found on {hubDesc} at USB port {usbPort} (backend={preference}).");
        }

        if (matches.Count > 1 && string.IsNullOrWhiteSpace(usbHub))
        {
            throw new InvalidOperationException(
                $"Multiple capture devices match USB port {usbPort} across different USB hubs. " +
                "Specify 'usbHub' together with 'usbPort' to disambiguate.");
        }

        var selected = matches[0];
        var resolvedUri = parsedUri with
        {
            DeviceId = selected.Device.DeviceId,
            DeviceIndex = null
        };
        ICaptureBackend backend = selected.IsWinUsb
            ? new WindowsWinUsbUvcCaptureBackend(_bufferPool)
            : new WindowsMediaFoundationCaptureBackend(_bufferPool);
        return (backend, resolvedUri);
    }
}
#endif
