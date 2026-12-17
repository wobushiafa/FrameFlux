# FrameFlux Avalonia demo

This cross-platform demo hosts the protocol-neutral `FrameFlux.Avalonia.MediaView`
control directly. On desktop, enter an RTSP/RTSPS or HLS (`.m3u8`) address, a
WHEP/WebRTC URL, or use **Open file** to select a local video. Choose
**Media (FFmpeg)** or **WebRTC** in **Player** for an HTTP URL whose type is
unclear. **Auto** recognizes
explicit WebRTC schemes and endpoints, and common media file extensions; it asks
for a player when neither applies. Android exposes the same backend choices;
WebRTC video uses FFmpeg software decoding and G.711 audio uses AudioTrack.
Android document-provider selections are copied to temporary local storage
before playback and continue to use the FFmpeg backend.

The UI is defined in `App.axaml` and `Views/MainView.axaml`, then reused by the
desktop and Android hosts.

```powershell
dotnet run --project examples/FrameFlux.Demo.Avalonia.Desktop
dotnet publish examples/FrameFlux.Demo.Avalonia.Desktop -c Release -p:EnableNativeAot=true -p:DesktopRuntimeIdentifier=win-x64
dotnet build examples/FrameFlux.Demo.Avalonia.Android -c Release
```

On Windows, the desktop host registers `FrameFlux.Avalonia.Windows` and exposes
`SoftwareBitmap`, `GpuComposition`, and `NativeSurface` rendering. D3D11VA
decoded textures are presented through D3D11 and DXGI without CPU readback.
On Linux, the host
registers `FrameFlux.Avalonia.Linux`, uses VAAPI when available, and renders
through an Avalonia OpenGL texture. Android uses the same public control API
while registering `FrameFlux.Avalonia.Android`; FFmpeg-demuxed H.264/HEVC is
decoded by MediaCodec and presented through a SurfaceTexture external OES
texture without CPU readback or a desktop graphics dependency.
