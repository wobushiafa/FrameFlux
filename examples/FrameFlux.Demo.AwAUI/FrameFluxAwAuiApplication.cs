using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace FrameFlux.Demo.AwAUI;

public sealed class FrameFluxAwAuiApplication : global::AwAUI.UI.Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = "FrameFlux · AwAUI Demo (F12 for DevTools)",
                    Size = new Size(1120, 740)
                })
                {
                    Content = new MainPage()
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = new MainPage();
                break;
        }
    }
}
