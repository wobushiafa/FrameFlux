# FrameFlux.Capture

面向 FrameFlux 的本地 USB 摄像头与音视频采集卡播放引擎（支持 Windows 与 Linux）。

## 核心特性

- **设备发现与 USB 拓扑**：通过 `MediaCaptureDevices.GetVideoDevices` 枚举本地视频采集设备，提供稳定硬件标识（Windows `SymbolicLink` / WinUSB 设备路径、Linux `/dev/v4l/by-id` / `/dev/v4l/by-path` / `/dev/videoN`）、支持的 `(Width, Height, FrameRate, PixelFormat)` 格式列表，以及 Windows USB 拓扑元数据（`UsbHubInstanceId`、`UsbPortNumber`），并按物理 Hub 与端口号稳定排序。
- **灵活寻址方式**：通过 `CaptureSource` 支持 `capture://video/<index>`、`capture://video/device?deviceId=...` 以及按物理端口定位的 `capture://video/device?usbPort=<N>[&usbHub=...]`。
- **自定义输出分辨率缩放**：命中原生格式时直接保持原生流；请求任意自定义 `width`/`height` 时，在 Windows 上优先通过 Media Foundation Video Processor MFT（XVP）或池化 CPU `ResizeBgra32`（盒式平均 / 双线性），在 Linux 上通过池化 CPU 缩放精确输出目标尺寸。
- **Windows 原生后端（默认）**：Media Foundation（`IMFSourceReader`），自动优选格式（`NV12 > H264 > HEVC > MJPEG > YUY2`），支持共享 D3D11 设备池与按 `HardwareMemoryProfile` 动态切片的 GPU 纹理直出（NV12 优先带 `ShaderResource | Decoder` 直通零 VEBOX 3D Shader，`GpuComposition` / `NativeSurface`）、CPU `Bgra32` 回退（`SoftwareBitmap`）与配对 WASAPI 音频采集；支持按需快照与录制期间按需启停的后台流录制。
- **Windows 可选用户态 WinUSB UVC 后端**：显式可选的 UVC 1.0/1.1/1.5 等时传输后端（`CaptureBackendPreference.WinUsbUvc`），供需要直接控制 USB UVC `AlternateSetting`、单微帧包大小或带宽上限的调用方使用。
- **Linux 原生后端**：Video4Linux2（`ioctl` + `mmap` + `poll`），自动优选格式（`NV12 > MJPEG > YUY2 > YUV420P > BGRA32`），运行时探测 `libturbojpeg.so.0` SIMD 解码 MJPEG，支持 NV12 设备通过 `VIDIOC_EXPBUF` 零拷贝导出 DMA-BUF（适配 `FrameFlux.Avalonia.Linux`）、CPU SIMD `Bgra32` 回退，以及按 `sysfs` USB 拓扑 / `VID:PID` 配对的 ALSA（`libasound.so.2`）音频采集。
- **同源共享、流元数据与可观测性**：支持多视图共享同一物理采集会话（`MediaSessionSharingMode.Shared`）、USB 热拔插指数退避重连（`MediaReconnectOptions`）、结构化 `MediaStreamInfo` 流信息与可选 `CapturePlayerOptions.LoggerFactory` 日志接入，并可配合 `FrameFlux.Abstractions` 中的 `RoutingMediaPlayerFactory` 与其他播放引擎统一路由（目标框架：`net8.0`、`netstandard2.1`）。

## `capture://` URI 参考

基础目标形式：

- `capture://video/0` — 打开 `MediaCaptureDevices.GetVideoDevices()` 中索引为 `0` 的设备。
- `capture://video/device?deviceId=<转义后的设备ID>` — 按符号链接、WinUSB 路径、PnP 实例 ID 或 Linux 设备路径打开指定设备。
- `capture://video/device?usbPort=<1..255>[&usbHub=<Hub实例ID>]` — 在 Windows 上按物理 USB Hub 端口号打开摄像头（适合同型号无唯一序列号的设备区分）。

支持的查询参数：

| 参数 | 取值 / 类型 | 说明 |
| --- | --- | --- |
| `width`、`height` | 正整数 | 目标输出宽高（设备无精确原生分辨率时自动缩放输出）。 |
| `fps` | 正数 | 期望采集帧率。 |
| `format` | `nv12`、`yuy2`、`mjpeg`、`h264`、`hevc`、`yuv420p`、`bgra32` | 期望原生像素格式。 |
| `audio` | `auto`、`none`、`default` | 音频配对模式（`auto` = 自动配对设备音频、`none` = 关闭、`default` = 系统默认输入）。 |
| `audioDeviceId` | 字符串 | 显式指定音频采集端点 ID。 |
| `backend` | `auto`、`native`、`winusb` | 采集后端偏好（`auto` 按设备当前驱动自动匹配、`native` 强制系统原生栈、`winusb` 强制 Windows 用户态 WinUSB UVC）。 |
| `alt` | `1..255` | 仅 Windows WinUSB UVC：显式指定 USB VideoStreaming `bAlternateSetting`。 |
| `maxPacketSize` | 正整数 | 仅 Windows WinUSB UVC：选择等时 `AlternateSetting` 时的单微帧/服务间隔字节数上限。 |
| `maxBandwidthMbps` / `bandwidth` | 正数 | 仅 Windows WinUSB UVC：选择等时 `AlternateSetting` 时的带宽上限（Mbps）。 |
| `allowAltFallback` | `true` / `false` | 仅 Windows WinUSB UVC：若 USB 主机控制器因带宽不足拒绝所选档位，是否自动尝试更低档位（默认 `false`）。 |
| `autoBindWinUsb` / `autoManageWinUsb` | `true` / `false` | 仅 Windows WinUSB UVC：打开时自动通过跨进程租约绑定 `winusb.sys`，最后一个租约与句柄关闭后恢复 `usbvideo.sys`。切换驱动需要管理员权限，默认 `false`。 |

## Windows 可选 WinUSB UVC 模式说明

Windows 默认始终走系统原生相机驱动（`usbvideo.sys` / Media Foundation）。用户态 WinUSB UVC 后端严格为显式可选能力，面向需要自主控制 UVC 等时传输带宽分配的高级场景：

- **默认遵循标准 UVC 协商**：未显式传入 `alt`、`maxPacketSize` 或 `maxBandwidthMbps` 时，严格按设备 `VS_PROBE` 返回的 `dwMaxPayloadTransferSize` 选档，不做隐式限流。
- **采集与解码渲染解耦**：USB 等时读取（`WinUsb_ReadIsochPipe`）与 UVC 组帧运行在独立 I/O 线程，通过非阻塞、零拷贝最新帧邮箱（drop-oldest）交给独立解码/缩放/GPU 上传线程（WIC 无 GDI+ 解码 MJPEG 并自动补齐 Annex K Huffman 表），避免渲染或业务回调阻塞 USB 等时传输。
- **驱动独占与管理职责**：
  - 设备绑定至 `winusb.sys` 期间，Media Foundation、DirectShow、OpenCV 与 Windows 相机无法同时访问该摄像头接口，且 `winusb.sys` 每接口仅允许单句柄打开。
  - 驱动切换能力收口在独立的 `WindowsWinUsbDeviceBinder`（`EnumerateUvcUsbDevices`、`BindToWinUsbAsync`、`RestoreNativeDriverAsync`、`RestoreAllManagedDevicesAsync`、`AcquireTemporaryBindingAsync`），预绑定后业务主进程可以普通权限运行。
  - `WindowsWinUsbDeviceBinder` 通过跨进程命名互斥锁串行化驱动切换，无损追加/移除 FrameFlux 专属 `DeviceInterfaceGUIDs`，并使用基于内核 `DeleteOnClose` 文件句柄的跨进程租约，防止一个进程退出时误卸载其他活跃进程正在使用的 WinUSB 驱动。

## 使用示例

标准采集（默认系统原生驱动）：

```csharp
using FrameFlux;
using FrameFlux.Capture;

var devices = MediaCaptureDevices.GetVideoDevices(includeFormats: true);
var source = CaptureSource.FromDevice(devices[0], width: 1280, height: 720, frameRate: 30);

await using var player = new CaptureMediaPlayer();
await player.OpenAsync(source);
await player.PlayAsync();
```

显式 Windows WinUSB UVC 模式（设备已预绑定，拉流进程无需管理员权限）：

```csharp
var source = MediaSource.Parse(
    "capture://video/device?usbPort=1&width=1280&height=720&format=mjpeg&backend=winusb&maxBandwidthMbps=100");

await using var player = new CaptureMediaPlayer();
await player.OpenAsync(source);
await player.PlayAsync();
```

显式提权驱动管理（独立工具或按需作用域）：

```csharp
var usbCams = WindowsWinUsbDeviceBinder.EnumerateUvcUsbDevices();
await using var scope = await WindowsWinUsbDeviceBinder.AcquireTemporaryBindingAsync(
    [usbCams[0].DeviceInstanceId]);

// 或在管理员权限进程中显式启用播放器自动管理驱动生命周期：
var options = new CapturePlayerOptions
{
    BackendPreference = CaptureBackendPreference.WinUsbUvc,
    MaximumBandwidthMbps = 100,
    AutoManageWinUsbDriver = true
};
```

完整文档请参阅 [docs/USER_GUIDE.md](../../docs/USER_GUIDE.md)。
