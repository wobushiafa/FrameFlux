#if !ANDROID
using System.Runtime.InteropServices;
using FrameFlux.Capture.Uvc;

namespace FrameFlux.Capture;

internal sealed record WindowsWinUsbDeviceRecord(
    string DeviceInstanceId,
    string DevicePath,
    string DisplayName,
    string? PairedAudioDeviceId,
    IReadOnlyList<MediaCaptureVideoFormat> Formats,
    string? UsbHubInstanceId = null,
    int? UsbPortNumber = null);

internal static unsafe class WindowsWinUsbDeviceEnumerator
{
    /// <summary>
    /// Extracts a normalized Windows USB device instance ID (e.g. <c>USB\VID_1234&amp;PID_5678&amp;MI_00\7&amp;1234ABCD&amp;0&amp;0000</c>)
    /// from either a Media Foundation symbolic link, a WinUSB interface path, or a raw PnP instance ID.
    /// </summary>
    internal static string? NormalizeDeviceInstanceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            text = text[4..];
            var guidStart = text.IndexOf("#{", StringComparison.Ordinal);
            if (guidStart > 0)
            {
                text = text[..guidStart];
            }

            text = text.Replace('#', '\\');
        }

        return text.TrimEnd('\\').ToUpperInvariant();
    }

    internal static IReadOnlyList<MediaCaptureDeviceInfo> GetVideoDevices(bool includeFormats)
    {
        var records = EnumerateWinUsbUvcDevices(includeFormats);
        if (records.Count == 0)
        {
            return [];
        }

        var raw = records
            .Select(static r => (
                r.DevicePath,
                r.DisplayName,
                r.Formats,
                r.PairedAudioDeviceId,
                r.UsbHubInstanceId,
                r.UsbPortNumber))
            .ToList();
        return CaptureDeviceDiscovery.AssignUniqueDisplayNames(raw);
    }

    internal static IReadOnlyList<MediaCaptureVideoFormat> GetVideoFormats(string deviceId)
    {
        var match = TryResolveDevice(deviceId, deviceIndex: null, includeFormats: true);
        return match?.Formats ?? [];
    }

    internal static WindowsWinUsbDeviceRecord? TryResolveDevice(
        string? deviceId,
        int? deviceIndex,
        bool includeFormats = false)
    {
        var records = EnumerateWinUsbUvcDevices(includeFormats);
        if (records.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var exact = records.FirstOrDefault(r =>
                r.DevicePath.Equals(deviceId, StringComparison.OrdinalIgnoreCase) ||
                r.DeviceInstanceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var normalizedTarget = NormalizeDeviceInstanceId(deviceId);
            if (!string.IsNullOrWhiteSpace(normalizedTarget))
            {
                return records.FirstOrDefault(r =>
                    r.DeviceInstanceId.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        var index = deviceIndex ?? 0;
        return index >= 0 && index < records.Count ? records[index] : null;
    }

    internal static bool IsWinUsbBoundDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        return TryResolveDevice(deviceId, deviceIndex: null, includeFormats: false) is not null;
    }

    internal static IReadOnlyList<WindowsWinUsbDeviceRecord> EnumerateWinUsbUvcDevices(bool includeFormats)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var audioDevices = WindowsWasapiAudioBridge.GetAudioCaptureDevices();
        var results = new List<WindowsWinUsbDeviceRecord>();
        var seenInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var devInfoSet = WindowsWinUsbInterop.SetupDiGetClassDevsW(
            IntPtr.Zero,
            "USB",
            IntPtr.Zero,
            WindowsWinUsbInterop.DIGCF_PRESENT | WindowsWinUsbInterop.DIGCF_ALLCLASSES);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            return results;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var devInfo = new WindowsWinUsbInterop.SpDevInfoData
                {
                    Size = (uint)sizeof(WindowsWinUsbInterop.SpDevInfoData)
                };

                if (!WindowsWinUsbInterop.SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfo))
                {
                    break;
                }

                var service = WindowsWinUsbInterop.ReadDeviceRegistryString(
                    devInfoSet,
                    ref devInfo,
                    WindowsWinUsbInterop.SPDRP_SERVICE);
                if (!string.Equals(service, "WINUSB", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var instanceId = WindowsWinUsbInterop.ReadDeviceInstanceId(devInfoSet, ref devInfo);
                if (string.IsNullOrWhiteSpace(instanceId) || !seenInstances.Add(instanceId))
                {
                    continue;
                }

                var normalizedInstance = instanceId.ToUpperInvariant();
                var interfaceGuids = ReadDeviceInterfaceGuids(normalizedInstance);
                if (interfaceGuids.Count == 0)
                {
                    continue;
                }

                if (!LooksLikeUvcDevice(devInfoSet, ref devInfo, interfaceGuids))
                {
                    continue;
                }

                var devicePath = ResolveAccessibleDevicePath(normalizedInstance, interfaceGuids, out var openedByAnotherProcess);
                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    continue;
                }

                IReadOnlyList<MediaCaptureVideoFormat> formats = [];
                if (!openedByAnotherProcess)
                {
                    if (includeFormats)
                    {
                        formats = TryReadFormatsFromWinUsbPath(devicePath);
                    }
                    else if (!TryVerifyHasUvcStreamingInterface(devicePath))
                    {
                        continue;
                    }
                }

                var displayName = WindowsWinUsbInterop.ReadDeviceRegistryString(
                                      devInfoSet,
                                      ref devInfo,
                                      WindowsWinUsbInterop.SPDRP_FRIENDLYNAME) ??
                                  WindowsWinUsbInterop.ReadDeviceRegistryString(
                                      devInfoSet,
                                      ref devInfo,
                                      WindowsWinUsbInterop.SPDRP_DEVICEDESC) ??
                                  $"WinUSB UVC Device {results.Count + 1}";

                var pairedAudio = WindowsWasapiAudioBridge.MatchPairedAudioDevice(
                    devicePath,
                    displayName,
                    audioDevices);
                WindowsWinUsbInterop.TryGetUsbTopology(normalizedInstance, out var usbHub, out var usbPort);

                results.Add(new WindowsWinUsbDeviceRecord(
                    normalizedInstance,
                    devicePath,
                    displayName,
                    pairedAudio,
                    formats,
                    usbHub,
                    usbPort));
            }
        }
        finally
        {
            _ = WindowsWinUsbInterop.SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        // Sort deterministically by USB Hub + physical port number so identical cameras with duplicate
        // serial numbers always enumerate in stable physical order across processes.
        results.Sort(static (a, b) =>
        {
            var hubCmp = StringComparer.OrdinalIgnoreCase.Compare(
                a.UsbHubInstanceId ?? string.Empty,
                b.UsbHubInstanceId ?? string.Empty);
            if (hubCmp != 0)
            {
                return hubCmp;
            }

            var portCmp = (a.UsbPortNumber ?? int.MaxValue).CompareTo(b.UsbPortNumber ?? int.MaxValue);
            if (portCmp != 0)
            {
                return portCmp;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.DeviceInstanceId, b.DeviceInstanceId);
        });

        return results;
    }

    internal static IReadOnlyList<UvcVideoStreamingInterface> ReadUvcStreamingInterfaces(IntPtr winUsbControlHandle)
    {
        // First read the 9-byte header to get wTotalLength, then read the full configuration descriptor.
        var header = new byte[9];
        if (!WindowsWinUsbInterop.WinUsb_GetDescriptor(
                winUsbControlHandle,
                WindowsWinUsbInterop.USB_CONFIGURATION_DESCRIPTOR_TYPE,
                0,
                0,
                header,
                (uint)header.Length,
                out var headerRead) ||
            headerRead < 4)
        {
            return [];
        }

        int totalLength = header[2] | (header[3] << 8);
        if (totalLength < 9 || totalLength > 65535)
        {
            return [];
        }

        var full = new byte[totalLength];
        if (!WindowsWinUsbInterop.WinUsb_GetDescriptor(
                winUsbControlHandle,
                WindowsWinUsbInterop.USB_CONFIGURATION_DESCRIPTOR_TYPE,
                0,
                0,
                full,
                (uint)full.Length,
                out var actualRead) ||
            actualRead < 9)
        {
            return [];
        }

        byte? controlInterfaceNumber = null;
        if (WindowsWinUsbInterop.WinUsb_QueryInterfaceSettings(winUsbControlHandle, 0, out var ifDesc))
        {
            controlInterfaceNumber = ifDesc.InterfaceNumber;
        }

        var filtered = UvcDescriptorParser.ParseConfigurationDescriptor(
            full.AsSpan(0, (int)actualRead),
            controlInterfaceNumber);
        return filtered.Count > 0
            ? filtered
            : UvcDescriptorParser.ParseConfigurationDescriptor(full.AsSpan(0, (int)actualRead));
    }

    private static bool LooksLikeUvcDevice(
        IntPtr devInfoSet,
        ref WindowsWinUsbInterop.SpDevInfoData devInfo,
        IReadOnlyList<Guid> interfaceGuids)
    {
        if (interfaceGuids.Contains(WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuid))
        {
            return true;
        }

        var compatIds = WindowsWinUsbInterop.ReadDeviceRegistryMultiString(
            devInfoSet,
            ref devInfo,
            WindowsWinUsbInterop.SPDRP_COMPATIBLEIDS);
        foreach (var id in compatIds)
        {
            if (id.Contains("Class_0e", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var devClass = WindowsWinUsbInterop.ReadDeviceRegistryString(
            devInfoSet,
            ref devInfo,
            WindowsWinUsbInterop.SPDRP_CLASS);
        return string.Equals(devClass, "Camera", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(devClass, "Image", StringComparison.OrdinalIgnoreCase);
    }

    private static List<Guid> ReadDeviceInterfaceGuids(string normalizedInstanceId)
    {
        var guids = new List<Guid>();
        var subKey = $@"SYSTEM\CurrentControlSet\Enum\{normalizedInstanceId}\Device Parameters";
        foreach (var raw in WindowsWinUsbInterop.TryReadRegistryMultiString(subKey, "DeviceInterfaceGUIDs"))
        {
            if (Guid.TryParse(raw, out var g) && !guids.Contains(g))
            {
                guids.Add(g);
            }
        }

        var single = WindowsWinUsbInterop.TryReadRegistryString(subKey, "DeviceInterfaceGUID");
        if (!string.IsNullOrWhiteSpace(single) && Guid.TryParse(single, out var sg) && !guids.Contains(sg))
        {
            guids.Add(sg);
        }

        return guids;
    }

    private static string? ResolveAccessibleDevicePath(
        string normalizedInstanceId,
        IReadOnlyList<Guid> interfaceGuids,
        out bool openedByAnotherProcess)
    {
        openedByAnotherProcess = false;

        // Prefer our own interface GUID first when present, then any other registered WinUSB interface GUID.
        var ordered = interfaceGuids
            .OrderByDescending(static g => g == WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuid ? 1 : 0);

        foreach (var guid in ordered)
        {
            var viaSetupApi = TryFindInterfacePathViaSetupApi(normalizedInstanceId, guid);
            if (!string.IsNullOrWhiteSpace(viaSetupApi))
            {
                return viaSetupApi;
            }

            var candidate = $@"\\?\{normalizedInstanceId.Replace('\\', '#')}#{{{guid:D}}}";
            using var probe = WindowsWinUsbInterop.CreateFileW(
                candidate,
                WindowsWinUsbInterop.GENERIC_READ | WindowsWinUsbInterop.GENERIC_WRITE,
                WindowsWinUsbInterop.FILE_SHARE_READ | WindowsWinUsbInterop.FILE_SHARE_WRITE,
                IntPtr.Zero,
                WindowsWinUsbInterop.OPEN_EXISTING,
                WindowsWinUsbInterop.FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);
            if (!probe.IsInvalid)
            {
                return candidate;
            }

            // winusb.sys allows only one open handle per interface at a time; ERROR_ACCESS_DENIED /
            // ERROR_SHARING_VIOLATION means the WinUSB interface IS live and currently opened by
            // another process/player. Keep it in the list so device indices never shift across processes.
            if (WindowsWinUsbInterop.IsHandleInUseError(Marshal.GetLastWin32Error()))
            {
                openedByAnotherProcess = true;
                return candidate;
            }
        }

        return null;
    }

    private static string? TryFindInterfacePathViaSetupApi(string normalizedInstanceId, Guid interfaceGuid)
    {
        var set = WindowsWinUsbInterop.SetupDiGetClassDevsW(
            in interfaceGuid,
            null,
            IntPtr.Zero,
            WindowsWinUsbInterop.DIGCF_PRESENT | WindowsWinUsbInterop.DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            for (uint i = 0; ; i++)
            {
                var ifaceData = new WindowsWinUsbInterop.SpDeviceInterfaceData
                {
                    Size = (uint)sizeof(WindowsWinUsbInterop.SpDeviceInterfaceData)
                };

                if (!WindowsWinUsbInterop.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, in interfaceGuid, i, ref ifaceData))
                {
                    break;
                }

                var devInfo = new WindowsWinUsbInterop.SpDevInfoData
                {
                    Size = (uint)sizeof(WindowsWinUsbInterop.SpDevInfoData)
                };
                _ = WindowsWinUsbInterop.SetupDiGetDeviceInterfaceDetailW(
                    set,
                    ref ifaceData,
                    IntPtr.Zero,
                    0,
                    out var requiredSize,
                    ref devInfo);
                if (requiredSize < 8)
                {
                    continue;
                }

                var detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    devInfo = new WindowsWinUsbInterop.SpDevInfoData
                    {
                        Size = (uint)sizeof(WindowsWinUsbInterop.SpDevInfoData)
                    };
                    if (!WindowsWinUsbInterop.SetupDiGetDeviceInterfaceDetailW(
                            set,
                            ref ifaceData,
                            detailBuf,
                            requiredSize,
                            out _,
                            ref devInfo))
                    {
                        continue;
                    }

                    var candidateInstance = WindowsWinUsbInterop.ReadDeviceInstanceId(set, ref devInfo);
                    if (string.Equals(candidateInstance, normalizedInstanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return Marshal.PtrToStringUni(detailBuf + 4);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }

            return null;
        }
        finally
        {
            _ = WindowsWinUsbInterop.SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool TryVerifyHasUvcStreamingInterface(string devicePath)
    {
        using var file = WindowsWinUsbInterop.CreateFileW(
            devicePath,
            WindowsWinUsbInterop.GENERIC_READ | WindowsWinUsbInterop.GENERIC_WRITE,
            WindowsWinUsbInterop.FILE_SHARE_READ | WindowsWinUsbInterop.FILE_SHARE_WRITE,
            IntPtr.Zero,
            WindowsWinUsbInterop.OPEN_EXISTING,
            WindowsWinUsbInterop.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);
        if (file.IsInvalid)
        {
            // Keep active UVC devices already opened by another process (winusb.sys is single-open)
            // so device indices remain stable across concurrent multi-process sessions.
            return WindowsWinUsbInterop.IsHandleInUseError(Marshal.GetLastWin32Error());
        }

        if (!WindowsWinUsbInterop.WinUsb_Initialize(file, out var ctrl) || ctrl == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var streams = ReadUvcStreamingInterfaces(ctrl);
            return streams.Count > 0 && streams.Any(static s => s.Frames.Count > 0 && s.AlternateSettings.Count > 0);
        }
        finally
        {
            _ = WindowsWinUsbInterop.WinUsb_Free(ctrl);
        }
    }

    private static IReadOnlyList<MediaCaptureVideoFormat> TryReadFormatsFromWinUsbPath(string devicePath)
    {
        using var file = WindowsWinUsbInterop.CreateFileW(
            devicePath,
            WindowsWinUsbInterop.GENERIC_READ | WindowsWinUsbInterop.GENERIC_WRITE,
            WindowsWinUsbInterop.FILE_SHARE_READ | WindowsWinUsbInterop.FILE_SHARE_WRITE,
            IntPtr.Zero,
            WindowsWinUsbInterop.OPEN_EXISTING,
            WindowsWinUsbInterop.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);
        if (file.IsInvalid)
        {
            return [];
        }

        if (!WindowsWinUsbInterop.WinUsb_Initialize(file, out var ctrl) || ctrl == IntPtr.Zero)
        {
            return [];
        }

        try
        {
            var streams = ReadUvcStreamingInterfaces(ctrl);
            return streams.Count > 0 ? streams[0].ToMediaCaptureVideoFormats() : [];
        }
        finally
        {
            _ = WindowsWinUsbInterop.WinUsb_Free(ctrl);
        }
    }
}
#endif
