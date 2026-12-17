namespace FrameFlux.Capture;

/// <summary>
/// Discovers local video and audio capture devices on the host machine.
/// </summary>
public static class MediaCaptureDevices
{
    public static IReadOnlyList<MediaCaptureDeviceInfo> GetVideoDevices(bool includeFormats = false) =>
        CaptureDeviceDiscovery.GetVideoDevices(includeFormats);

    public static ValueTask<IReadOnlyList<MediaCaptureDeviceInfo>> GetVideoDevicesAsync(
        bool includeFormats = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<IReadOnlyList<MediaCaptureDeviceInfo>>(
            Task.Run(() => CaptureDeviceDiscovery.GetVideoDevices(includeFormats), cancellationToken));
    }

    public static IReadOnlyList<MediaCaptureVideoFormat> GetVideoFormats(string deviceId)
    {
        RuntimeCompat.NotBlank(deviceId, nameof(deviceId));
        return CaptureDeviceDiscovery.GetVideoFormats(deviceId);
    }

    public static IReadOnlyList<MediaCaptureAudioDeviceInfo> GetAudioDevices() =>
        CaptureDeviceDiscovery.GetAudioDevices();
}

internal static class CaptureDeviceDiscovery
{
#if !ANDROID
    internal readonly record struct WindowsDiscoveredVideoDevice(
        MediaCaptureDeviceInfo Device,
        bool IsWinUsb);

    internal static IReadOnlyList<WindowsDiscoveredVideoDevice> GetWindowsVideoDevices(bool includeFormats)
    {
        var mfDevices = WindowsMediaFoundationEnumerator.GetVideoDevices(includeFormats);
        var winUsbRecords = WindowsWinUsbDeviceEnumerator.EnumerateWinUsbUvcDevices(includeFormats);
        if (winUsbRecords.Count == 0)
        {
            return mfDevices.Select(static d => new WindowsDiscoveredVideoDevice(d, IsWinUsb: false)).ToList();
        }

        var seenInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var raw = new List<(string DeviceId, string DisplayName, IReadOnlyList<MediaCaptureVideoFormat> Formats, string? PairedAudioDeviceId, string? UsbHubInstanceId, int? UsbPortNumber, bool IsWinUsb)>(
            mfDevices.Count + winUsbRecords.Count);

        foreach (var mf in mfDevices)
        {
            var normalized = WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(mf.DeviceId);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                seenInstances.Add(normalized);
            }

            raw.Add((mf.DeviceId, mf.DisplayName, mf.Formats, mf.PairedAudioDeviceId, mf.UsbHubInstanceId, mf.UsbPortNumber, false));
        }

        foreach (var winUsb in winUsbRecords)
        {
            if (!seenInstances.Add(winUsb.DeviceInstanceId))
            {
                continue;
            }

            raw.Add((winUsb.DevicePath, winUsb.DisplayName, winUsb.Formats, winUsb.PairedAudioDeviceId, winUsb.UsbHubInstanceId, winUsb.UsbPortNumber, true));
        }

        raw.Sort(static (a, b) =>
        {
            var aHasTopo = a.UsbPortNumber.HasValue;
            var bHasTopo = b.UsbPortNumber.HasValue;
            if (aHasTopo != bHasTopo)
            {
                return aHasTopo ? -1 : 1;
            }

            if (aHasTopo)
            {
                var hubCmp = StringComparer.OrdinalIgnoreCase.Compare(
                    a.UsbHubInstanceId ?? string.Empty,
                    b.UsbHubInstanceId ?? string.Empty);
                if (hubCmp != 0)
                {
                    return hubCmp;
                }

                var portCmp = a.UsbPortNumber!.Value.CompareTo(b.UsbPortNumber!.Value);
                if (portCmp != 0)
                {
                    return portCmp;
                }
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.DeviceId, b.DeviceId);
        });

        var assigned = AssignUniqueDisplayNames(
            raw.Select(static r => (r.DeviceId, r.DisplayName, r.Formats, r.PairedAudioDeviceId, r.UsbHubInstanceId, r.UsbPortNumber)).ToList());

        var merged = new List<WindowsDiscoveredVideoDevice>(assigned.Count);
        for (var i = 0; i < assigned.Count; i++)
        {
            merged.Add(new WindowsDiscoveredVideoDevice(assigned[i], raw[i].IsWinUsb));
        }

        return merged;
    }
#endif

    internal static IReadOnlyList<MediaCaptureDeviceInfo> GetVideoDevices(bool includeFormats)
    {
#if !ANDROID
        if (OperatingSystem.IsWindows())
        {
            return GetWindowsVideoDevices(includeFormats).Select(static d => d.Device).ToList();
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxV4l2DeviceEnumerator.GetVideoDevices(includeFormats);
        }
#endif
        return [];
    }

    internal static IReadOnlyList<MediaCaptureVideoFormat> GetVideoFormats(string deviceId)
    {
#if !ANDROID
        if (OperatingSystem.IsWindows())
        {
            var winUsbMatch = WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                deviceId,
                deviceIndex: null,
                includeFormats: true);
            if (winUsbMatch is not null)
            {
                return winUsbMatch.Formats;
            }

            return WindowsMediaFoundationEnumerator.GetVideoFormats(deviceId);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxV4l2DeviceEnumerator.GetVideoFormats(deviceId);
        }
#endif
        return [];
    }

    internal static IReadOnlyList<MediaCaptureAudioDeviceInfo> GetAudioDevices()
    {
#if !ANDROID
        if (OperatingSystem.IsWindows())
        {
            return WindowsWasapiAudioBridge.GetAudioCaptureDevices();
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxAlsaAudioBridge.GetAudioCaptureDevices();
        }
#endif
        return [];
    }

    internal static IReadOnlyList<MediaCaptureDeviceInfo> AssignUniqueDisplayNames(
        IReadOnlyList<(string DeviceId, string DisplayName, IReadOnlyList<MediaCaptureVideoFormat> Formats, string? PairedAudioDeviceId)> rawDevices)
    {
        if (rawDevices.Count == 0)
        {
            return [];
        }

        var withTopology = new List<(string DeviceId, string DisplayName, IReadOnlyList<MediaCaptureVideoFormat> Formats, string? PairedAudioDeviceId, string? UsbHubInstanceId, int? UsbPortNumber)>(rawDevices.Count);
        for (var i = 0; i < rawDevices.Count; i++)
        {
            var d = rawDevices[i];
            withTopology.Add((d.DeviceId, d.DisplayName, d.Formats, d.PairedAudioDeviceId, null, null));
        }

        return AssignUniqueDisplayNames(withTopology);
    }

    internal static IReadOnlyList<MediaCaptureDeviceInfo> AssignUniqueDisplayNames(
        IReadOnlyList<(string DeviceId, string DisplayName, IReadOnlyList<MediaCaptureVideoFormat> Formats, string? PairedAudioDeviceId, string? UsbHubInstanceId, int? UsbPortNumber)> rawDevices)
    {
        if (rawDevices.Count == 0)
        {
            return [];
        }

        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in rawDevices)
        {
            nameCounts.TryGetValue(device.DisplayName, out var count);
            nameCounts[device.DisplayName] = count + 1;
        }

        var baseLabels = new string[rawDevices.Count];
        var baseLabelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rawDevices.Count; i++)
        {
            var device = rawDevices[i];
            var candidate = nameCounts[device.DisplayName] > 1 && device.UsbPortNumber is { } port
                ? $"{device.DisplayName} (Port {port})"
                : device.DisplayName;
            baseLabels[i] = candidate;
            baseLabelCounts.TryGetValue(candidate, out var c);
            baseLabelCounts[candidate] = c + 1;
        }

        var seenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MediaCaptureDeviceInfo>(rawDevices.Count);
        for (var i = 0; i < rawDevices.Count; i++)
        {
            var device = rawDevices[i];
            var candidate = baseLabels[i];
            seenCounts.TryGetValue(candidate, out var seen);
            seen++;
            seenCounts[candidate] = seen;

            string uniqueName;
            if (baseLabelCounts[candidate] > 1)
            {
                uniqueName = device.UsbPortNumber is { } port && nameCounts[device.DisplayName] > 1
                    ? $"{device.DisplayName} (Port {port} #{seen})"
                    : $"{candidate} (#{seen})";
            }
            else
            {
                uniqueName = candidate;
            }

            result.Add(new MediaCaptureDeviceInfo(
                device.DeviceId,
                device.DisplayName,
                uniqueName,
                device.Formats,
                device.PairedAudioDeviceId)
            {
                UsbHubInstanceId = device.UsbHubInstanceId,
                UsbPortNumber = device.UsbPortNumber
            });
        }

        return result;
    }
}
