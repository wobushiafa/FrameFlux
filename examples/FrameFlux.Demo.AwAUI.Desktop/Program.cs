using AwAUI.Desktop;
using FrameFlux.AwAUI;
using FrameFlux.Demo.AwAUI;

return AwAppBuilder.Create()
    .UseFrameFlux()
    .ConfigureHost((host, _) => DemoThemeAndFonts.Apply(host.Root))
    .UseDevToolsPanel()
    .Run<FrameFluxAwAuiApplication>(args);
