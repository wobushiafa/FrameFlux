using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FrameFlux.Capture;

/// <summary>
/// Describes a Windows USB Video Class (UVC) interface node and its current kernel driver binding.
/// </summary>
public sealed record WindowsUvcUsbDeviceInfo(
    string DeviceInstanceId,
    string DisplayName,
    string CurrentDriverService,
    bool IsManagedWinUsb,
    string? ParentHubInstanceId,
    int? UsbPortNumber)
{
    /// <summary>
    /// True when the USB device is currently physically connected (present in the PnP tree).
    /// </summary>
    public bool IsConnected { get; init; } = true;
}

/// <summary>
/// Explicit, opt-in Windows helper for inspecting UVC USB device driver bindings and (when running
/// elevated as Administrator) switching specific UVC camera interfaces between the inbox
/// <c>usbvideo.sys</c> driver and <c>winusb.sys</c>.
/// <para>
/// <see cref="CaptureMediaPlayer"/> never invokes this helper automatically. All driver operations
/// are serialized across processes via a named mutex, and <see cref="AcquireTemporaryBindingAsync"/>
/// uses OS-kernel-backed cross-process leases so closing one process never uninstalls WinUSB while
/// another process is still streaming or holding a lease on the same camera.
/// </para>
/// </summary>
public static class WindowsWinUsbDeviceBinder
{
    private const string GlobalDriverMutexName = @"Global\FrameFlux.WinUsbDeviceBinder.Lock";
    private const string LocalDriverMutexName = @"Local\FrameFlux.WinUsbDeviceBinder.Lock";

    public static IReadOnlyList<WindowsUvcUsbDeviceInfo> EnumerateUvcUsbDevices(bool includeDisconnected = false)
    {
#if !ANDROID
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        return EnumerateUvcUsbDevicesWindows(includeDisconnected);
#else
        return [];
#endif
    }

    public static Task<string> BindToWinUsbAsync(
        string deviceIdOrInstanceId,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotBlank(deviceIdOrInstanceId, nameof(deviceIdOrInstanceId));
#if !ANDROID
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WinUSB driver binding is only supported on Windows.");
        }

        return Task.Run(
            () => ExecuteWithDriverLock(() => BindToWinUsbCore(deviceIdOrInstanceId, cancellationToken), cancellationToken),
            cancellationToken);
#else
        throw new PlatformNotSupportedException("WinUSB driver binding is only supported on Windows.");
#endif
    }

    public static Task<bool> RestoreNativeDriverAsync(
        string deviceIdOrInstanceId,
        CancellationToken cancellationToken = default) =>
        RestoreNativeDriverAsync(deviceIdOrInstanceId, force: false, cancellationToken);

    public static Task<bool> RestoreNativeDriverAsync(
        string deviceIdOrInstanceId,
        bool force,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotBlank(deviceIdOrInstanceId, nameof(deviceIdOrInstanceId));
#if !ANDROID
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WinUSB driver restoration is only supported on Windows.");
        }

        return Task.Run(
            () => ExecuteWithDriverLock(
                () => RestoreNativeDriverCore(deviceIdOrInstanceId, force, skipIfInUse: false, cancellationToken),
                cancellationToken),
            cancellationToken);
#else
        throw new PlatformNotSupportedException("WinUSB driver restoration is only supported on Windows.");
#endif
    }

    public static Task<int> RestoreAllManagedDevicesAsync(CancellationToken cancellationToken = default) =>
        RestoreAllManagedDevicesAsync(force: false, cancellationToken);

    public static async Task<int> RestoreAllManagedDevicesAsync(
        bool force,
        CancellationToken cancellationToken = default)
    {
#if !ANDROID
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WinUSB driver restoration is only supported on Windows.");
        }

        EnsureAdministrator();
        var devices = EnumerateUvcUsbDevicesWindows(includeDisconnected: false);
        var managed = devices.Where(static d => d.IsManagedWinUsb || HasManagedInterfaceGuid(d.DeviceInstanceId)).ToList();
        var restoredCount = 0;
        List<Exception>? errors = null;

        foreach (var device in managed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var restored = await Task.Run(
                    () => ExecuteWithDriverLock(
                        () => RestoreNativeDriverCore(device.DeviceInstanceId, force, skipIfInUse: !force, cancellationToken),
                        cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (restored)
                {
                    restoredCount++;
                }
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException(
                $"Failed to restore {errors.Count} FrameFlux-managed WinUSB UVC device(s) to usbvideo.sys.",
                errors);
        }

        return restoredCount;
#else
        await Task.CompletedTask.ConfigureAwait(false);
        throw new PlatformNotSupportedException("WinUSB driver restoration is only supported on Windows.");
#endif
    }

    /// <summary>
    /// Binds one or more UVC camera interfaces to WinUSB for the lifetime of the returned scope
    /// using cross-process reference-counted leases. When disposed, each camera is restored back to
    /// <c>usbvideo.sys</c> only after all active leases and open WinUSB handles on that camera have closed.
    /// </summary>
    public static async Task<IAsyncDisposable> AcquireTemporaryBindingAsync(
        IEnumerable<string> deviceIdsOrInstanceIds,
        CancellationToken cancellationToken = default)
    {
        RuntimeCompat.NotNull(deviceIdsOrInstanceIds, nameof(deviceIdsOrInstanceIds));
#if !ANDROID
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WinUSB driver binding is only supported on Windows.");
        }

        EnsureAdministrator();
        var boundEntries = new List<(string InstanceId, IDisposable Lease)>();
        try
        {
            foreach (var rawId in deviceIdsOrInstanceIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RuntimeCompat.NotBlank(rawId, nameof(deviceIdsOrInstanceIds));
                var normalized = WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(rawId)
                    ?? throw new ArgumentException($"Invalid USB device identifier '{rawId}'.", nameof(deviceIdsOrInstanceIds));

                if (boundEntries.Any(e => e.InstanceId.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var lease = WindowsWinUsbBindingLeaseStore.Default.AcquireLease(normalized);
                try
                {
                    _ = await BindToWinUsbAsync(normalized, cancellationToken).ConfigureAwait(false);
                    boundEntries.Add((normalized, lease));
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            return new TemporaryWinUsbBindingScope(boundEntries);
        }
        catch
        {
            for (var i = boundEntries.Count - 1; i >= 0; i--)
            {
                var (instanceId, lease) = boundEntries[i];
                lease.Dispose();
                try
                {
                    _ = await Task.Run(
                        () => ExecuteWithDriverLock(
                            () => RestoreNativeDriverCore(instanceId, force: false, skipIfInUse: true, CancellationToken.None),
                            CancellationToken.None),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort rollback on partial binding failure.
                }
            }

            throw;
        }
#else
        await Task.CompletedTask.ConfigureAwait(false);
        throw new PlatformNotSupportedException("WinUSB driver binding is only supported on Windows.");
#endif
    }

#if !ANDROID
    private sealed class TemporaryWinUsbBindingScope : IAsyncDisposable
    {
        private readonly List<(string InstanceId, IDisposable Lease)> _entries;
        private int _disposed;

        internal TemporaryWinUsbBindingScope(List<(string InstanceId, IDisposable Lease)> entries)
        {
            _entries = entries;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            List<Exception>? errors = null;
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var (instanceId, lease) = _entries[i];
                // Always release our lease first so the active-lease check sees only other live holders.
                lease.Dispose();

                try
                {
                    _ = await Task.Run(
                        () => ExecuteWithDriverLock(
                            () => RestoreNativeDriverCore(instanceId, force: false, skipIfInUse: true, CancellationToken.None),
                            CancellationToken.None),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors ??= [];
                    errors.Add(ex);
                }
            }

            if (errors is not null)
            {
                throw new AggregateException(
                    "One or more temporary WinUSB UVC bindings failed to restore cleanly.",
                    errors);
            }
        }
    }

    private static T ExecuteWithDriverLock<T>(Func<T> action, CancellationToken cancellationToken)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, GlobalDriverMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            mutex = new Mutex(initiallyOwned: false, LocalDriverMutexName);
        }

        using (mutex)
        {
            var acquired = false;
            try
            {
                var waitHandles = new[] { mutex, cancellationToken.WaitHandle };
                try
                {
                    var signaled = WaitHandle.WaitAny(waitHandles);
                    if (signaled == 1)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    acquired = true;
                }
                catch (AbandonedMutexException)
                {
                    // Another process crashed while holding the mutex; we now safely own it.
                    acquired = true;
                }

                return action();
            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch
                    {
                        // Ignore release races on shutdown.
                    }
                }
            }
        }
    }

    private static unsafe IReadOnlyList<WindowsUvcUsbDeviceInfo> EnumerateUvcUsbDevicesWindows(bool includeDisconnected)
    {
        var results = new List<WindowsUvcUsbDeviceInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var flags = WindowsWinUsbInterop.DIGCF_ALLCLASSES;
        if (!includeDisconnected)
        {
            flags |= WindowsWinUsbInterop.DIGCF_PRESENT;
        }

        var devInfoSet = WindowsWinUsbInterop.SetupDiGetClassDevsW(
            IntPtr.Zero,
            "USB",
            IntPtr.Zero,
            flags);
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
                    WindowsWinUsbInterop.SPDRP_SERVICE) ?? string.Empty;

                // Never list the USB composite parent device (usbccgp); only individual UVC interfaces.
                if (string.Equals(service, "usbccgp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var instanceId = WindowsWinUsbInterop.ReadDeviceInstanceId(devInfoSet, ref devInfo);
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    continue;
                }

                var normalizedInstance = instanceId.ToUpperInvariant();
                if (!seen.Add(normalizedInstance))
                {
                    continue;
                }

                var hasManagedGuid = HasManagedInterfaceGuid(normalizedInstance);
                var isUvc = hasManagedGuid ||
                            string.Equals(service, "usbvideo", StringComparison.OrdinalIgnoreCase) ||
                            HasUvcCompatibleId(devInfoSet, ref devInfo);
                if (!isUvc)
                {
                    continue;
                }

                var isConnected = !includeDisconnected ||
                                  WindowsWinUsbInterop.CM_Locate_DevNodeW(out _, normalizedInstance, 0) == 0;

                var displayName = WindowsWinUsbInterop.ReadDeviceRegistryString(
                                      devInfoSet,
                                      ref devInfo,
                                      WindowsWinUsbInterop.SPDRP_FRIENDLYNAME) ??
                                  WindowsWinUsbInterop.ReadDeviceRegistryString(
                                      devInfoSet,
                                      ref devInfo,
                                      WindowsWinUsbInterop.SPDRP_DEVICEDESC) ??
                                  normalizedInstance;

                string? parentHub = null;
                int? usbPort = null;
                if (isConnected)
                {
                    WindowsWinUsbInterop.TryGetUsbTopology(normalizedInstance, out parentHub, out usbPort);
                }

                var isManagedWinUsb = hasManagedGuid &&
                                      string.Equals(service, "WINUSB", StringComparison.OrdinalIgnoreCase);

                results.Add(new WindowsUvcUsbDeviceInfo(
                    normalizedInstance,
                    displayName,
                    service,
                    isManagedWinUsb,
                    parentHub,
                    usbPort)
                {
                    IsConnected = isConnected
                });
            }
        }
        finally
        {
            _ = WindowsWinUsbInterop.SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        results.Sort(static (a, b) =>
        {
            var hubCmp = StringComparer.OrdinalIgnoreCase.Compare(
                a.ParentHubInstanceId ?? string.Empty,
                b.ParentHubInstanceId ?? string.Empty);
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

    private static string BindToWinUsbCore(string deviceIdOrInstanceId, CancellationToken cancellationToken)
    {
        EnsureAdministrator();

        var normalizedInstance = WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(deviceIdOrInstanceId)
            ?? throw new ArgumentException(
                $"Invalid USB device identifier '{deviceIdOrInstanceId}'.",
                nameof(deviceIdOrInstanceId));

        var devices = EnumerateUvcUsbDevicesWindows(includeDisconnected: false);
        var target = devices.FirstOrDefault(d =>
            d.DeviceInstanceId.Equals(normalizedInstance, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"USB Video Class device '{normalizedInstance}' was not found or is not a present UVC interface.");

        var deviceParamsKey = GetDeviceParametersSubKey(normalizedInstance);
        var currentService = ReadCurrentService(normalizedInstance);

        if (string.Equals(currentService, "WINUSB", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasManagedInterfaceGuid(normalizedInstance))
            {
                throw new InvalidOperationException(
                    $"Device '{target.DisplayName}' ({normalizedInstance}) is already bound to WinUSB by an external " +
                    "configuration. FrameFlux will not overwrite existing DeviceInterfaceGUIDs; you can stream it directly " +
                    "without rebinding.");
            }

            // Already bound with FrameFlux GUID (possibly already opened by another process).
            var expectedPath = BuildManagedWinUsbPath(normalizedInstance);
            if (IsWinUsbHandleCurrentlyOpen(normalizedInstance))
            {
                return expectedPath;
            }

            var existingPath = WaitForAccessibleWinUsbPath(normalizedInstance, TimeSpan.FromSeconds(2), cancellationToken);
            if (!string.IsNullOrWhiteSpace(existingPath))
            {
                return existingPath;
            }
        }

        var existingGuids = WindowsWinUsbInterop.TryReadRegistryMultiString(deviceParamsKey, "DeviceInterfaceGUIDs");
        var hadManagedGuid = ContainsManagedInterfaceGuid(existingGuids);
        if (!hadManagedGuid)
        {
            // Non-destructively append FrameFlux's interface GUID so any pre-existing OEM/Windows
            // DeviceInterfaceGUIDs entries are preserved and restored intact upon unbinding.
            WindowsWinUsbInterop.WriteRegistryMultiString(
                deviceParamsKey,
                "DeviceInterfaceGUIDs",
                MergeManagedInterfaceGuid(existingGuids));
        }

        try
        {
            InstallDriver(normalizedInstance, installWinUsb: true);

            var readyPath = WaitForAccessibleWinUsbPath(normalizedInstance, TimeSpan.FromSeconds(6), cancellationToken);
            if (string.IsNullOrWhiteSpace(readyPath))
            {
                throw new IOException(
                    $"WinUSB driver installed for '{target.DisplayName}' ({normalizedInstance}), but the device interface " +
                    "did not become ready within the timeout.");
            }

            return readyPath;
        }
        catch
        {
            if (!hadManagedGuid &&
                !string.Equals(ReadCurrentService(normalizedInstance), "WINUSB", StringComparison.OrdinalIgnoreCase))
            {
                RestoreDeviceInterfaceGuids(deviceParamsKey, existingGuids);
            }

            throw;
        }
    }

    private static bool RestoreNativeDriverCore(
        string deviceIdOrInstanceId,
        bool force,
        bool skipIfInUse,
        CancellationToken cancellationToken)
    {
        EnsureAdministrator();

        var normalizedInstance = WindowsWinUsbDeviceEnumerator.NormalizeDeviceInstanceId(deviceIdOrInstanceId)
            ?? throw new ArgumentException(
                $"Invalid USB device identifier '{deviceIdOrInstanceId}'.",
                nameof(deviceIdOrInstanceId));

        if (!HasManagedInterfaceGuid(normalizedInstance))
        {
            return false;
        }

        // If the device is currently unplugged (e.g. disconnected mid-stream), keep the marker GUID intact
        // when invoked from scope disposal so it can still be restored once reconnected.
        if (WindowsWinUsbInterop.CM_Locate_DevNodeW(out _, normalizedInstance, 0) != 0)
        {
            if (skipIfInUse)
            {
                return false;
            }

            throw new InvalidOperationException(
                $"USB Video Class device '{normalizedInstance}' is currently disconnected and cannot be restored until reconnected.");
        }

        if (!force)
        {
            var hasActiveLeases = WindowsWinUsbBindingLeaseStore.Default.HasActiveLeases(normalizedInstance);
            var handleOpen = IsWinUsbHandleCurrentlyOpen(normalizedInstance);
            if (hasActiveLeases || handleOpen)
            {
                if (skipIfInUse)
                {
                    return false;
                }

                throw new InvalidOperationException(
                    $"Refusing to restore native usbvideo.sys driver for '{normalizedInstance}' while another " +
                    "process still holds an active WinUSB lease or open camera stream. Close all active players " +
                    "first, or pass force=true.");
            }
        }

        var deviceParamsKey = GetDeviceParametersSubKey(normalizedInstance);
        var currentService = ReadCurrentService(normalizedInstance);

        if (!string.Equals(currentService, "usbvideo", StringComparison.OrdinalIgnoreCase))
        {
            Exception? lastError = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    InstallDriver(normalizedInstance, installWinUsb: false);
                    currentService = WaitForService(normalizedInstance, "usbvideo", TimeSpan.FromSeconds(3), cancellationToken);
                    if (string.Equals(currentService, "usbvideo", StringComparison.OrdinalIgnoreCase))
                    {
                        lastError = null;
                        break;
                    }

                    lastError = new IOException(
                        $"Expected driver service 'usbvideo' after restore, but found '{currentService}'.");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }

                if (attempt < 2)
                {
                    cancellationToken.WaitHandle.WaitOne(350 * (attempt + 1));
                }
            }

            if (lastError is not null)
            {
                throw new IOException(
                    $"Failed to restore native usbvideo.sys driver for '{normalizedInstance}': {lastError.Message}",
                    lastError);
            }
        }

        var currentGuids = WindowsWinUsbInterop.TryReadRegistryMultiString(deviceParamsKey, "DeviceInterfaceGUIDs");
        var remainingGuids = RemoveManagedInterfaceGuid(currentGuids);
        RestoreDeviceInterfaceGuids(deviceParamsKey, remainingGuids);
        return true;
    }

    private static unsafe void InstallDriver(string normalizedInstanceId, bool installWinUsb)
    {
        var devInfoSet = WindowsWinUsbInterop.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            ThrowLastWin32("SetupDiCreateDeviceInfoList");
        }

        try
        {
            var devInfo = new WindowsWinUsbInterop.SpDevInfoData
            {
                Size = (uint)sizeof(WindowsWinUsbInterop.SpDevInfoData)
            };

            if (!installWinUsb)
            {
                if (!WindowsWinUsbInterop.SetupDiOpenDeviceInfoW(devInfoSet, normalizedInstanceId, IntPtr.Zero, 0, ref devInfo))
                {
                    ThrowLastWin32("SetupDiOpenDeviceInfoW");
                }
            }

            var installParams = new WindowsWinUsbInterop.SpDevInstallParams
            {
                Size = (uint)sizeof(WindowsWinUsbInterop.SpDevInstallParams)
            };

            if (!installWinUsb &&
                !WindowsWinUsbInterop.SetupDiGetDeviceInstallParamsW(devInfoSet, ref devInfo, ref installParams))
            {
                ThrowLastWin32("SetupDiGetDeviceInstallParamsW");
            }

            installParams.Flags |= WindowsWinUsbInterop.DI_ENUMSINGLEINF | WindowsWinUsbInterop.DI_QUIETINSTALL;

            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var infPath = Path.Combine(windowsDir, "INF", installWinUsb ? "winusb.inf" : "usbvideo.inf");
            if (!File.Exists(infPath))
            {
                throw new FileNotFoundException($"Required Windows inbox driver INF was not found: '{infPath}'.", infPath);
            }

            var pathSpan = new Span<char>(installParams.DriverPath, 260);
            pathSpan.Clear();
            infPath.AsSpan().CopyTo(pathSpan);

            var driverInfo = new WindowsWinUsbInterop.SpDrvInfoData
            {
                Size = (uint)sizeof(WindowsWinUsbInterop.SpDrvInfoData)
            };

            if (installWinUsb)
            {
                installParams.FlagsEx |= WindowsWinUsbInterop.DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
                installParams.Flags |= WindowsWinUsbInterop.DI_DONOTCALLCONFIGMG;

                if (!WindowsWinUsbInterop.SetupDiSetDeviceInstallParamsW(devInfoSet, IntPtr.Zero, ref installParams))
                {
                    ThrowLastWin32("SetupDiSetDeviceInstallParamsW(global)");
                }

                if (!WindowsWinUsbInterop.SetupDiBuildDriverInfoList(
                        devInfoSet,
                        IntPtr.Zero,
                        WindowsWinUsbInterop.SPDIT_CLASSDRIVER))
                {
                    ThrowLastWin32("SetupDiBuildDriverInfoList(SPDIT_CLASSDRIVER)");
                }

                if (!WindowsWinUsbInterop.SetupDiOpenDeviceInfoW(
                        devInfoSet,
                        normalizedInstanceId,
                        IntPtr.Zero,
                        WindowsWinUsbInterop.DIOD_INHERIT_CLASSDRVS,
                        ref devInfo))
                {
                    ThrowLastWin32("SetupDiOpenDeviceInfoW(DIOD_INHERIT_CLASSDRVS)");
                }

                if (!WindowsWinUsbInterop.SetupDiEnumDriverInfoW(
                        devInfoSet,
                        ref devInfo,
                        WindowsWinUsbInterop.SPDIT_CLASSDRIVER,
                        0,
                        ref driverInfo))
                {
                    ThrowLastWin32("SetupDiEnumDriverInfoW(SPDIT_CLASSDRIVER)");
                }
            }
            else
            {
                if (!WindowsWinUsbInterop.SetupDiSetDeviceInstallParamsW(devInfoSet, ref devInfo, ref installParams))
                {
                    ThrowLastWin32("SetupDiSetDeviceInstallParamsW");
                }

                if (!WindowsWinUsbInterop.SetupDiBuildDriverInfoList(
                        devInfoSet,
                        ref devInfo,
                        WindowsWinUsbInterop.SPDIT_COMPATDRIVER))
                {
                    ThrowLastWin32("SetupDiBuildDriverInfoList(SPDIT_COMPATDRIVER)");
                }

                if (!WindowsWinUsbInterop.SetupDiEnumDriverInfoW(
                        devInfoSet,
                        ref devInfo,
                        WindowsWinUsbInterop.SPDIT_COMPATDRIVER,
                        0,
                        ref driverInfo))
                {
                    ThrowLastWin32("SetupDiEnumDriverInfoW(SPDIT_COMPATDRIVER)");
                }
            }

            if (!WindowsWinUsbInterop.DiInstallDevice(
                    IntPtr.Zero,
                    devInfoSet,
                    ref devInfo,
                    ref driverInfo,
                    0,
                    out var needReboot))
            {
                ThrowLastWin32("DiInstallDevice");
            }

            if (needReboot)
            {
                throw new InvalidOperationException(
                    $"Windows requested a system reboot to complete driver installation for '{normalizedInstanceId}'.");
            }
        }
        finally
        {
            _ = WindowsWinUsbInterop.SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    private static string? WaitForAccessibleWinUsbPath(
        string normalizedInstanceId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var expectedPath = BuildManagedWinUsbPath(normalizedInstanceId);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TryOpenAndInitializeWinUsb(expectedPath))
            {
                return expectedPath;
            }

            var discovered = WindowsWinUsbDeviceEnumerator.TryResolveDevice(
                normalizedInstanceId,
                deviceIndex: null,
                includeFormats: false);
            if (discovered is not null && TryOpenAndInitializeWinUsb(discovered.DevicePath))
            {
                return discovered.DevicePath;
            }

            if (RuntimeCompat.Elapsed(startTimestamp) >= timeout)
            {
                return null;
            }

            cancellationToken.WaitHandle.WaitOne(100);
        }
    }

    private static bool TryOpenAndInitializeWinUsb(string devicePath)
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
            return false;
        }

        if (!WindowsWinUsbInterop.WinUsb_Initialize(file, out var ctrl) || ctrl == IntPtr.Zero)
        {
            return false;
        }

        _ = WindowsWinUsbInterop.WinUsb_Free(ctrl);
        return true;
    }

    private static bool IsWinUsbHandleCurrentlyOpen(string normalizedInstanceId)
    {
        var path = BuildManagedWinUsbPath(normalizedInstanceId);
        using var file = WindowsWinUsbInterop.CreateFileW(
            path,
            WindowsWinUsbInterop.GENERIC_READ | WindowsWinUsbInterop.GENERIC_WRITE,
            WindowsWinUsbInterop.FILE_SHARE_READ | WindowsWinUsbInterop.FILE_SHARE_WRITE,
            IntPtr.Zero,
            WindowsWinUsbInterop.OPEN_EXISTING,
            WindowsWinUsbInterop.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);
        if (!file.IsInvalid)
        {
            return false;
        }

        return WindowsWinUsbInterop.IsHandleInUseError(Marshal.GetLastWin32Error());
    }

    private static string BuildManagedWinUsbPath(string normalizedInstanceId) =>
        $@"\\?\{normalizedInstanceId.Replace('\\', '#')}#{WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuidBraced}";

    private static string WaitForService(
        string normalizedInstanceId,
        string expectedService,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var current = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = ReadCurrentService(normalizedInstanceId);
            if (string.Equals(current, expectedService, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompat.Elapsed(startTimestamp) >= timeout)
            {
                return current;
            }

            cancellationToken.WaitHandle.WaitOne(100);
        }
    }

    private static unsafe bool HasUvcCompatibleId(
        IntPtr devInfoSet,
        ref WindowsWinUsbInterop.SpDevInfoData devInfo)
    {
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

        return false;
    }

    private static bool HasManagedInterfaceGuid(string normalizedInstanceId)
    {
        var guids = WindowsWinUsbInterop.TryReadRegistryMultiString(
            GetDeviceParametersSubKey(normalizedInstanceId),
            "DeviceInterfaceGUIDs");
        return ContainsManagedInterfaceGuid(guids);
    }

    internal static bool ContainsManagedInterfaceGuid(IReadOnlyList<string> guids)
    {
        for (var i = 0; i < guids.Count; i++)
        {
            if (string.Equals(
                    guids[i],
                    WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuidBraced,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<string> MergeManagedInterfaceGuid(IReadOnlyList<string> existing)
    {
        var merged = new List<string>(existing.Count + 1);
        for (var i = 0; i < existing.Count; i++)
        {
            var value = existing[i];
            if (!string.IsNullOrWhiteSpace(value) &&
                !merged.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                merged.Add(value);
            }
        }

        if (!ContainsManagedInterfaceGuid(merged))
        {
            merged.Add(WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuidBraced);
        }

        return merged;
    }

    internal static IReadOnlyList<string> RemoveManagedInterfaceGuid(IReadOnlyList<string> existing)
    {
        var remaining = new List<string>(existing.Count);
        for (var i = 0; i < existing.Count; i++)
        {
            var value = existing[i];
            if (!string.IsNullOrWhiteSpace(value) &&
                !string.Equals(
                    value,
                    WindowsWinUsbInterop.FrameFluxWinUsbInterfaceGuidBraced,
                    StringComparison.OrdinalIgnoreCase) &&
                !remaining.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                remaining.Add(value);
            }
        }

        return remaining;
    }

    private static void RestoreDeviceInterfaceGuids(string deviceParamsKey, IReadOnlyList<string> remainingGuids)
    {
        if (remainingGuids.Count == 0)
        {
            WindowsWinUsbInterop.DeleteRegistryValueIfPresent(deviceParamsKey, "DeviceInterfaceGUIDs");
        }
        else
        {
            WindowsWinUsbInterop.WriteRegistryMultiString(deviceParamsKey, "DeviceInterfaceGUIDs", remainingGuids);
        }
    }

    private static string ReadCurrentService(string normalizedInstanceId) =>
        WindowsWinUsbInterop.TryReadRegistryString($@"SYSTEM\CurrentControlSet\Enum\{normalizedInstanceId}", "Service") ??
        string.Empty;

    private static string GetDeviceParametersSubKey(string normalizedInstanceId) =>
        $@"SYSTEM\CurrentControlSet\Enum\{normalizedInstanceId}\Device Parameters";

    private static void EnsureAdministrator()
    {
        if (!WindowsWinUsbInterop.IsUserAnAdmin())
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to switch Windows USB drivers via WindowsWinUsbDeviceBinder.");
        }
    }

    private static void ThrowLastWin32(string operation)
    {
        var err = Marshal.GetLastWin32Error();
        throw new IOException(
            $"{operation} failed (Win32 error {err}: {new Win32Exception(err).Message}).");
    }
#endif
}
