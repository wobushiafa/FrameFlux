using System.Runtime.InteropServices;

namespace FrameFlux.FFmpeg;

internal sealed class FFmpegHardwareApi
{
    internal FFmpegHardwareApi()
    {
        AvHardwareDeviceFindTypeByName = Load<HardwareDeviceFindTypeByNameDelegate>(
            "avutil",
            "av_hwdevice_find_type_by_name");
        AvHardwareDeviceContextCreate = Load<HardwareDeviceContextCreateDelegate>(
            "avutil",
            "av_hwdevice_ctx_create");
        AvHardwareFrameTransferData = Load<HardwareFrameTransferDataDelegate>(
            "avutil",
            "av_hwframe_transfer_data");
        AvHardwareFrameMap = Load<HardwareFrameMapDelegate>("avutil", "av_hwframe_map");
        AvGetPixelFormat = Load<GetPixelFormatDelegate>("avutil", "av_get_pix_fmt");
        AvBufferReference = Load<BufferReferenceDelegate>("avutil", "av_buffer_ref");
        AvBufferUnreference = Load<BufferUnreferenceDelegate>("avutil", "av_buffer_unref");
        AvCodecGetHardwareConfig = Load<CodecGetHardwareConfigDelegate>(
            "avcodec",
            "avcodec_get_hw_config");
        AvCodecGetHwFramesParameters = TryLoad<CodecGetHwFramesParametersDelegate>(
            "avcodec",
            "avcodec_get_hw_frames_parameters");
        AvHardwareFrameContextInit = TryLoad<HardwareFrameContextInitDelegate>(
            "avutil",
            "av_hwframe_ctx_init");
    }

    internal HardwareDeviceFindTypeByNameDelegate AvHardwareDeviceFindTypeByName { get; }
    internal HardwareDeviceContextCreateDelegate AvHardwareDeviceContextCreate { get; }
    internal HardwareFrameTransferDataDelegate AvHardwareFrameTransferData { get; }
    internal HardwareFrameMapDelegate AvHardwareFrameMap { get; }
    internal GetPixelFormatDelegate AvGetPixelFormat { get; }
    internal BufferReferenceDelegate AvBufferReference { get; }
    internal BufferUnreferenceDelegate AvBufferUnreference { get; }
    internal CodecGetHardwareConfigDelegate AvCodecGetHardwareConfig { get; }
    internal CodecGetHwFramesParametersDelegate? AvCodecGetHwFramesParameters { get; }
    internal HardwareFrameContextInitDelegate? AvHardwareFrameContextInit { get; }

    private static T Load<T>(string component, string exportName) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(
            FFmpegLibraryLoader.GetExport(component, exportName));

    private static T? TryLoad<T>(string component, string exportName) where T : Delegate
    {
        try
        {
            return Load<T>(component, exportName);
        }
        catch
        {
            return null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HardwareDeviceFindTypeByNameDelegate(IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HardwareDeviceContextCreateDelegate(
        ref IntPtr deviceContext,
        int type,
        IntPtr device,
        IntPtr options,
        int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HardwareFrameTransferDataDelegate(
        IntPtr destination,
        IntPtr source,
        int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HardwareFrameMapDelegate(IntPtr destination, IntPtr source, int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetPixelFormatDelegate(IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr BufferReferenceDelegate(IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void BufferUnreferenceDelegate(ref IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr CodecGetHardwareConfigDelegate(IntPtr codec, int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int CodecGetHwFramesParametersDelegate(
        IntPtr codecContext,
        IntPtr deviceReference,
        int hardwarePixelFormat,
        out IntPtr outFramesReference);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HardwareFrameContextInitDelegate(IntPtr framesReference);
}
