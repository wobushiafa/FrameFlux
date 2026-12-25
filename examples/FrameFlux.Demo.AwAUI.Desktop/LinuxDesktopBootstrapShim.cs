using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FrameFlux.Demo.AwAUI.Desktop;

/// <summary>
/// Replaces AwAUI.Desktop.Linux's injected bootstrap so older Linux environments
/// (glibc &lt; 2.34, where <c>dlopen</c> lives in <c>libdl.so.2</c> instead of <c>libc.so.6</c>)
/// fall back to X11 instead of crashing during Wayland availability probing.
/// </summary>
internal static class LinuxDesktopBootstrapShim
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (OperatingSystem.IsLinux())
        {
            ConfigureLegacyGlibcBackendFallback();
        }

        global::AwAUI.Desktop.Linux.LinuxDesktopBackend.Register();
    }
#pragma warning restore CA2255

    private static void ConfigureLegacyGlibcBackendFallback()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWAUI_LINUX_BACKEND")))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return;
        }

        if (NativeLibrary.TryLoad("libc.so.6", out var libc))
        {
            try
            {
                if (!NativeLibrary.TryGetExport(libc, "dlopen", out _))
                {
                    Environment.SetEnvironmentVariable("AWAUI_LINUX_BACKEND", "x11");
                }
            }
            finally
            {
                NativeLibrary.Free(libc);
            }
        }
    }
}
