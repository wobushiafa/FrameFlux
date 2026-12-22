using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FrameFlux.Avalonia;
using Xunit;
using AvaloniaApplication = Avalonia.Application;
using AvaloniaBorder = Avalonia.Controls.Border;
using AvaloniaGrid = Avalonia.Controls.Grid;
using AvaloniaMediaView = FrameFlux.Avalonia.MediaView;
using AvaloniaWindow = Avalonia.Controls.Window;
using WpfBorder = System.Windows.Controls.Border;
using WpfButton = System.Windows.Controls.Button;
using WpfGrid = System.Windows.Controls.Grid;
using WpfMediaView = FrameFlux.Wpf.MediaView;
using WpfWindow = System.Windows.Window;

namespace FrameFlux.Presentation.Api.Tests;

[CollectionDefinition("LiveWindowPresentationTests", DisableParallelization = true)]
public sealed class LiveWindowPresentationCollection;

[Collection("LiveWindowPresentationTests")]
public sealed class NativeOverlayAndFallbackTests
{
    private const int GwlExStyle = -20;
    private const uint WmNcHitTest = 0x0084;
    private const int HtClient = 1;
    private const int HtTransparent = -1;
    private const long WsExToolWindow = 0x00000080L;

    [Fact]
    public void Wpf_NativeSurface_WithOverlay_HostsTransparentWindow_TracksBounds_HitTests_AndRestoresChildren()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RunOnWpfStaThread(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var osdBadge = new WpfBorder
            {
                Width = 80,
                Height = 30,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = System.Windows.VerticalAlignment.Top,
                Background = System.Windows.Media.Brushes.Black,
                IsHitTestVisible = false
            };
            var interactiveButton = new WpfButton
            {
                Width = 100,
                Height = 40,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
                Content = "Play"
            };

            var mediaView = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface
            };
            mediaView.Children.Add(osdBadge);
            mediaView.Children.Add(interactiveButton);

            var hostContainer = new WpfGrid { Margin = new System.Windows.Thickness(40) };
            hostContainer.Children.Add(mediaView);

            var owner = new WpfWindow
            {
                Width = 640,
                Height = 480,
                Left = 120,
                Top = 120,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Content = hostContainer
            };

            try
            {
                owner.Show();
                PumpWpfDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();

                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Equal(MediaVideoPresentationMode.NativeSurface, mediaView.EffectivePresentationMode);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);

                var overlayWindow = owner.OwnedWindows[0];
                Assert.True(overlayWindow.AllowsTransparency);
                Assert.True(overlayWindow.IsVisible);
                Assert.False(overlayWindow.ShowInTaskbar);

                var overlayHwnd = new WindowInteropHelper(overlayWindow).Handle;
                Assert.NotEqual(IntPtr.Zero, overlayHwnd);
                var exStyle = GetWindowLongPtr(overlayHwnd, GwlExStyle).ToInt64();
                Assert.NotEqual(0L, exStyle & WsExToolWindow);

                var viewTopLeft = mediaView.PointToScreen(new System.Windows.Point(0, 0));
                var viewBottomRight = mediaView.PointToScreen(
                    new System.Windows.Point(mediaView.ActualWidth, mediaView.ActualHeight));
                Assert.True(GetWindowRect(overlayHwnd, out var overlayRect));
                Assert.InRange(Math.Abs(overlayRect.Left - viewTopLeft.X), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Top - viewTopLeft.Y), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Right - viewBottomRight.X), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Bottom - viewBottomRight.Y), 0, 3);

                // Empty center region must be click-through (HTTRANSPARENT).
                var centerHit = SendHitTest(
                    overlayHwnd,
                    (overlayRect.Left + overlayRect.Right) / 2,
                    (overlayRect.Top + overlayRect.Bottom) / 2);
                Assert.Equal(HtTransparent, centerHit);

                // Non-hit-testable OSD badge must also be click-through (HTTRANSPARENT).
                var osdHit = SendHitTest(
                    overlayHwnd,
                    overlayRect.Right - 20,
                    overlayRect.Top + 15);
                Assert.Equal(HtTransparent, osdHit);

                // Interactive button must remain clickable (HTCLIENT).
                var buttonHit = SendHitTest(
                    overlayHwnd,
                    overlayRect.Left + 30,
                    overlayRect.Bottom - 20);
                Assert.Equal(HtClient, buttonHit);

                // Moving owner window must move the overlay window in lockstep.
                var initialOverlayLeft = overlayRect.Left;
                var initialOverlayTop = overlayRect.Top;
                owner.Left += 90;
                owner.Top += 60;
                PumpWpfDispatcher();
                Assert.True(GetWindowRect(overlayHwnd, out var movedRect));
                Assert.True(movedRect.Left > initialOverlayLeft + 50);
                Assert.True(movedRect.Top > initialOverlayTop + 30);

                // Hiding the ancestor hides the overlay window; showing restores it.
                hostContainer.Visibility = Visibility.Collapsed;
                PumpWpfDispatcher();
                Assert.False(overlayWindow.IsVisible);

                hostContainer.Visibility = Visibility.Visible;
                PumpWpfDispatcher();
                Assert.True(overlayWindow.IsVisible);

                // Dynamically adding a child in NativeSurface does not restart playback.
                var extraBadge = new WpfBorder { Width = 20, Height = 20, IsHitTestVisible = false };
                mediaView.Children.Add(extraBadge);
                PumpWpfDispatcher();
                Assert.Equal(1, factory.CreateCount);

                // Stopping playback destroys the overlay window and restores user children back to MediaView.
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();
                Assert.Empty(owner.OwnedWindows);
                Assert.Contains(osdBadge, mediaView.Children.Cast<UIElement>());
                Assert.Contains(interactiveButton, mediaView.Children.Cast<UIElement>());
                Assert.Contains(extraBadge, mediaView.Children.Cast<UIElement>());

                // SoftwareOnly + NativeSurface gracefully falls back to SoftwareBitmap without faulting or creating overlay windows.
                mediaView.OpenOptions = new MediaOpenOptions
                {
                    Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly }
                };
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, mediaView.EffectivePresentationMode);
                Assert.Contains("SoftwareOnly", mediaView.PresentationDiagnostics, StringComparison.Ordinal);
                Assert.Empty(owner.OwnedWindows);

                // Round-trip switching back to NativeSurface works cleanly without duplicating windows or children.
                mediaView.OpenOptions = new MediaOpenOptions();
                mediaView.PresentationMode = MediaVideoPresentationMode.GpuComposition;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();
                Assert.Equal(MediaVideoPresentationMode.GpuComposition, mediaView.EffectivePresentationMode);
                Assert.Empty(owner.OwnedWindows);
                Assert.Contains(osdBadge, mediaView.Children.Cast<UIElement>());

                mediaView.PresentationMode = MediaVideoPresentationMode.NativeSurface;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();
                Assert.Equal(MediaVideoPresentationMode.NativeSurface, mediaView.EffectivePresentationMode);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);
                Assert.True(owner.OwnedWindows[0].IsVisible);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Wpf_NativeSurface_OverlayWindow_ClipsToScrollViewerViewport()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RunOnWpfStaThread(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var mediaView = new WpfMediaView
            {
                Width = 400,
                Height = 400,
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface
            };
            mediaView.Children.Add(new WpfBorder { Width = 60, Height = 24, IsHitTestVisible = false });

            var scrollViewer = new System.Windows.Controls.ScrollViewer
            {
                Width = 400,
                Height = 180,
                VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Hidden,
                Content = mediaView
            };

            var owner = new WpfWindow
            {
                Width = 520,
                Height = 360,
                Left = 160,
                Top = 160,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Content = scrollViewer
            };

            try
            {
                owner.Show();
                PumpWpfDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();

                Assert.Single(owner.OwnedWindows);
                var overlayHwnd = new WindowInteropHelper(owner.OwnedWindows[0]).Handle;
                Assert.True(GetWindowRect(overlayHwnd, out var overlayRect));

                var viewportTopLeft = scrollViewer.PointToScreen(new System.Windows.Point(0, 0));
                var viewportBottomRight = scrollViewer.PointToScreen(
                    new System.Windows.Point(scrollViewer.ActualWidth, scrollViewer.ActualHeight));
                var viewportHeight = viewportBottomRight.Y - viewportTopLeft.Y;
                var overlayHeight = overlayRect.Bottom - overlayRect.Top;

                Assert.InRange(Math.Abs(overlayHeight - viewportHeight), 0, 4);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Wpf_NativeSurface_WhenDetachedFromWindow_GracefullyFallsBackToGpuComposition()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RunOnWpfStaThread(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var mediaView = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface
            };
            mediaView.Children.Add(new WpfBorder { Width = 40, Height = 20 });

            try
            {
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpWpfDispatcher();

                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Null(mediaView.LastError);
                Assert.Equal(MediaVideoPresentationMode.GpuComposition, mediaView.EffectivePresentationMode);
                Assert.Contains("NativeSurface -> GpuComposition", mediaView.PresentationDiagnostics, StringComparison.Ordinal);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void Avalonia_NativeSurface_WithOverlay_HostsTransparentWindow_TracksBounds_HitTests_AndRestoresOverlay()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AvaloniaTestSession.Run(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var overlayGrid = new AvaloniaGrid();
            overlayGrid.Children.Add(new AvaloniaBorder
            {
                Width = 80,
                Height = 30,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Top,
                Background = Brushes.Black,
                IsHitTestVisible = false
            });
            overlayGrid.Children.Add(new AvaloniaBorder
            {
                Width = 100,
                Height = 40,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Bottom,
                Background = Brushes.Red,
                IsHitTestVisible = true
            });

            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                Overlay = overlayGrid
            };

            var hostContainer = new AvaloniaBorder
            {
                Padding = new global::Avalonia.Thickness(40),
                ClipToBounds = true,
                Child = mediaView
            };

            var owner = new AvaloniaWindow
            {
                Width = 640,
                Height = 480,
                Position = new PixelPoint(140, 140),
                WindowStartupLocation = global::Avalonia.Controls.WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Content = hostContainer
            };

            try
            {
                owner.Show();
                PumpAvaloniaDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();

                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Null(mediaView.LastError);
                Assert.Equal(MediaVideoPresentationMode.NativeSurface, mediaView.EffectivePresentationMode);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);

                var overlayWindow = owner.OwnedWindows[0];
                Assert.True(overlayWindow.IsVisible);
                Assert.Equal(WindowTransparencyLevel.Transparent, overlayWindow.ActualTransparencyLevel);
                Assert.False(overlayWindow.ShowInTaskbar);

                var overlayHandle = overlayWindow.TryGetPlatformHandle();
                Assert.NotNull(overlayHandle);
                Assert.NotEqual(IntPtr.Zero, overlayHandle.Handle);
                var exStyle = GetWindowLongPtr(overlayHandle.Handle, GwlExStyle).ToInt64();
                Assert.NotEqual(0L, exStyle & WsExToolWindow);

                var viewTopLeft = mediaView.PointToScreen(new global::Avalonia.Point(0, 0));
                var viewBottomRight = mediaView.PointToScreen(
                    new global::Avalonia.Point(mediaView.Bounds.Width, mediaView.Bounds.Height));
                Assert.True(GetWindowRect(overlayHandle.Handle, out var overlayRect));
                Assert.InRange(Math.Abs(overlayRect.Left - viewTopLeft.X), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Top - viewTopLeft.Y), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Right - viewBottomRight.X), 0, 3);
                Assert.InRange(Math.Abs(overlayRect.Bottom - viewBottomRight.Y), 0, 3);

                // Empty center area must be click-through (HTTRANSPARENT).
                var centerHit = SendHitTest(
                    overlayHandle.Handle,
                    (overlayRect.Left + overlayRect.Right) / 2,
                    (overlayRect.Top + overlayRect.Bottom) / 2);
                Assert.Equal(HtTransparent, centerHit);

                // Non-hit-testable OSD badge must be click-through (HTTRANSPARENT).
                var osdHit = SendHitTest(
                    overlayHandle.Handle,
                    overlayRect.Right - 20,
                    overlayRect.Top + 15);
                Assert.Equal(HtTransparent, osdHit);

                // Interactive region must remain hit-testable (HTCLIENT).
                var interactiveHit = SendHitTest(
                    overlayHandle.Handle,
                    overlayRect.Left + 30,
                    overlayRect.Bottom - 20);
                Assert.Equal(HtClient, interactiveHit);

                // Moving owner window must move overlay window synchronously.
                var initialOverlayLeft = overlayRect.Left;
                var initialOverlayTop = overlayRect.Top;
                owner.Position = new PixelPoint(owner.Position.X + 80, owner.Position.Y + 50);
                PumpAvaloniaDispatcher();
                Assert.True(GetWindowRect(overlayHandle.Handle, out var movedRect));
                Assert.InRange(Math.Abs((movedRect.Left - initialOverlayLeft) - 80), 0, 3);
                Assert.InRange(Math.Abs((movedRect.Top - initialOverlayTop) - 50), 0, 3);

                // Hiding an ancestor hides the overlay window; restoring makes it visible again.
                hostContainer.IsVisible = false;
                PumpAvaloniaDispatcher();
                Assert.False(overlayWindow.IsVisible);

                hostContainer.IsVisible = true;
                PumpAvaloniaDispatcher();
                Assert.True(overlayWindow.IsVisible);

                // Swapping Overlay A->B reuses the same overlay window without restarting playback.
                var replacementOverlay = new AvaloniaBorder { Width = 50, Height = 20, IsHitTestVisible = false };
                mediaView.Overlay = replacementOverlay;
                PumpAvaloniaDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);
                Assert.Same(overlayWindow, owner.OwnedWindows[0]);
                Assert.True(overlayWindow.IsVisible);

                // Clearing Overlay destroys the overlay window cleanly without restarting playback.
                mediaView.Overlay = null;
                PumpAvaloniaDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal("NativeSurface", mediaView.PresentationDiagnostics);
                Assert.Empty(owner.OwnedWindows);

                // Setting Overlay again creates a fresh transparent overlay window without restarting playback.
                mediaView.Overlay = overlayGrid;
                PumpAvaloniaDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);
                Assert.True(owner.OwnedWindows[0].IsVisible);

                // Stopping playback destroys the overlay window cleanly.
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();
                Assert.Empty(owner.OwnedWindows);

                // SoftwareOnly + NativeSurface gracefully falls back to SoftwareBitmap without faulting or creating overlay windows.
                mediaView.OpenOptions = new MediaOpenOptions
                {
                    Video = new MediaVideoOptions { DecodingPolicy = MediaVideoDecodingPolicy.SoftwareOnly }
                };
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, mediaView.EffectivePresentationMode);
                Assert.Contains("SoftwareOnly", mediaView.PresentationDiagnostics, StringComparison.Ordinal);
                Assert.Empty(owner.OwnedWindows);

                // Round-trip switching GpuComposition -> NativeSurface destroys/recreates cleanly without leaking windows.
                mediaView.OpenOptions = new MediaOpenOptions();
                mediaView.PresentationMode = MediaVideoPresentationMode.GpuComposition;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();
                Assert.Equal(MediaVideoPresentationMode.GpuComposition, mediaView.EffectivePresentationMode);
                Assert.Empty(owner.OwnedWindows);

                mediaView.PresentationMode = MediaVideoPresentationMode.NativeSurface;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();
                Assert.Equal(MediaVideoPresentationMode.NativeSurface, mediaView.EffectivePresentationMode);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);
                Assert.True(owner.OwnedWindows[0].IsVisible);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                PumpAvaloniaDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_NativeSurface_OverlayWindow_ClipsToParentBounds()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AvaloniaTestSession.Run(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var mediaView = new AvaloniaMediaView
            {
                Width = 400,
                Height = 400,
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                Overlay = new AvaloniaBorder { Width = 60, Height = 24, IsHitTestVisible = false }
            };

            var scrollViewer = new global::Avalonia.Controls.ScrollViewer
            {
                Width = 400,
                Height = 180,
                ClipToBounds = true,
                Content = mediaView
            };

            var owner = new AvaloniaWindow
            {
                Width = 520,
                Height = 360,
                Position = new PixelPoint(160, 160),
                WindowStartupLocation = global::Avalonia.Controls.WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                Content = scrollViewer
            };

            try
            {
                owner.Show();
                PumpAvaloniaDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();

                Assert.Single(owner.OwnedWindows);
                var overlayHandle = owner.OwnedWindows[0].TryGetPlatformHandle();
                Assert.NotNull(overlayHandle);
                Assert.True(GetWindowRect(overlayHandle.Handle, out var overlayRect));

                var viewportTopLeft = scrollViewer.PointToScreen(new global::Avalonia.Point(0, 0));
                var viewportBottomRight = scrollViewer.PointToScreen(
                    new global::Avalonia.Point(scrollViewer.Bounds.Width, scrollViewer.Bounds.Height));
                var viewportHeight = viewportBottomRight.Y - viewportTopLeft.Y;
                var overlayHeight = overlayRect.Bottom - overlayRect.Top;

                Assert.InRange(Math.Abs(overlayHeight - viewportHeight), 0, 4);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                PumpAvaloniaDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_NativeSurface_WhenDetachedFromWindow_GracefullyFallsBackToGpuComposition()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AvaloniaTestSession.Run(() =>
        {
            var factory = new StubMediaPlayerFactory();
            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                Overlay = new AvaloniaBorder { Width = 40, Height = 20 }
            };

            try
            {
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                PumpAvaloniaDispatcher();

                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Null(mediaView.LastError);
                Assert.Equal(MediaVideoPresentationMode.GpuComposition, mediaView.EffectivePresentationMode);
                Assert.Contains("NativeSurface -> GpuComposition", mediaView.PresentationDiagnostics, StringComparison.Ordinal);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    internal static void RunOnWpfStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    internal static void PumpWpfDispatcher()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ContextIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    internal static void PumpAvaloniaDispatcher()
    {
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
        Thread.Sleep(30);
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
    }

    private static int SendHitTest(IntPtr hwnd, int screenX, int screenY)
    {
        var lParam = new IntPtr(((screenY & 0xFFFF) << 16) | (screenX & 0xFFFF));
        return SendMessage(hwnd, WmNcHitTest, IntPtr.Zero, lParam).ToInt32();
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    internal static void RunOnAvaloniaUiThread(Action action) => AvaloniaTestSession.Run(action);

    private static class AvaloniaTestSession
    {
        private static readonly object Gate = new();
        private static Thread? _uiThread;
        private static ManualResetEventSlim? _ready;
        private static Exception? _initError;

        internal static void Run(Action action)
        {
            EnsureInitialized();
            if (_initError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_initError).Throw();
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            });
            completion.Task.GetAwaiter().GetResult();
        }

        private static void EnsureInitialized()
        {
            lock (Gate)
            {
                if (_uiThread is not null)
                {
                    return;
                }

                _ready = new ManualResetEventSlim(false);
                _uiThread = new Thread(() =>
                {
                    try
                    {
                        AppBuilder.Configure<AvaloniaApplication>()
                            .UsePlatformDetect()
                            .UseFrameFluxWindows()
                            .SetupWithoutStarting();
                    }
                    catch (Exception ex)
                    {
                        _initError = ex;
                        _ready.Set();
                        return;
                    }

                    _ready.Set();
                    Dispatcher.UIThread.MainLoop(CancellationToken.None);
                })
                {
                    IsBackground = true
                };
                _uiThread.SetApartmentState(ApartmentState.STA);
                _uiThread.Start();
                _ready.Wait();
            }
        }
    }

    private sealed class StubMediaPlayerFactory : IMediaPlayerFactory
    {
        public int CreateCount { get; private set; }

        public IMediaPlayer Create()
        {
            CreateCount++;
            return new StubMediaPlayer();
        }
    }

    private sealed class StubMediaPlayer : IMediaPlayer
    {
        private MediaPlaybackState _state = MediaPlaybackState.Idle;

        public MediaSource? Source { get; private set; }

        public MediaOpenOptions Options { get; private set; } = new();

        public MediaPlaybackState State => _state;

        public MediaCapabilities Capabilities => MediaCapabilities.None;

        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;

        public double Volume { get; set; } = 1d;

        public bool IsMuted { get; set; }

        public IMediaVideoOutput? VideoOutput { get; set; }

        public TimeSpan Position => TimeSpan.Zero;

        public TimeSpan? Duration => null;

        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;

        public event EventHandler<MediaPlaybackErrorEventArgs>? Error
        {
            add { }
            remove { }
        }

        public event EventHandler<MediaVideoFrame>? FrameReceived
        {
            add { }
            remove { }
        }

        public ValueTask OpenAsync(
            MediaSource source,
            MediaOpenOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Source = source;
            Options = options ?? new MediaOpenOptions();
            SetState(MediaPlaybackState.Opening);
            SetState(MediaPlaybackState.Ready);
            return ValueTask.CompletedTask;
        }

        public ValueTask PlayAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Playing);
            return ValueTask.CompletedTask;
        }

        public ValueTask PauseAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Paused);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            SetState(MediaPlaybackState.Stopped);
            return ValueTask.CompletedTask;
        }

        public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<MediaSnapshot?>(null);

        public ValueTask DisposeAsync()
        {
            SetState(MediaPlaybackState.Stopped);
            return ValueTask.CompletedTask;
        }

        private void SetState(MediaPlaybackState next)
        {
            var previous = _state;
            if (previous == next)
            {
                return;
            }

            _state = next;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(previous, next));
        }
    }
}
