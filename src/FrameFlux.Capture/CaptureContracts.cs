using Microsoft.Extensions.Logging;

namespace FrameFlux.Capture;

/// <summary>
/// Native video pixel or compressed stream formats reported by capture devices.
/// </summary>
public enum MediaCapturePixelFormat
{
    Unknown = 0,
    Nv12 = 1,
    Yuy2 = 2,
    Mjpeg = 3,
    H264 = 4,
    Hevc = 5,
    Yuv420P = 6,
    Bgra32 = 7
}

/// <summary>
/// Represents a supported video capture stream format.
/// </summary>
public sealed record MediaCaptureVideoFormat(
    int Width,
    int Height,
    double FrameRate,
    MediaCapturePixelFormat PixelFormat);

/// <summary>
/// Describes a local video capture device (such as a USB UVC webcam or HDMI capture card).
/// </summary>
public sealed record MediaCaptureDeviceInfo(
    string DeviceId,
    string DisplayName,
    string UniqueDisplayName,
    IReadOnlyList<MediaCaptureVideoFormat> Formats,
    string? PairedAudioDeviceId = null)
{
    /// <summary>
    /// Optional parent USB Hub PnP instance ID (e.g. <c>USB\VID_1234&amp;PID_5678\5&amp;...</c>) on platforms
    /// that expose USB topology, allowing callers to group cameras sharing the same hub.
    /// </summary>
    public string? UsbHubInstanceId { get; init; }

    /// <summary>
    /// Optional physical USB port number on <see cref="UsbHubInstanceId"/> (1-based) to disambiguate
    /// identical cameras that share the same model name or duplicate serial numbers.
    /// </summary>
    public int? UsbPortNumber { get; init; }
}

/// <summary>
/// Describes a local audio capture endpoint.
/// </summary>
public sealed record MediaCaptureAudioDeviceInfo(
    string DeviceId,
    string DisplayName);

/// <summary>
/// Controls which underlying capture backend is selected for a local device.
/// </summary>
public enum CaptureBackendPreference
{
    /// <summary>
    /// Automatically selects the backend matching the device's currently bound driver
    /// (native OS driver by default, or user-mode WinUSB UVC when the device is bound to WinUSB).
    /// </summary>
    Automatic = 0,

    /// <summary>
    /// Forces the platform native capture stack (Windows Media Foundation or Linux V4L2).
    /// </summary>
    Native = 1,

    /// <summary>
    /// Forces the explicit user-mode WinUSB UVC backend on Windows for custom bandwidth/AltSetting control.
    /// </summary>
    WinUsbUvc = 2
}

/// <summary>
/// Controls how audio capture is selected for a video capture session.
/// </summary>
public enum CaptureAudioMode
{
    AutoPaired = 0,
    Disabled = 1,
    SpecificDevice = 2,
    DefaultSystemInput = 3
}

/// <summary>
/// Configuration options for <see cref="CaptureMediaPlayer"/> and <see cref="CaptureMediaPlayerFactory"/>.
/// </summary>
public sealed record CapturePlayerOptions
{
    public int? PreferredWidth { get; init; }

    public int? PreferredHeight { get; init; }

    public double? PreferredFrameRate { get; init; }

    public MediaCapturePixelFormat? PreferredPixelFormat { get; init; }

    public CaptureBackendPreference BackendPreference { get; init; } = CaptureBackendPreference.Automatic;

    /// <summary>
    /// Optional explicit USB UVC VideoStreaming <c>bAlternateSetting</c> when using the WinUSB UVC backend.
    /// </summary>
    public int? PreferredAlternateSetting { get; init; }

    /// <summary>
    /// Optional explicit upper bound (in bytes per microframe / interval) for selecting a UVC isochronous
    /// <c>AlternateSetting</c> when using the WinUSB UVC backend.
    /// </summary>
    public int? MaximumIsochronousPacketSize { get; init; }

    /// <summary>
    /// Optional explicit upper bound (in Mbps) for selecting a UVC isochronous <c>AlternateSetting</c>
    /// when using the WinUSB UVC backend.
    /// </summary>
    public double? MaximumBandwidthMbps { get; init; }

    /// <summary>
    /// When true and using the WinUSB UVC backend, automatically retries lower <c>AlternateSetting</c>
    /// bandwidth tiers if the USB host controller rejects the selected tier with insufficient bandwidth.
    /// Defaults to false so callers retain full explicit control.
    /// </summary>
    public bool AllowAlternateSettingFallback { get; init; }

    /// <summary>
    /// When true on Windows, automatically binds the target UVC camera interface to <c>winusb.sys</c>
    /// via <see cref="WindowsWinUsbDeviceBinder.AcquireTemporaryBindingAsync"/> on open and restores
    /// <c>usbvideo.sys</c> once the last cross-process lease and open camera handle close.
    /// Requires Administrator privileges when switching drivers. Defaults to false.
    /// </summary>
    public bool AutoManageWinUsbDriver { get; init; }

    public int MaxPoolBufferCount { get; init; } = 8;

    public long MaxPoolRetainedBytes { get; init; } = 64L * 1024 * 1024;

    public bool EnableHardwareVideoOutput { get; init; } = true;

    /// <summary>
    /// Optional logger factory for capture session diagnostics and subscriber error logging.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    public void Validate()
    {
        if (PreferredWidth is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreferredWidth),
                PreferredWidth,
                "Preferred width must be greater than zero.");
        }

        if (PreferredHeight is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreferredHeight),
                PreferredHeight,
                "Preferred height must be greater than zero.");
        }

        if (PreferredFrameRate is { } fps &&
            (fps <= 0 || double.IsNaN(fps) || double.IsInfinity(fps)))
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreferredFrameRate),
                fps,
                "Preferred frame rate must be finite and greater than zero.");
        }

        if (PreferredPixelFormat is { } format && !RuntimeCompat.IsDefined(format))
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreferredPixelFormat),
                format,
                "Unsupported capture pixel format.");
        }

        if (!RuntimeCompat.IsDefined(BackendPreference))
        {
            throw new ArgumentOutOfRangeException(
                nameof(BackendPreference),
                BackendPreference,
                "Unsupported capture backend preference.");
        }

        if (PreferredAlternateSetting is <= 0 or > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreferredAlternateSetting),
                PreferredAlternateSetting,
                "Preferred alternate setting must be between 1 and 255.");
        }

        if (MaximumIsochronousPacketSize is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumIsochronousPacketSize),
                MaximumIsochronousPacketSize,
                "Maximum isochronous packet size must be greater than zero.");
        }

        if (MaximumBandwidthMbps is { } bw &&
            (bw <= 0 || double.IsNaN(bw) || double.IsInfinity(bw)))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaximumBandwidthMbps),
                bw,
                "Maximum bandwidth must be finite and greater than zero.");
        }

        RuntimeCompat.AtLeast(MaxPoolBufferCount, 1, nameof(MaxPoolBufferCount));
        RuntimeCompat.AtLeast(MaxPoolRetainedBytes, 1024, nameof(MaxPoolRetainedBytes));
    }
}
