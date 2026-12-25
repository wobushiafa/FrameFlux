using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace FrameFlux.Demo.AwAUI;

/// <summary>
/// Configures the Demo's dark Fluent theme variant and registers fallback CJK fonts
/// on minimal Linux/WSL environments that ship without CJK system fonts.
/// </summary>
public static class DemoThemeAndFonts
{
    private const int SampleCjkCodePoint = '中';

    private static readonly (string Regular, string? Bold)[] LinuxCjkFontCandidates =
    [
        ("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", "/usr/share/fonts/opentype/noto/NotoSansCJK-Bold.ttc"),
        ("/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc", "/usr/share/fonts/noto-cjk/NotoSansCJK-Bold.ttc"),
        ("/usr/share/fonts/truetype/wqy/wqy-microhei.ttc", null),
        ("/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc", null),
        ("/mnt/c/Windows/Fonts/msyh.ttc", "/mnt/c/Windows/Fonts/msyhbd.ttc"),
        ("/mnt/c/Windows/Fonts/simhei.ttf", null),
        ("/mnt/c/Windows/Fonts/simsun.ttc", null)
    ];

    public static void Apply(UIRoot? root)
    {
        if (root is null)
        {
            return;
        }

        FluentTheme.SetVariant(root, FluentThemeVariant.Dark);
        if (root.TextEngine is { } textEngine)
        {
            EnsureLinuxCjkFallbackFonts(textEngine);
        }
    }

    private static void EnsureLinuxCjkFallbackFonts(TextEngine textEngine)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var query = new FontQuery(["sans-serif"], FontWeight.Normal, FontStyle.Normal, FontStretch.Normal);
        var existing = textEngine.Fonts.Fallback(SampleCjkCodePoint, in query, "zh-CN");
        if (existing is not null && existing.TryGetGlyph(SampleCjkCodePoint, out _))
        {
            return;
        }

        var registeredAny = false;
        foreach (var (regularPath, boldPath) in LinuxCjkFontCandidates)
        {
            if (!TryRegisterFont(textEngine.Fonts, regularPath))
            {
                continue;
            }

            registeredAny = true;
            if (!string.IsNullOrEmpty(boldPath))
            {
                TryRegisterFont(textEngine.Fonts, boldPath);
            }

            break;
        }

        if (registeredAny)
        {
            textEngine.ClearCaches();
        }
    }

    private static bool TryRegisterFont(FontManager fonts, string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var registration = fonts.Register(FontSource.FromFile(path));
            return registration.Faces.Count > 0;
        }
        catch
        {
            return false;
        }
    }
}
