using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using FrameFlux.Avalonia;
using Xunit;
using AvaloniaBorder = Avalonia.Controls.Border;
using AvaloniaMediaView = FrameFlux.Avalonia.MediaView;
using AvaloniaWindow = Avalonia.Controls.Window;
using WpfBorder = System.Windows.Controls.Border;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfGrid = System.Windows.Controls.Grid;
using WpfMediaView = FrameFlux.Wpf.MediaView;
using WpfWindow = System.Windows.Window;

namespace FrameFlux.Presentation.Api.Tests;

[Collection("LiveWindowPresentationTests")]
public sealed class MediaViewDesignTests
{
    [Fact]
    public void Wpf_MediaView_PlayerFactorySetAfterSource_DoesNotFault_AndAutoStarts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var factory = new TrackingPlayerFactory();
            var mediaView = new WpfMediaView
            {
                AutoPlay = true,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var owner = new WpfWindow
            {
                Width = 480,
                Height = 320,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                // AutoPlay with Source set before PlayerFactory must wait silently without faulting.
                Assert.Equal(MediaPlaybackState.Idle, mediaView.State);
                Assert.Null(mediaView.LastError);
                Assert.Equal(0, factory.CreateCount);

                // Assigning PlayerFactory triggers playback automatically.
                mediaView.PlayerFactory = factory;
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                Assert.Equal(1, factory.CreateCount);
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Null(mediaView.LastError);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_MediaView_PlayerFactorySetAfterSource_DoesNotFault_AndAutoStarts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            var factory = new TrackingPlayerFactory();
            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = true,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var owner = new AvaloniaWindow
            {
                Width = 480,
                Height = 320,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(MediaPlaybackState.Idle, mediaView.State);
                Assert.Null(mediaView.LastError);
                Assert.Equal(0, factory.CreateCount);

                mediaView.PlayerFactory = factory;
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(1, factory.CreateCount);
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);
                Assert.Null(mediaView.LastError);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
            }
        });
    }

    [Fact]
    public void Wpf_MediaView_StopAndStart_CancelPendingRestart_AndEqualOpenOptionsDoesNotRestart()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var factory = new TrackingPlayerFactory();
            var mediaView = new WpfMediaView
            {
                AutoPlay = true,
                PlayerFactory = factory
            };

            var owner = new WpfWindow
            {
                Width = 480,
                Height = 320,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                // Source schedules restart; immediate StopAsync must cancel it so playback never resurrects.
                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live1");
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(0, factory.CreateCount);
                Assert.NotEqual(MediaPlaybackState.Playing, mediaView.State);

                // Source schedules restart; immediate StartAsync must cancel it and create only one player.
                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live2");
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);

                // Assigning an equal MediaOpenOptions instance must NOT restart playback.
                mediaView.OpenOptions = new MediaOpenOptions();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(1, factory.CreateCount);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_MediaView_StopAndStart_CancelPendingRestart_AndEqualOpenOptionsDoesNotRestart()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            var factory = new TrackingPlayerFactory();
            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = true,
                PlayerFactory = factory
            };

            var owner = new AvaloniaWindow
            {
                Width = 480,
                Height = 320,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live1");
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(0, factory.CreateCount);
                Assert.NotEqual(MediaPlaybackState.Playing, mediaView.State);

                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live2");
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal(MediaPlaybackState.Playing, mediaView.State);

                mediaView.OpenOptions = new MediaOpenOptions();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(1, factory.CreateCount);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
            }
        });
    }

    [Fact]
    public void Wpf_MediaView_ChildrenClear_PreservesVideoSurface_AndOverlayPropertyWorks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var factory = new TrackingPlayerFactory();
            var childBadge = new WpfBorder { Width = 40, Height = 20, Background = WpfBrushes.Red };
            var overlayBadge = new WpfBorder { Width = 60, Height = 24, Background = WpfBrushes.Blue };

            var mediaView = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                Overlay = overlayBadge
            };
            mediaView.Children.Add(childBadge);

            // Clearing user Children must NOT destroy internal video surface host.
            mediaView.Children.Clear();
            Assert.Empty(mediaView.Children);
            Assert.Equal(1, VisualTreeHelper.GetChildrenCount(mediaView));

            var owner = new WpfWindow
            {
                Width = 480,
                Height = 320,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                // Overlay property alone triggers native overlay window in NativeSurface mode.
                Assert.Equal(MediaVideoPresentationMode.NativeSurface, mediaView.EffectivePresentationMode);
                Assert.Equal("NativeSurface (Overlay window active)", mediaView.PresentationDiagnostics);
                Assert.Single(owner.OwnedWindows);

                // Clearing Overlay property destroys the overlay window cleanly without restarting.
                mediaView.Overlay = null;
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(1, factory.CreateCount);
                Assert.Equal("NativeSurface", mediaView.PresentationDiagnostics);
                Assert.Empty(owner.OwnedWindows);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Wpf_MediaView_BindableProperties_CoerceVolume_AndResetRateOnLiveSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var vodPlayer = new RichStubPlayer(
                canChangePlaybackRate: true,
                duration: TimeSpan.FromMinutes(3),
                position: TimeSpan.FromSeconds(42));
            var livePlayer = new RichStubPlayer(
                canChangePlaybackRate: false,
                duration: null,
                position: TimeSpan.Zero);
            var players = new Queue<IMediaPlayer>([vodPlayer, livePlayer]);
            var factory = new TrackingPlayerFactory(() => players.Dequeue());

            var mediaView = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("file:///c:/sample.mp4")
            };

            // Volume coerces invalid / out-of-range values cleanly instead of throwing on UI bindings.
            mediaView.Volume = 1.5d;
            Assert.Equal(1d, mediaView.Volume);
            mediaView.Volume = -0.25d;
            Assert.Equal(0d, mediaView.Volume);
            mediaView.Volume = double.NaN;
            Assert.Equal(0d, mediaView.Volume);

            var changed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dp in new[]
                     {
                         WpfMediaView.PositionProperty,
                         WpfMediaView.DurationProperty,
                         WpfMediaView.CapabilitiesProperty,
                         WpfMediaView.DiagnosticsProperty
                     })
            {
                DependencyPropertyDescriptor
                    .FromProperty(dp, typeof(WpfMediaView))
                    .AddValueChanged(mediaView, (_, _) => changed.Add(dp.Name));
            }

            try
            {
                mediaView.PlaybackRate = 2d;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                Assert.Equal(TimeSpan.FromSeconds(42), mediaView.Position);
                Assert.Equal(TimeSpan.FromMinutes(3), mediaView.Duration);
                Assert.True(mediaView.Capabilities.CanSeek);
                Assert.Equal(2d, mediaView.PlaybackRate);
                Assert.Equal(2d, vodPlayer.PlaybackRate);
                Assert.Contains(nameof(WpfMediaView.Position), changed);
                Assert.Contains(nameof(WpfMediaView.Duration), changed);
                Assert.Contains(nameof(WpfMediaView.Capabilities), changed);
                Assert.Contains(nameof(WpfMediaView.Diagnostics), changed);

                // Switching to a live source gracefully resets PlaybackRate back to 1.0.
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live");
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                Assert.Equal(1d, mediaView.PlaybackRate);
                Assert.Equal(1d, livePlayer.PlaybackRate);
                Assert.Null(mediaView.Duration);
                Assert.True(mediaView.Capabilities.IsLive);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_MediaView_BindableProperties_Background_CoerceVolume_AndResetRateOnLiveSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            var vodPlayer = new RichStubPlayer(
                canChangePlaybackRate: true,
                duration: TimeSpan.FromMinutes(5),
                position: TimeSpan.FromSeconds(15));
            var livePlayer = new RichStubPlayer(
                canChangePlaybackRate: false,
                duration: null,
                position: TimeSpan.Zero);
            var players = new Queue<IMediaPlayer>([vodPlayer, livePlayer]);
            var factory = new TrackingPlayerFactory(() => players.Dequeue());

            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = false,
                PlayerFactory = factory,
                Source = MediaSource.Parse("file:///c:/sample.mp4"),
                Background = global::Avalonia.Media.Brushes.DarkSlateBlue
            };

            // Background forwards to internal surface Grid.
            var surfaceGrid = Assert.IsType<global::Avalonia.Controls.Grid>(mediaView.GetVisualChildren().Single());
            Assert.Same(global::Avalonia.Media.Brushes.DarkSlateBlue, surfaceGrid.Background);

            // Volume coerces invalid / out-of-range values cleanly.
            mediaView.Volume = 2d;
            Assert.Equal(1d, mediaView.Volume);
            mediaView.Volume = -1d;
            Assert.Equal(0d, mediaView.Volume);
            mediaView.Volume = double.NaN;
            Assert.Equal(0d, mediaView.Volume);

            var changed = new HashSet<string>(StringComparer.Ordinal);
            mediaView.PropertyChanged += (_, args) => changed.Add(args.Property.Name);

            try
            {
                mediaView.PlaybackRate = 1.5d;
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(TimeSpan.FromSeconds(15), mediaView.Position);
                Assert.Equal(TimeSpan.FromMinutes(5), mediaView.Duration);
                Assert.True(mediaView.Capabilities.CanSeek);
                Assert.Equal(1.5d, mediaView.PlaybackRate);
                Assert.Equal(1.5d, vodPlayer.PlaybackRate);
                Assert.Contains(nameof(AvaloniaMediaView.Position), changed);
                Assert.Contains(nameof(AvaloniaMediaView.Duration), changed);
                Assert.Contains(nameof(AvaloniaMediaView.Capabilities), changed);
                Assert.Contains(nameof(AvaloniaMediaView.Diagnostics), changed);

                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                mediaView.Source = MediaSource.Parse("rtsp://127.0.0.1/live");
                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(1d, mediaView.PlaybackRate);
                Assert.Equal(1d, livePlayer.PlaybackRate);
                Assert.Null(mediaView.Duration);
                Assert.True(mediaView.Capabilities.IsLive);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
            }
        });
    }

    [Fact]
    public void PresentationFailures_EmitModeSpecificErrorCodes_AndSoftwareOutputsClipAndPassHitTests()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Verify WPF SoftwareBitmapMediaOutput and OnPresentationFailed error codes.
        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var wpfSoftwareType = typeof(WpfMediaView).Assembly.GetType("FrameFlux.Wpf.SoftwareBitmapMediaOutput");
            Assert.NotNull(wpfSoftwareType);
            var wpfSoftware = (UIElement)Activator.CreateInstance(wpfSoftwareType, nonPublic: true)!;
            Assert.True(wpfSoftware.ClipToBounds);
            Assert.False(wpfSoftware.IsHitTestVisible);
            ((IDisposable)wpfSoftware).Dispose();

            var view = new WpfMediaView { AutoPlay = false };
            try
            {
                InvokeOnPresentationFailed(view, MediaVideoPresentationMode.NativeSurface);
                Assert.Equal("NativeSurfaceFailed", view.LastError?.Code);

                InvokeOnPresentationFailed(view, MediaVideoPresentationMode.GpuComposition);
                Assert.Equal("GpuCompositionFailed", view.LastError?.Code);
            }
            finally
            {
                view.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

        // Verify Avalonia SoftwareBitmapMediaOutput, OnPresentationFailed, and extensible platform registry.
        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            var avSoftwareType = typeof(AvaloniaMediaView).Assembly.GetType("FrameFlux.Avalonia.SoftwareBitmapMediaOutput");
            Assert.NotNull(avSoftwareType);
            var avSoftware = (Control)Activator.CreateInstance(avSoftwareType, nonPublic: true)!;
            Assert.True(avSoftware.ClipToBounds);
            Assert.False(avSoftware.IsHitTestVisible);
            ((IDisposable)avSoftware).Dispose();

            var view = new AvaloniaMediaView { AutoPlay = false };
            try
            {
                InvokeOnPresentationFailed(view, MediaVideoPresentationMode.NativeSurface);
                Assert.Equal("NativeSurfaceFailed", view.LastError?.Code);

                InvokeOnPresentationFailed(view, MediaVideoPresentationMode.GpuComposition);
                Assert.Equal("GpuCompositionFailed", view.LastError?.Code);
            }
            finally
            {
                view.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

        var registryType = typeof(AvaloniaMediaView).Assembly.GetType("FrameFlux.Avalonia.AvaloniaPlatformMediaOutputRegistry");
        Assert.NotNull(registryType);
        var outputsType = typeof(AvaloniaMediaView).Assembly.GetType("FrameFlux.Avalonia.AvaloniaPlatformMediaOutputs");
        Assert.NotNull(outputsType);
        var emptyOutputs = Activator.CreateInstance(outputsType)!;

        var registerMethod = registryType.GetMethod("RegisterFactory", BindingFlags.Static | BindingFlags.NonPublic);
        var isRegisteredMethod = registryType.GetMethod("IsRegistered", BindingFlags.Static | BindingFlags.NonPublic);
        var unregisterMethod = registryType.GetMethod("UnregisterFactory", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(registerMethod);
        Assert.NotNull(isRegisteredMethod);
        Assert.NotNull(unregisterMethod);

        var boxType = typeof(OutputsBox<>).MakeGenericType(outputsType);
        var box1 = Activator.CreateInstance(boxType, emptyOutputs)!;
        var box2 = Activator.CreateInstance(boxType, Activator.CreateInstance(outputsType)!)!;
        var getMethod = boxType.GetMethod("Get")!;
        var factoryDelegateType = typeof(Func<>).MakeGenericType(outputsType);
        var dummyFactory1 = Delegate.CreateDelegate(factoryDelegateType, box1, getMethod);
        var dummyFactory2 = Delegate.CreateDelegate(factoryDelegateType, box2, getMethod);

        const string customKey = "test-custom-platform";
        try
        {
            Assert.False((bool)isRegisteredMethod.Invoke(null, [customKey])!);
            registerMethod.Invoke(null, [customKey, dummyFactory1, false]);
            Assert.True((bool)isRegisteredMethod.Invoke(null, [customKey])!);
            // Duplicate registration with a different factory and replaceExisting = false throws.
            var dupError = Assert.Throws<TargetInvocationException>(
                () => registerMethod.Invoke(null, [customKey, dummyFactory2, false]));
            Assert.IsType<InvalidOperationException>(dupError.InnerException);
            // With replaceExisting = true succeeds.
            registerMethod.Invoke(null, [customKey, dummyFactory2, true]);
            Assert.True((bool)unregisterMethod.Invoke(null, [customKey])!);
            Assert.False((bool)isRegisteredMethod.Invoke(null, [customKey])!);
        }
        finally
        {
            unregisterMethod.Invoke(null, [customKey]);
        }
    }

    [Fact]
    public void Wpf_And_Avalonia_MediaView_Completed_IsLooping_StreamInfo_Rotation_AndSharedScheduler()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // WPF checks: StreamInfo, Completed + PlaybackCompleted + Replay, VideoRotation/IsMirrored NativeSurface fallback, shared scheduler.
        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            var vodPlayer = new RichStubPlayer(
                canChangePlaybackRate: true,
                duration: TimeSpan.FromSeconds(10),
                position: TimeSpan.FromSeconds(5),
                streamInfo: new MediaStreamInfo(1280, 720, 60d, "h264", "aac", 48000, 2, VideoRotationDegrees: 90));
            var view1 = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = new TrackingPlayerFactory(() => vodPlayer),
                Source = MediaSource.Parse("file:///c:/portrait.mp4"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                IsMirrored = true
            };
            var view2 = new WpfMediaView
            {
                AutoPlay = false,
                PlayerFactory = new TrackingPlayerFactory(),
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var completedRaised = 0;
            view1.PlaybackCompleted += (_, _) => completedRaised++;

            var schedulerType = typeof(WpfMediaView).Assembly.GetType("FrameFlux.Wpf.MediaViewRefreshScheduler")!;
            var getCount = schedulerType.GetMethod("GetActiveSubscriberCount", BindingFlags.Static | BindingFlags.NonPublic)!;
            var isRunning = schedulerType.GetMethod("IsRunning", BindingFlags.Static | BindingFlags.NonPublic)!;

            try
            {
                view1.IsLooping = true;
                view1.StartAsync().AsTask().GetAwaiter().GetResult();
                view2.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                // Both active views share the single Dispatcher scheduler bucket.
                Assert.Equal(2, (int)getCount.Invoke(null, [view1.Dispatcher])!);
                Assert.True((bool)isRunning.Invoke(null, [view1.Dispatcher])!);

                // IsMirrored + NativeSurface gracefully falls back to GpuComposition.
                Assert.Equal(MediaVideoPresentationMode.GpuComposition, view1.EffectivePresentationMode);
                Assert.Contains("rotation/mirroring", view1.PresentationDiagnostics, StringComparison.OrdinalIgnoreCase);

                // StreamInfo & NaturalVideoWidth/Height populated.
                Assert.Equal(1280, view1.NaturalVideoWidth);
                Assert.Equal(720, view1.NaturalVideoHeight);
                Assert.Equal(90, view1.StreamInfo.VideoRotationDegrees);
                Assert.True(vodPlayer.IsLooping);

                // Emitting Completed transitions MediaView and fires PlaybackCompleted.
                vodPlayer.EmitCompleted();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(MediaPlaybackState.Completed, view1.State);
                Assert.Equal(1, completedRaised);

                // Calling StartAsync from Completed resumes/replays without recreating player.
                view1.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(MediaPlaybackState.Playing, view1.State);
                Assert.Equal(2, vodPlayer.PlayCallCount);
            }
            finally
            {
                view1.DisposeAsync().AsTask().GetAwaiter().GetResult();
                view2.DisposeAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }

            // Stopping/disposing all views stops the shared timer cleanly.
            Assert.Equal(0, (int)getCount.Invoke(null, [view1.Dispatcher])!);
            Assert.False((bool)isRunning.Invoke(null, [view1.Dispatcher])!);
        });

        // Avalonia checks: StreamInfo, Completed + PlaybackCompleted + Replay, VideoRotation/IsMirrored fallback, shared scheduler.
        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            var vodPlayer = new RichStubPlayer(
                canChangePlaybackRate: true,
                duration: TimeSpan.FromSeconds(10),
                position: TimeSpan.FromSeconds(5),
                streamInfo: new MediaStreamInfo(1920, 1080, 30d, "hevc", "opus", 48000, 2, VideoRotationDegrees: 0));
            var view1 = new AvaloniaMediaView
            {
                AutoPlay = false,
                PlayerFactory = new TrackingPlayerFactory(() => vodPlayer),
                Source = MediaSource.Parse("file:///c:/sample.mp4"),
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                VideoRotation = MediaVideoRotation.Degrees90
            };
            var view2 = new AvaloniaMediaView
            {
                AutoPlay = false,
                PlayerFactory = new TrackingPlayerFactory(),
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var completedRaised = 0;
            view1.PlaybackCompleted += (_, _) => completedRaised++;

            var schedulerType = typeof(AvaloniaMediaView).Assembly.GetType("FrameFlux.Avalonia.MediaViewRefreshScheduler")!;
            var countProp = schedulerType.GetProperty("ActiveSubscriberCount", BindingFlags.Static | BindingFlags.NonPublic)!;
            var runningProp = schedulerType.GetProperty("IsRunning", BindingFlags.Static | BindingFlags.NonPublic)!;

            try
            {
                view1.IsLooping = true;
                view1.StartAsync().AsTask().GetAwaiter().GetResult();
                view2.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(2, (int)countProp.GetValue(null)!);
                Assert.True((bool)runningProp.GetValue(null)!);

                Assert.Equal(MediaVideoPresentationMode.GpuComposition, view1.EffectivePresentationMode);
                Assert.Contains("rotation/mirroring", view1.PresentationDiagnostics, StringComparison.OrdinalIgnoreCase);

                Assert.Equal(1920, view1.NaturalVideoWidth);
                Assert.Equal(1080, view1.NaturalVideoHeight);
                Assert.Equal("hevc", view1.StreamInfo.VideoCodec);
                Assert.True(vodPlayer.IsLooping);

                vodPlayer.EmitCompleted();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(MediaPlaybackState.Completed, view1.State);
                Assert.Equal(1, completedRaised);

                view1.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(MediaPlaybackState.Playing, view1.State);
                Assert.Equal(2, vodPlayer.PlayCallCount);
            }
            finally
            {
                view1.DisposeAsync().AsTask().GetAwaiter().GetResult();
                view2.DisposeAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
            }

            Assert.Equal(0, (int)countProp.GetValue(null)!);
            Assert.False((bool)runningProp.GetValue(null)!);
        });
    }

    private sealed class OutputsBox<T>(T value)
    {
        public T Get() => value;
    }

    private static void InvokeOnPresentationFailed(object view, MediaVideoPresentationMode failedMode)
    {
        var failureType = typeof(WpfMediaView).Assembly.GetReferencedAssemblies()
            .Select(Assembly.Load)
            .Select(a => a.GetType("FrameFlux.Presentation.MediaPresentationFailure"))
            .FirstOrDefault(t => t is not null);
        Assert.NotNull(failureType);
        var failure = Activator.CreateInstance(
            failureType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [new InvalidOperationException("Simulated failure"), 1, false],
            culture: null)!;
        var failedModeProp = failureType.GetProperty(
            "FailedMode",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(failedModeProp);
        failedModeProp.SetValue(failure, failedMode);

        var method = view.GetType().GetMethod(
            "OnPresentationFailed",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(view, [failure]);
    }

    [Fact]
    public void Wpf_MediaView_HasPresentedFrame_And_FirstFramePresented_TrackRenderedFrames()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnWpfStaThread(() =>
        {
            RichStubPlayer? latestPlayer = null;
            var factory = new TrackingPlayerFactory(() =>
            {
                latestPlayer = new RichStubPlayer(
                    canChangePlaybackRate: false,
                    duration: null,
                    position: TimeSpan.Zero,
                    streamInfo: new MediaStreamInfo(320, 240, 30d, "h264", null, 0, 0));
                return latestPlayer;
            });

            var mediaView = new WpfMediaView
            {
                AutoPlay = false,
                PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var firstFrameCount = 0;
            var widthAtCallback = 0;
            var hasPresentedAtCallback = false;
            mediaView.FirstFramePresented += (_, _) =>
            {
                firstFrameCount++;
                widthAtCallback = mediaView.NaturalVideoWidth;
                hasPresentedAtCallback = mediaView.HasPresentedFrame;
            };

            var owner = new WpfWindow
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                // EffectivePresentationMode is configured at Start, but no frame has been presented yet.
                Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, mediaView.EffectivePresentationMode);
                Assert.False(mediaView.HasPresentedFrame);
                Assert.Equal(0, firstFrameCount);

                Assert.NotNull(latestPlayer?.VideoOutput);
                Assert.True(latestPlayer!.VideoOutput!.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();

                Assert.True(mediaView.HasPresentedFrame);
                Assert.Equal(1, firstFrameCount);
                Assert.True(hasPresentedAtCallback);
                Assert.Equal(320, widthAtCallback);

                // Subsequent frames must not re-fire FirstFramePresented.
                Assert.True(latestPlayer.VideoOutput.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.Equal(1, firstFrameCount);

                // StopAsync resets HasPresentedFrame back to false; starting again fires FirstFramePresented again.
                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.False(mediaView.HasPresentedFrame);

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.False(mediaView.HasPresentedFrame);

                Assert.True(latestPlayer!.VideoOutput!.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
                Assert.True(mediaView.HasPresentedFrame);
                Assert.Equal(2, firstFrameCount);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpWpfDispatcher();
            }
        });
    }

    [Fact]
    public void Avalonia_MediaView_HasPresentedFrame_And_FirstFramePresented_TrackRenderedFrames()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NativeOverlayAndFallbackTests.RunOnAvaloniaUiThread(() =>
        {
            RichStubPlayer? latestPlayer = null;
            var factory = new TrackingPlayerFactory(() =>
            {
                latestPlayer = new RichStubPlayer(
                    canChangePlaybackRate: false,
                    duration: null,
                    position: TimeSpan.Zero,
                    streamInfo: new MediaStreamInfo(640, 360, 30d, "h264", null, 0, 0));
                return latestPlayer;
            });

            var mediaView = new AvaloniaMediaView
            {
                AutoPlay = false,
                PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var firstFrameCount = 0;
            var widthAtCallback = 0;
            var hasPresentedAtCallback = false;
            mediaView.FirstFramePresented += (_, _) =>
            {
                firstFrameCount++;
                widthAtCallback = mediaView.NaturalVideoWidth;
                hasPresentedAtCallback = mediaView.HasPresentedFrame;
            };

            var owner = new AvaloniaWindow
            {
                Width = 320,
                Height = 240,
                ShowInTaskbar = false,
                Content = mediaView
            };

            try
            {
                owner.Show();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, mediaView.EffectivePresentationMode);
                Assert.False(mediaView.HasPresentedFrame);
                Assert.Equal(0, firstFrameCount);

                Assert.NotNull(latestPlayer?.VideoOutput);
                Assert.True(latestPlayer!.VideoOutput!.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();

                Assert.True(mediaView.HasPresentedFrame);
                Assert.Equal(1, firstFrameCount);
                Assert.True(hasPresentedAtCallback);
                Assert.Equal(640, widthAtCallback);

                Assert.True(latestPlayer.VideoOutput.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.Equal(1, firstFrameCount);

                mediaView.StopAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.False(mediaView.HasPresentedFrame);

                mediaView.StartAsync().AsTask().GetAwaiter().GetResult();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.False(mediaView.HasPresentedFrame);

                Assert.True(latestPlayer!.VideoOutput!.TryPresent(CreateSolidBgraLease(16, 16)));
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
                Assert.True(mediaView.HasPresentedFrame);
                Assert.Equal(2, firstFrameCount);
            }
            finally
            {
                mediaView.DisposeAsync().AsTask().GetAwaiter().GetResult();
                owner.Close();
                NativeOverlayAndFallbackTests.PumpAvaloniaDispatcher();
            }
        });
    }

    private static IMediaFrameLease CreateSolidBgraLease(int width, int height) =>
        new UnmanagedBgraFrameLease(width, height);

    private sealed class UnmanagedBgraFrameLease : IMediaFrameLease
    {
        private readonly IntPtr _buffer;
        private readonly int _size;
        private readonly int _stride;
        private int _disposed;

        internal UnmanagedBgraFrameLease(int width, int height)
        {
            Width = width;
            Height = height;
            _stride = width * 4;
            _size = _stride * height;
            _buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(_size);
        }

        public int Width { get; }
        public int Height { get; }
        public MediaFrameStorageKind StorageKind => MediaFrameStorageKind.CpuMemory;
        public MediaPixelFormat PixelFormat => MediaPixelFormat.Bgra32;

        public bool TryGetCpuBuffer(out MediaCpuFrameBuffer buffer)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                buffer = default;
                return false;
            }

            buffer = new MediaCpuFrameBuffer(_buffer, _size, _buffer, IntPtr.Zero, IntPtr.Zero, _stride, 0, 0);
            return true;
        }

        public bool TryGetD3D11Texture(out MediaD3D11TextureBuffer texture)
        {
            texture = default;
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(_buffer);
            }
        }
    }

    private sealed class TrackingPlayerFactory : IMediaPlayerFactory
    {
        private readonly Func<IMediaPlayer>? _create;

        internal TrackingPlayerFactory(Func<IMediaPlayer>? create = null) => _create = create;

        public int CreateCount { get; private set; }

        public IMediaPlayer Create()
        {
            CreateCount++;
            return _create is not null
                ? _create()
                : new RichStubPlayer(canChangePlaybackRate: false, duration: null, position: TimeSpan.Zero);
        }
    }

    private sealed class RichStubPlayer : IMediaPlayer
    {
        private MediaPlaybackState _state = MediaPlaybackState.Idle;
        private double _playbackRate = 1d;
        private bool _isLooping;

        internal RichStubPlayer(
            bool canChangePlaybackRate,
            TimeSpan? duration,
            TimeSpan position,
            MediaStreamInfo? streamInfo = null)
        {
            Capabilities = new MediaCapabilities(
                IsLive: !canChangePlaybackRate,
                CanPause: canChangePlaybackRate,
                CanSeek: canChangePlaybackRate,
                CanChangePlaybackRate: canChangePlaybackRate,
                CanCaptureSnapshots: true);
            Duration = duration;
            Position = position;
            StreamInfo = streamInfo ?? MediaStreamInfo.Empty;
            Diagnostics = new MediaDiagnostics(
                IsHardwareVideoDecodingActive: false,
                VideoDecoderDiagnostics: "Stub decoder",
                ReadMilliseconds: 1.5d,
                DecodeMilliseconds: 3.2d,
                PerformanceSampleCount: 10,
                LastError: null);
        }

        public int PlayCallCount { get; private set; }
        public MediaSource? Source { get; private set; }
        public MediaOpenOptions Options { get; private set; } = new();
        public MediaPlaybackState State => _state;
        public MediaCapabilities Capabilities { get; }
        public MediaDiagnostics Diagnostics { get; }
        public MediaStreamInfo StreamInfo { get; }
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public double PlaybackRate
        {
            get => _playbackRate;
            set
            {
                if (!Capabilities.CanChangePlaybackRate && Math.Abs(value - 1d) > 0.0001d)
                {
                    throw new NotSupportedException("Playback rate changes are not supported.");
                }

                _playbackRate = value;
            }
        }
        public bool IsLooping
        {
            get => _isLooping;
            set
            {
                if (!Capabilities.CanLoop && value)
                {
                    throw new NotSupportedException("Looping playback is not supported.");
                }

                _isLooping = value;
            }
        }
        public IMediaVideoOutput? VideoOutput { get; set; }
        public TimeSpan Position { get; }
        public TimeSpan? Duration { get; }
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

        internal void EmitCompleted() => SetState(MediaPlaybackState.Completed);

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
            PlayCallCount++;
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
