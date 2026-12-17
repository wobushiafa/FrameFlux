# FrameFlux.Capture

Local USB camera and video/audio capture device backend for FrameFlux (Windows & Linux).

## Features

- **Device Discovery & USB Topology**: Enumerates local video capture devices (`MediaCaptureDevices.GetVideoDevices`) with stable hardware identifiers (Windows `SymbolicLink` / WinUSB device path, Linux `/dev/v4l/by-id` / `/dev/v4l/by-path` / `/dev/videoN`), supported `(Width, Height, FrameRate, PixelFormat)` formats, and Windows USB topology metadata (`UsbHubInstanceId`, `UsbPortNumber`) sorted deterministically by physical hub and port.
- **Flexible Addressing**: Supports `capture://video/<index>`, `capture://video/device?deviceId=...`, and `capture://video/device?usbPort=<N>[&usbHub=...]` URIs via `CaptureSource`.
- **Custom Output Scaling**: Preserves native stream formats when matched, and scales arbitrary requested `width`/`height` dimensions via Media Foundation Video Processor MFT (on Windows) or pooled CPU `Bgra32` resizing (box-average / bilinear fallback on Windows and Linux).
- **Windows Native Backend (Default)**: Media Foundation (`IMFSourceReader`) with automatic format selection (`NV12 > H264 > HEVC > MJPEG > YUY2`), D3D11 GPU texture output (`GpuComposition` / `NativeSurface`), CPU `Bgra32` fallback (`SoftwareBitmap`), and paired WASAPI audio loopback.
- **Windows Optional WinUSB UVC Backend**: Explicit opt-in user-mode UVC 1.0/1.1/1.5 isochronous streaming backend (`CaptureBackendPreference.WinUsbUvc`) for callers that need direct control over USB UVC `AlternateSetting`, isochronous packet size, or bandwidth ceiling.
- **Linux Native Backend**: Video4Linux2 (`ioctl` + `mmap` + `poll`) with automatic format selection (`NV12 > MJPEG > YUY2 > YUV420P > BGRA32`), runtime-probed `libturbojpeg.so.0` SIMD MJPEG decoding, `VIDIOC_EXPBUF` DMA-BUF zero-copy output for NV12 devices (compatible with `FrameFlux.Avalonia.Linux`), CPU SIMD `Bgra32` fallback, and paired ALSA (`libasound.so.2`) audio loopback matched via `sysfs` USB topology / `VID:PID`.
- **Session Sharing & Recovery**: Supports shared capture sessions (`MediaSessionSharingMode.Shared`) and USB hot-unplug/replug recovery (`MediaReconnectOptions`).

## Capture URI Reference

Base targets:

- `capture://video/0` — Opens the device at index `0` in `MediaCaptureDevices.GetVideoDevices()`.
- `capture://video/device?deviceId=<escaped-id>` — Opens a specific device by symbolic link, WinUSB path, PnP instance ID, or Linux device path.
- `capture://video/device?usbPort=<1..255>[&usbHub=<hub-instance-id>]` — Opens a Windows USB camera by physical hub port number (useful when identical devices lack distinct serial numbers).

Supported query parameters:

| Parameter | Values / Type | Description |
| --- | --- | --- |
| `width`, `height` | Positive integer | Desired output dimensions (scaled if the device does not natively expose the exact size). |
| `fps` | Positive number | Preferred capture frame rate. |
| `format` | `nv12`, `yuy2`, `mjpeg`, `h264`, `hevc`, `yuv420p`, `bgra32` | Preferred native capture pixel format. |
| `audio` | `auto`, `none`, `default` | Audio pairing mode (`auto` = paired device, `none` = disabled, `default` = system input). |
| `audioDeviceId` | String | Explicit audio capture endpoint identifier. |
| `backend` | `auto`, `native`, `winusb` | Capture backend preference (`auto` follows the device's bound driver; `native` forces OS stack; `winusb` forces Windows user-mode WinUSB UVC). |
| `alt` | `1..255` | Windows WinUSB UVC only: explicit USB VideoStreaming `bAlternateSetting`. |
| `maxPacketSize` | Positive integer | Windows WinUSB UVC only: upper bound in bytes per microframe / service interval when selecting an isochronous `AlternateSetting`. |
| `maxBandwidthMbps` / `bandwidth` | Positive number | Windows WinUSB UVC only: upper bound in Mbps when selecting an isochronous `AlternateSetting`. |
| `allowAltFallback` | `true` / `false` | Windows WinUSB UVC only: retry lower bandwidth tiers if the USB host controller rejects the selected tier (`false` by default). |
| `autoBindWinUsb` / `autoManageWinUsb` | `true` / `false` | Windows WinUSB UVC only: automatically bind the target camera to `winusb.sys` via a cross-process lease on open and restore `usbvideo.sys` when the last lease and handle close. Requires Administrator privileges; `false` by default. |

## Windows Optional WinUSB UVC Mode

By default, Windows capture uses the native OS camera stack (`usbvideo.sys` / Media Foundation). The user-mode WinUSB UVC backend is strictly opt-in and designed for advanced callers who explicitly choose to control UVC isochronous bandwidth allocation:

- **Standard Negotiation by Default**: When `CaptureBackendPreference.WinUsbUvc` is selected without explicit `alt`, `maxPacketSize`, or `maxBandwidthMbps` overrides, the backend follows the device's standard UVC `VS_PROBE` `dwMaxPayloadTransferSize`.
- **Decoupled Pipeline**: USB isochronous reads (`WinUsb_ReadIsochPipe`) and UVC frame assembly run on a dedicated I/O thread that hands completed frames through a non-blocking, zero-copy latest-frame mailbox (drop-oldest) to an independent decode/resize/GPU-upload thread using WIC (for MJPEG, with automatic Annex K Huffman table injection) and FrameFlux's D3D11/CPU pipeline.
- **Driver Exclusivity & Responsibilities**:
  - While a camera interface is bound to `winusb.sys`, Windows applications using Media Foundation, DirectShow, OpenCV, or the built-in Camera app cannot access that interface simultaneously.
  - `winusb.sys` allows only one active handle per interface at a time.
  - Driver switching is decoupled into `WindowsWinUsbDeviceBinder` (`EnumerateUvcUsbDevices`, `BindToWinUsbAsync`, `RestoreNativeDriverAsync`, `RestoreAllManagedDevicesAsync`, `AcquireTemporaryBindingAsync`) so normal applications can run without Administrator privileges once a device is bound (via an elevated helper, custom INF, or Zadig).
  - `WindowsWinUsbDeviceBinder` serializes driver changes across processes via a named mutex, non-destructively appends/removes only FrameFlux's interface GUID in `DeviceInterfaceGUIDs`, and uses OS-kernel-backed `DeleteOnClose` cross-process leases so closing one process will not uninstall WinUSB while another process still holds a lease or active stream on the same device.

### Usage Examples

Standard capture (native OS driver):

```csharp
using FrameFlux;
using FrameFlux.Capture;

var devices = MediaCaptureDevices.GetVideoDevices(includeFormats: true);
var source = CaptureSource.FromDevice(devices[0], width: 1280, height: 720, frameRate: 30);

await using var player = new CaptureMediaPlayer();
await player.OpenAsync(source);
await player.PlayAsync();
```

Explicit Windows WinUSB UVC mode with pre-bound device (no elevation needed in the playback process):

```csharp
var source = MediaSource.Parse(
    "capture://video/device?usbPort=1&width=1280&height=720&format=mjpeg&backend=winusb&maxBandwidthMbps=100");

await using var player = new CaptureMediaPlayer();
await player.OpenAsync(source);
await player.PlayAsync();
```

Explicit elevated driver lifecycle management (separate helper or opt-in scope):

```csharp
var usbCams = WindowsWinUsbDeviceBinder.EnumerateUvcUsbDevices();
await using var scope = await WindowsWinUsbDeviceBinder.AcquireTemporaryBindingAsync(
    [usbCams[0].DeviceInstanceId]);

// Or enable per-player opt-in management inside an elevated process:
var options = new CapturePlayerOptions
{
    BackendPreference = CaptureBackendPreference.WinUsbUvc,
    MaximumBandwidthMbps = 100,
    AutoManageWinUsbDriver = true
};
```
