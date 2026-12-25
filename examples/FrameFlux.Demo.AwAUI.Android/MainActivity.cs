using Android.App;
using Android.Content.PM;
using AwAUI;
using AwAUI.Android;
using AwAUI.Platform;
using AwAUI.UI;
using FrameFlux.AwAUI;

namespace FrameFlux.Demo.AwAUI.Android;

[Activity(
    Label = "FrameFlux AwAUI Demo",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.KeyboardHidden
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.UiMode
        | ConfigChanges.FontScale)]
public sealed class MainActivity : AwAUIActivity
{
    protected override Node CreateMainView(AppHostContext context) =>
        new MainPage();

    protected override void Configure(AndroidAppBuilder builder) =>
        builder.UseFrameFlux();
}
