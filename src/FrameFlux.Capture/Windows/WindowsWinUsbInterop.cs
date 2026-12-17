#if !ANDROID
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FrameFlux.Capture;

internal static unsafe class WindowsWinUsbInterop
{
    /// <summary>
    /// FrameFlux-managed WinUSB device interface GUID written only by <see cref="WindowsWinUsbDeviceBinder"/>
    /// to identify devices bound through this library.
    /// </summary>
    internal static readonly Guid FrameFluxWinUsbInterfaceGuid = new("8c5d9f41-6b2e-4f8a-9c31-7a52d4e1f609");

    internal const string FrameFluxWinUsbInterfaceGuidBraced = "{8c5d9f41-6b2e-4f8a-9c31-7a52d4e1f609}";

    internal const uint GENERIC_READ = 0x80000000u;
    internal const uint GENERIC_WRITE = 0x40000000u;
    internal const uint FILE_SHARE_READ = 0x00000001u;
    internal const uint FILE_SHARE_WRITE = 0x00000002u;
    internal const uint OPEN_EXISTING = 3u;
    internal const uint FILE_FLAG_OVERLAPPED = 0x40000000u;

    internal const int ERROR_ACCESS_DENIED = 5;
    internal const int ERROR_NOT_ENOUGH_MEMORY = 8;
    internal const int ERROR_GEN_FAILURE = 31;
    internal const int ERROR_SHARING_VIOLATION = 32;
    internal const int ERROR_SEM_TIMEOUT = 121;
    internal const int ERROR_INSUFFICIENT_BUFFER = 122;
    internal const int ERROR_NO_MORE_ITEMS = 259;
    internal const int ERROR_OPERATION_ABORTED = 995;
    internal const int ERROR_IO_PENDING = 997;
    internal const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    internal const int ERROR_NOT_FOUND = 1168;
    internal const int ERROR_NO_SYSTEM_RESOURCES = 1450;

    internal const uint DIGCF_DEFAULT = 0x00000001u;
    internal const uint DIGCF_PRESENT = 0x00000002u;
    internal const uint DIGCF_ALLCLASSES = 0x00000004u;
    internal const uint DIGCF_DEVICEINTERFACE = 0x00000010u;

    internal const uint SPDRP_DEVICEDESC = 0x00000000u;
    internal const uint SPDRP_HARDWAREID = 0x00000001u;
    internal const uint SPDRP_COMPATIBLEIDS = 0x00000002u;
    internal const uint SPDRP_SERVICE = 0x00000004u;
    internal const uint SPDRP_CLASS = 0x00000007u;
    internal const uint SPDRP_FRIENDLYNAME = 0x0000000Cu;
    internal const uint SPDRP_ADDRESS = 0x0000001Cu;

    internal const int CM_DRP_ADDRESS = 0x0000001D;

    internal const uint DI_NOVCP = 0x00000008u;
    internal const uint DI_ENUMSINGLEINF = 0x00010000u;
    internal const uint DI_DONOTCALLCONFIGMG = 0x00020000u;
    internal const uint DI_QUIETINSTALL = 0x00800000u;
    internal const uint DI_FLAGSEX_ALLOWEXCLUDEDDRVS = 0x00000800u;
    internal const uint DIOD_INHERIT_CLASSDRVS = 0x00000002u;
    internal const uint SPDIT_CLASSDRIVER = 1u;
    internal const uint SPDIT_COMPATDRIVER = 2u;

    internal const byte USB_CONFIGURATION_DESCRIPTOR_TYPE = 0x02;

    internal const uint HKEY_LOCAL_MACHINE = 0x80000002u;
    internal const uint KEY_READ = 0x20019u;
    internal const uint KEY_WRITE = 0x20006u;
    internal const uint KEY_WOW64_64KEY = 0x0100u;
    internal const uint REG_SZ = 1u;
    internal const uint REG_MULTI_SZ = 7u;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WinUsbSetupPacket
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinUsbPipeInformationEx
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
        public uint MaximumBytesPerInterval;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct UsbInterfaceDescriptor
    {
        public byte Length;
        public byte DescriptorType;
        public byte InterfaceNumber;
        public byte AlternateSetting;
        public byte NumEndpoints;
        public byte InterfaceClass;
        public byte InterfaceSubClass;
        public byte InterfaceProtocol;
        public byte InterfaceIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UsbdIsoPacketDescriptor
    {
        public uint Offset;
        public uint Length;
        public uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpDevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpDeviceInterfaceData
    {
        public uint Size;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SpDevInstallParams
    {
        public uint Size;
        public uint Flags;
        public uint FlagsEx;
        public IntPtr HwndParent;
        public IntPtr InstallMsgHandler;
        public IntPtr InstallMsgHandlerContext;
        public IntPtr FileQueue;
        public IntPtr ClassInstallReserved;
        public uint Reserved;
        public fixed char DriverPath[260];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SpDrvInfoData
    {
        public uint Size;
        public uint DriverType;
        public IntPtr Reserved;
        public fixed char Description[256];
        public fixed char MfgName[256];
        public fixed char ProviderName[256];
        public uint DriverDateLow;
        public uint DriverDateHigh;
        public uint DriverVersionLow;
        public uint DriverVersionHigh;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_Initialize(
        SafeFileHandle deviceHandle,
        out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_GetAssociatedInterface(
        IntPtr interfaceHandle,
        byte associatedInterfaceIndex,
        out IntPtr associatedInterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_QueryInterfaceSettings(
        IntPtr interfaceHandle,
        byte alternateInterfaceNumber,
        out UsbInterfaceDescriptor usbAltInterfaceDescriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_GetDescriptor(
        IntPtr interfaceHandle,
        byte descriptorType,
        byte index,
        ushort languageId,
        byte[] buffer,
        uint bufferLength,
        out uint lengthTransferred);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_ControlTransfer(
        IntPtr interfaceHandle,
        WinUsbSetupPacket setupPacket,
        byte[] buffer,
        uint bufferLength,
        out uint lengthTransferred,
        IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_SetCurrentAlternateSetting(
        IntPtr interfaceHandle,
        byte settingNumber);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_QueryPipeEx(
        IntPtr interfaceHandle,
        byte alternateInterfaceNumber,
        byte pipeIndex,
        out WinUsbPipeInformationEx pipeInformationEx);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_GetCurrentFrameNumber(
        IntPtr interfaceHandle,
        out uint currentFrameNumber,
        out long timeStamp);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_RegisterIsochBuffer(
        IntPtr interfaceHandle,
        byte pipeId,
        IntPtr buffer,
        uint bufferLength,
        out IntPtr isochBufferHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_UnregisterIsochBuffer(IntPtr isochBufferHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_ReadIsochPipe(
        IntPtr bufferHandle,
        uint offset,
        uint length,
        ref uint frameNumber,
        uint numberOfPackets,
        UsbdIsoPacketDescriptor* isoPacketDescriptors,
        NativeOverlapped* overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_GetOverlappedResult(
        IntPtr interfaceHandle,
        NativeOverlapped* overlapped,
        out uint numberOfBytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);

    // SetupAPI
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SetupDiGetClassDevsW(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SetupDiGetClassDevsW(
        in Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    internal static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiOpenDeviceInfoW(
        IntPtr deviceInfoSet,
        string deviceInstanceId,
        IntPtr hwndParent,
        uint openFlags,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        char* deviceInstanceId,
        uint deviceInstanceIdSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        in Guid interfaceClassGuid,
        uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiGetDeviceInstallParamsW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        ref SpDevInstallParams deviceInstallParams);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiSetDeviceInstallParamsW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        ref SpDevInstallParams deviceInstallParams);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiSetDeviceInstallParamsW(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref SpDevInstallParams deviceInstallParams);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiBuildDriverInfoList(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint driverType);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiBuildDriverInfoList(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        uint driverType);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetupDiEnumDriverInfoW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint driverType,
        uint memberIndex,
        ref SpDrvInfoData driverInfoData);

    [DllImport("newdev.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DiInstallDevice(
        IntPtr hwndParent,
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        ref SpDrvInfoData driverInfoData,
        uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool needReboot);

    // Configuration Manager
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    internal static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    internal static extern int CM_Get_Parent(out uint parentDevInst, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    internal static extern int CM_Get_Device_IDW(uint devInst, char* buffer, uint bufferLen, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    internal static extern int CM_Get_DevNode_Registry_PropertyW(
        uint devInst,
        uint property,
        out uint regDataType,
        out uint buffer,
        ref uint length,
        uint flags);

    // Registry P/Invoke (works identically on net8.0 AOT and netstandard2.1 without external packages)
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegOpenKeyExW(
        UIntPtr hKey,
        string subKey,
        uint options,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegQueryValueExW(
        IntPtr hKey,
        string valueName,
        IntPtr reserved,
        out uint type,
        byte[]? data,
        ref uint dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegSetValueExW(
        IntPtr hKey,
        string valueName,
        uint reserved,
        uint type,
        byte[] data,
        uint dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    internal static extern int RegDeleteValueW(IntPtr hKey, string valueName);

    [DllImport("advapi32.dll")]
    internal static extern int RegCloseKey(IntPtr hKey);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsUserAnAdmin();

    internal static bool IsBandwidthOrResourceError(int win32Error) =>
        win32Error is ERROR_NO_SYSTEM_RESOURCES or ERROR_NOT_ENOUGH_MEMORY;

    internal static bool IsHandleInUseError(int win32Error) =>
        win32Error is ERROR_ACCESS_DENIED or ERROR_SHARING_VIOLATION;

    internal static bool IsDeviceDisconnectError(int win32Error) =>
        win32Error is ERROR_DEVICE_NOT_CONNECTED or ERROR_GEN_FAILURE or ERROR_NOT_FOUND or ERROR_OPERATION_ABORTED;

    internal static void TryGetUsbTopology(
        string? normalizedInstanceId,
        out string? parentHubInstanceId,
        out int? usbPortNumber)
    {
        parentHubInstanceId = null;
        usbPortNumber = null;

        if (string.IsNullOrWhiteSpace(normalizedInstanceId) ||
            !normalizedInstanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (CM_Locate_DevNodeW(out var node, normalizedInstanceId, 0) != 0)
        {
            return;
        }

        var isCompositeInterface = normalizedInstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase);
        uint usbDeviceNode = node;
        if (isCompositeInterface)
        {
            if (CM_Get_Parent(out usbDeviceNode, node, 0) != 0)
            {
                return;
            }
        }

        uint len = sizeof(uint);
        if (CM_Get_DevNode_Registry_PropertyW(
                usbDeviceNode,
                CM_DRP_ADDRESS,
                out _,
                out var portVal,
                ref len,
                0) == 0 &&
            portVal > 0 &&
            portVal <= 255)
        {
            usbPortNumber = unchecked((int)portVal);
        }

        if (CM_Get_Parent(out var hubNode, usbDeviceNode, 0) == 0)
        {
            char* buf = stackalloc char[512];
            if (CM_Get_Device_IDW(hubNode, buf, 512, 0) == 0)
            {
                parentHubInstanceId = new string(buf).ToUpperInvariant();
            }
        }
    }

    internal static string? ReadDeviceRegistryString(IntPtr deviceInfoSet, ref SpDevInfoData devInfo, uint property)
    {
        _ = SetupDiGetDeviceRegistryPropertyW(deviceInfoSet, ref devInfo, property, out _, null, 0, out var required);
        if (required < 2)
        {
            return null;
        }

        var buffer = new byte[required];
        if (!SetupDiGetDeviceRegistryPropertyW(deviceInfoSet, ref devInfo, property, out _, buffer, required, out _))
        {
            return null;
        }

        return Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    internal static string[] ReadDeviceRegistryMultiString(IntPtr deviceInfoSet, ref SpDevInfoData devInfo, uint property)
    {
        _ = SetupDiGetDeviceRegistryPropertyW(deviceInfoSet, ref devInfo, property, out _, null, 0, out var required);
        if (required < 2)
        {
            return [];
        }

        var buffer = new byte[required];
        if (!SetupDiGetDeviceRegistryPropertyW(deviceInfoSet, ref devInfo, property, out _, buffer, required, out _))
        {
            return [];
        }

        return ParseMultiSz(buffer);
    }

    internal static string? ReadDeviceInstanceId(IntPtr deviceInfoSet, ref SpDevInfoData devInfo)
    {
        char* buf = stackalloc char[512];
        return SetupDiGetDeviceInstanceIdW(deviceInfoSet, ref devInfo, buf, 512, out _)
            ? new string(buf)
            : null;
    }

    internal static string? TryReadRegistryString(string hklmSubKey, string valueName)
    {
        if (RegOpenKeyExW((UIntPtr)HKEY_LOCAL_MACHINE, hklmSubKey, 0, KEY_READ | KEY_WOW64_64KEY, out var hKey) != 0)
        {
            return null;
        }

        try
        {
            uint len = 0;
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, null, ref len) != 0 ||
                len < 2 ||
                type != REG_SZ)
            {
                return null;
            }

            var data = new byte[len];
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, data, ref len) != 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(data, 0, (int)len).TrimEnd('\0');
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    internal static string[] TryReadRegistryMultiString(string hklmSubKey, string valueName)
    {
        if (RegOpenKeyExW((UIntPtr)HKEY_LOCAL_MACHINE, hklmSubKey, 0, KEY_READ | KEY_WOW64_64KEY, out var hKey) != 0)
        {
            return [];
        }

        try
        {
            uint len = 0;
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, null, ref len) != 0 ||
                len < 2 ||
                (type != REG_MULTI_SZ && type != REG_SZ))
            {
                return [];
            }

            var data = new byte[len];
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, data, ref len) != 0)
            {
                return [];
            }

            return type == REG_SZ
                ? [Encoding.Unicode.GetString(data, 0, (int)len).TrimEnd('\0')]
                : ParseMultiSz(data, (int)len);
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    internal static void WriteRegistryMultiString(string hklmSubKey, string valueName, IReadOnlyList<string> values)
    {
        var openErr = RegOpenKeyExW((UIntPtr)HKEY_LOCAL_MACHINE, hklmSubKey, 0, KEY_WRITE | KEY_WOW64_64KEY, out var hKey);
        if (openErr != 0)
        {
            throw new UnauthorizedAccessException(
                $"Unable to open registry key 'HKLM\\{hklmSubKey}' for writing (Win32 error {openErr}).");
        }

        try
        {
            var sb = new StringBuilder();
            foreach (var v in values)
            {
                if (!string.IsNullOrEmpty(v))
                {
                    sb.Append(v);
                    sb.Append('\0');
                }
            }

            sb.Append('\0');
            var bytes = Encoding.Unicode.GetBytes(sb.ToString());
            var setErr = RegSetValueExW(hKey, valueName, 0, REG_MULTI_SZ, bytes, (uint)bytes.Length);
            if (setErr != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to write registry value '{valueName}' (Win32 error {setErr}).");
            }
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    internal static void DeleteRegistryValueIfPresent(string hklmSubKey, string valueName)
    {
        if (RegOpenKeyExW((UIntPtr)HKEY_LOCAL_MACHINE, hklmSubKey, 0, KEY_WRITE | KEY_WOW64_64KEY, out var hKey) != 0)
        {
            return;
        }

        try
        {
            _ = RegDeleteValueW(hKey, valueName);
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    private static string[] ParseMultiSz(byte[] buffer) =>
        ParseMultiSz(buffer, buffer.Length);

    private static string[] ParseMultiSz(byte[] buffer, int byteCount)
    {
        var count = Math.Min(buffer.Length, Math.Max(0, byteCount));
        var text = Encoding.Unicode.GetString(buffer, 0, count);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
#endif
