using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.Threading;
using AwAUI.UI;
using FrameFlux.Demo.AwAUI;
using FrameFlux.Presentation;
using Xunit;

namespace FrameFlux.AwAUI.Tests;

[CollectionDefinition("AwAuiHeadlessTests", DisableParallelization = true)]
public sealed class AwAuiHeadlessCollection;

[Collection("AwAuiHeadlessTests")]
public sealed class MediaViewHeadlessTests
{
    [Fact]
    public async Task MediaView_PlayerFactorySetAfterSource_WaitsSilently_AndAutoStarts()
    {
        using var harness = new HeadlessTestHarness();
        var factory = new TrackingPlayerFactory();
        await using var controller = new MediaViewController
        {
            AutoPlay = true,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            Source = MediaSource.Parse("rtsp://127.0.0.1/live")
        };

        harness.Mount(new MediaView
        {
            Controller = controller,
            Width = 320,
            Height = 180
        });
        harness.Pump();

        Assert.Equal(MediaPlaybackState.Idle, controller.State);
        Assert.Null(controller.LastError);
        Assert.Equal(0, factory.CreateCount);

        controller.PlayerFactory = factory;
        harness.Pump();

        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(MediaPlaybackState.Playing, controller.State);
        Assert.Null(controller.LastError);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task MediaView_StopAndStart_CancelPendingRestart_AndEqualOpenOptionsDoesNotRestart()
    {
        using var harness = new HeadlessTestHarness();
        var factory = new TrackingPlayerFactory();
        await using var controller = new MediaViewController
        {
            AutoPlay = true,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            PlayerFactory = factory
        };

        harness.Mount(new MediaView { Controller = controller, Width = 320, Height = 180 });
        harness.Pump();

        // Source schedules restart; immediate StopAsync cancels it so playback never resurrects.
        controller.Source = MediaSource.Parse("rtsp://127.0.0.1/live1");
        await controller.StopAsync();
        harness.Pump();
        Assert.Equal(0, factory.CreateCount);
        Assert.NotEqual(MediaPlaybackState.Playing, controller.State);

        // Source schedules restart; immediate StartAsync cancels it and creates only one player.
        controller.Source = MediaSource.Parse("rtsp://127.0.0.1/live2");
        await controller.StartAsync();
        harness.Pump();
        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(MediaPlaybackState.Playing, controller.State);

        // Assigning an equal MediaOpenOptions instance must NOT restart playback.
        controller.OpenOptions = new MediaOpenOptions();
        harness.Pump();
        Assert.Equal(1, factory.CreateCount);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task MediaView_DeclarativePropsAdoption_PropagatesChangesAndForwardsEvents()
    {
        using var harness = new HeadlessTestHarness();
        var factory = new TrackingPlayerFactory();
        await using var controller = new MediaViewController { AutoPlay = true };
        var sourceState = new State<MediaSource?>(MediaSource.Parse("rtsp://127.0.0.1/stream-a"));
        var stretchState = new State<MediaVideoStretch>(MediaVideoStretch.Uniform);
        var stateTransitions = new List<MediaPlaybackState>();

        harness.Mount(new ReactiveHostComponent(() => new MediaView
        {
            Controller = controller,
            PlayerFactory = factory,
            Source = sourceState.Value,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            Stretch = stretchState.Value,
            Width = 400,
            Height = 225,
            OnPlaybackStateChanged = e => stateTransitions.Add(e.NewState)
        }));
        harness.Pump();

        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(MediaPlaybackState.Playing, controller.State);
        Assert.Contains(MediaPlaybackState.Playing, stateTransitions);
        Assert.Equal(MediaVideoStretch.Uniform, controller.Stretch);

        // Changing parent State<T> must adopt new props onto the live MediaView without remounting.
        stretchState.Value = MediaVideoStretch.UniformToFill;
        sourceState.Value = MediaSource.Parse("rtsp://127.0.0.1/stream-b");
        harness.Pump();

        Assert.Equal(MediaVideoStretch.UniformToFill, controller.Stretch);
        Assert.Equal(2, factory.CreateCount);
        Assert.Equal(MediaSource.Parse("rtsp://127.0.0.1/stream-b"), controller.Source);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task MediaViewController_CoercesVolume_ResetsRateOnLiveSource_AndTracksReactiveState()
    {
        using var harness = new HeadlessTestHarness();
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

        await using var controller = new MediaViewController
        {
            AutoPlay = false,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            PlayerFactory = factory,
            Source = MediaSource.Parse("file:///c:/sample.mp4")
        };

        // Volume coercion.
        controller.Volume = 1.75d;
        Assert.Equal(1d, controller.Volume);
        controller.Volume = -0.5d;
        Assert.Equal(0d, controller.Volume);
        controller.Volume = double.NaN;
        Assert.Equal(0d, controller.Volume);

        // Invalid playback rates throw.
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.PlaybackRate = 0.1d);
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.PlaybackRate = 5.0d);

        var observedBuilds = 0;
        var lastObservedState = MediaPlaybackState.Idle;
        harness.Mount(new ReactiveHostComponent(() =>
        {
            observedBuilds++;
            lastObservedState = controller.State;
            return new Div
            {
                Children =
                [
                    new MediaView { Controller = controller, Width = 320, Height = 180 },
                    new Text($"{controller.State}:{controller.Position.TotalSeconds}")
                ]
            };
        }));
        harness.Pump();
        var buildsBeforeStart = observedBuilds;

        controller.PlaybackRate = 2d;
        await controller.StartAsync();
        harness.Pump();

        Assert.True(observedBuilds > buildsBeforeStart);
        Assert.Equal(MediaPlaybackState.Playing, lastObservedState);
        Assert.Equal(TimeSpan.FromSeconds(42), controller.Position);
        Assert.Equal(TimeSpan.FromMinutes(3), controller.Duration);
        Assert.True(controller.Capabilities.CanSeek);
        Assert.Equal(2d, controller.PlaybackRate);
        Assert.Equal(2d, vodPlayer.PlaybackRate);

        // Switching to a live source gracefully resets PlaybackRate back to 1.0.
        await controller.StopAsync();
        controller.Source = MediaSource.Parse("rtsp://127.0.0.1/live");
        await controller.StartAsync();
        harness.Pump();

        Assert.Equal(1d, controller.PlaybackRate);
        Assert.Equal(1d, livePlayer.PlaybackRate);
        Assert.Null(controller.Duration);
        Assert.True(controller.Capabilities.IsLive);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task MediaView_SoftwareBitmap_FirstFramePresented_ForcesOpaqueAlphaOnGpuSurface()
    {
        using var harness = new HeadlessTestHarness();
        RichStubPlayer? latestPlayer = null;
        var factory = new TrackingPlayerFactory(() =>
        {
            latestPlayer = new RichStubPlayer(
                canChangePlaybackRate: false,
                duration: null,
                position: TimeSpan.Zero,
                streamInfo: new MediaStreamInfo(16, 8, 30d, "h264", null, 0, 0));
            return latestPlayer;
        });

        await using var controller = new MediaViewController
        {
            AutoPlay = false,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            PlayerFactory = factory,
            Source = MediaSource.Parse("rtsp://127.0.0.1/live")
        };

        var firstFrameCount = 0;
        var widthAtCallback = 0;
        var hasPresentedAtCallback = false;
        controller.FirstFramePresented += (_, _) =>
        {
            firstFrameCount++;
            widthAtCallback = controller.NaturalVideoWidth;
            hasPresentedAtCallback = controller.HasPresentedFrame;
        };

        harness.Mount(new MediaView { Controller = controller, Width = 320, Height = 180 });
        harness.Pump();

        await controller.StartAsync();
        harness.Pump();

        Assert.False(controller.HasPresentedFrame);
        Assert.Equal(0, firstFrameCount);
        Assert.NotNull(latestPlayer);

        // Deliver a BGRA32 frame with alpha = 0 (like BGR0 capture) to verify opaque alpha fixup.
        using (var lease = new TestCpuBgraFrameLease(16, 8, b: 0x11, g: 0x22, r: 0x33, a: 0x00))
        {
            Assert.True(latestPlayer!.VideoOutput!.TryPresent(lease));
        }

        harness.Pump();

        Assert.True(controller.HasPresentedFrame);
        Assert.Equal(1, firstFrameCount);
        Assert.Equal(16, widthAtCallback);
        Assert.True(hasPresentedAtCallback);

        // Inspect the rendered AwAUI GpuViewport's GpuSurface software fallback bitmap.
        var gpuViewport = harness.FindElement<GpuViewportElement>();
        Assert.NotNull(gpuViewport);
        var frame = gpuViewport!.Surface?.AcquireLatestFrame();
        Assert.NotNull(frame?.SoftwareFallback);
        var bmp = frame!.SoftwareFallback!;
        Assert.Equal(16, bmp.Width);
        Assert.Equal(8, bmp.Height);
        Assert.Equal(PixelFormat.Bgra8888, bmp.Format);
        var row0 = bmp.GetRow(0);
        Assert.Equal(0x11, row0[0]);
        Assert.Equal(0x22, row0[1]);
        Assert.Equal(0x33, row0[2]);
        Assert.Equal(0xFF, row0[3]);

        await controller.DisposeAsync();
    }

    [Fact]
    public async Task MediaView_GpuComposition_HeadlessInterop_HandlesInvalidationAndContextLostFallback()
    {
        var platformKey = AwAuiPlatformMediaOutputRegistry.GetCurrentPlatformKey() ?? "Windows";
        var fakeGpuOutput = new FakeHeadlessGpuCompositionOutput();
        var originalPresent = AwAuiPlatformMediaOutputRegistry.IsRegistered(platformKey);
        AwAuiPlatformMediaOutputRegistry.RegisterFactory(
            platformKey,
            () => new AwAuiPlatformMediaOutputs(fakeGpuOutput, null),
            replaceExisting: true);

        try
        {
            var interop = new HeadlessGpuInteropFeature();
            using var harness = new HeadlessTestHarness(interop);
            RichStubPlayer? activePlayer = null;
            var factory = new TrackingPlayerFactory(() =>
            {
                activePlayer = new RichStubPlayer(false, null, TimeSpan.Zero);
                return activePlayer;
            });

            await using var controller = new MediaViewController
            {
                AutoPlay = false,
                PresentationMode = MediaVideoPresentationMode.GpuComposition,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            MediaPlaybackError? receivedError = null;
            controller.PlaybackError += (_, args) => receivedError = args.Error;

            harness.Mount(new MediaView { Controller = controller, Width = 320, Height = 180 });
            harness.Pump();

            await controller.StartAsync();
            harness.Pump();

            Assert.Equal(MediaVideoPresentationMode.GpuComposition, controller.EffectivePresentationMode);
            Assert.Same(interop, fakeGpuOutput.AttachedInterop);

            // Simulate surface/device resource invalidation: forwarded to GPU output without context loss.
            interop.SimulateResourcesInvalidated();
            harness.Pump();
            Assert.Equal(1, fakeGpuOutput.ResourcesInvalidatedCount);
            Assert.Equal(MediaVideoPresentationMode.GpuComposition, controller.EffectivePresentationMode);

            // Simulate GPU context lost: emits GpuCompositionFailed and falls back cleanly to SoftwareBitmap.
            interop.SimulateContextLost();
            harness.Pump();
            Assert.Equal(1, fakeGpuOutput.ContextLostCount);
            Assert.NotNull(receivedError);
            Assert.Equal("GpuCompositionFailed", receivedError!.Code);
            Assert.Equal(MediaVideoPresentationMode.SoftwareBitmap, controller.EffectivePresentationMode);

            await controller.DisposeAsync();
        }
        finally
        {
            AwAuiPlatformMediaOutputRegistry.UnregisterFactory(platformKey);
            if (originalPresent)
            {
                // Re-register built-ins via reflection reset isn't needed; re-register Windows/Linux cleanly.
                if (OperatingSystem.IsWindows())
                {
                    AwAuiPlatformMediaOutputRegistry.RegisterFactory(
                        platformKey,
                        static () => new AwAuiPlatformMediaOutputs(
                            new Rendering.Windows.WindowsD3D11GpuCompositionOutput(),
                            static () => new Rendering.Windows.WindowsD3D11NativeSurfaceOutput()),
                        replaceExisting: true);
                }
                else if (OperatingSystem.IsLinux())
                {
                    AwAuiPlatformMediaOutputRegistry.RegisterFactory(
                        platformKey,
                        static () => new AwAuiPlatformMediaOutputs(
                            new Rendering.Linux.LinuxDmaBufGpuCompositionOutput(),
                            static () => new Rendering.Linux.LinuxX11NativeSurfaceOutput()),
                        replaceExisting: true);
                }
            }
        }
    }

    [Fact]
    public async Task MediaView_NativeSurface_WithOverlayOrRotation_FallsBackToComposited_AndAppliesTransform()
    {
        var platformKey = AwAuiPlatformMediaOutputRegistry.GetCurrentPlatformKey() ?? "Windows";
        AwAuiPlatformMediaOutputRegistry.RegisterFactory(
            platformKey,
            () => new AwAuiPlatformMediaOutputs(new FakeHeadlessGpuCompositionOutput(), static () => new FakeNativeSurfaceOutput()),
            replaceExisting: true);

        try
        {
            var interop = new HeadlessGpuInteropFeature();
            using var harness = new HeadlessTestHarness(interop);
            var factory = new TrackingPlayerFactory();
            await using var controller = new MediaViewController
            {
                AutoPlay = false,
                PresentationMode = MediaVideoPresentationMode.NativeSurface,
                PlayerFactory = factory,
                Source = MediaSource.Parse("rtsp://127.0.0.1/live")
            };

            var overlayState = new State<Node?>(new Div { Id = "hud-overlay" });
            harness.Mount(new ReactiveHostComponent(() => new MediaView
            {
                Controller = controller,
                Overlay = overlayState.Value,
                Width = 320,
                Height = 180
            }));
            harness.Pump();

            // With Overlay present, NativeSurface falls back to GpuComposition so the overlay renders cleanly.
            await controller.StartAsync();
            harness.Pump();
            Assert.Equal(MediaVideoPresentationMode.GpuComposition, controller.EffectivePresentationMode);
            Assert.Contains("overlay", controller.PresentationDiagnostics, StringComparison.OrdinalIgnoreCase);

            // Clearing Overlay allows NativeSurface to engage.
            overlayState.Value = null;
            harness.Pump();
            Assert.Equal(MediaVideoPresentationMode.NativeSurface, controller.EffectivePresentationMode);
            Assert.NotNull(harness.FindElement<NativeViewHostElement>());

            // Enabling rotation/mirroring while in NativeSurface falls back to GpuComposition automatically.
            controller.VideoRotation = MediaVideoRotation.Degrees90;
            controller.IsMirrored = true;
            harness.Pump();
            Assert.Equal(MediaVideoPresentationMode.GpuComposition, controller.EffectivePresentationMode);
            Assert.Contains("rotation/mirroring", controller.PresentationDiagnostics, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(90, controller.EffectiveRotationDegrees);
            Assert.True(controller.EffectiveIsMirrored);

            await controller.DisposeAsync();
        }
        finally
        {
            AwAuiPlatformMediaOutputRegistry.UnregisterFactory(platformKey);
            if (OperatingSystem.IsWindows())
            {
                AwAuiPlatformMediaOutputRegistry.RegisterFactory(
                    platformKey,
                    static () => new AwAuiPlatformMediaOutputs(
                        new Rendering.Windows.WindowsD3D11GpuCompositionOutput(),
                        static () => new Rendering.Windows.WindowsD3D11NativeSurfaceOutput()),
                    replaceExisting: true);
            }
            else if (OperatingSystem.IsLinux())
            {
                AwAuiPlatformMediaOutputRegistry.RegisterFactory(
                    platformKey,
                    static () => new AwAuiPlatformMediaOutputs(
                        new Rendering.Linux.LinuxDmaBufGpuCompositionOutput(),
                        static () => new Rendering.Linux.LinuxX11NativeSurfaceOutput()),
                    replaceExisting: true);
            }
        }
    }

    [Fact]
    public async Task MediaView_Completed_Looping_Snapshot_Recording_AndSharedRefreshScheduler()
    {
        using var harness = new HeadlessTestHarness();
        var vodPlayer = new RichStubPlayer(
            canChangePlaybackRate: true,
            duration: TimeSpan.FromSeconds(10),
            position: TimeSpan.FromSeconds(5),
            streamInfo: new MediaStreamInfo(1920, 1080, 30d, "hevc", "opus", 48000, 2, VideoRotationDegrees: 0));
        await using var controller1 = new MediaViewController
        {
            AutoPlay = false,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            PlayerFactory = new TrackingPlayerFactory(() => vodPlayer),
            Source = MediaSource.Parse("file:///c:/sample.mp4"),
            IsLooping = true
        };
        await using var controller2 = new MediaViewController
        {
            AutoPlay = false,
            PresentationMode = MediaVideoPresentationMode.SoftwareBitmap,
            PlayerFactory = new TrackingPlayerFactory(),
            Source = MediaSource.Parse("rtsp://127.0.0.1/live")
        };

        var completedCount = 0;
        controller1.PlaybackCompleted += (_, _) => completedCount++;

        harness.Mount(new Div
        {
            Children =
            [
                new MediaView { Controller = controller1, Width = 320, Height = 180 },
                new MediaView { Controller = controller2, Width = 320, Height = 180 }
            ]
        });
        harness.Pump();

        await controller1.StartAsync();
        await controller2.StartAsync();
        harness.Pump();

        Assert.Equal(2, MediaViewRefreshScheduler.ActiveSubscriberCount);
        Assert.True(MediaViewRefreshScheduler.IsRunning);
        Assert.Equal(1920, controller1.NaturalVideoWidth);
        Assert.Equal(1080, controller1.NaturalVideoHeight);
        Assert.Equal("hevc", controller1.StreamInfo.VideoCodec);
        Assert.True(vodPlayer.IsLooping);

        // Snapshot & Recording pass-through.
        var snapshot = await controller1.CaptureSnapshotAsync();
        Assert.NotNull(snapshot);
        Assert.Equal(4, snapshot!.Width);

        await controller1.StartRecordingAsync(new MediaRecordingOptions
        {
            OutputPath = Path.Combine(Path.GetTempPath(), "awaui-test.mp4")
        });
        Assert.True(controller1.IsRecording);
        var stats = await controller1.StopRecordingAsync();
        Assert.False(controller1.IsRecording);
        Assert.Equal(1234, stats.BytesWritten);

        // Completed event & replay without recreating player.
        vodPlayer.EmitCompleted();
        harness.Pump();
        Assert.Equal(MediaPlaybackState.Completed, controller1.State);
        Assert.Equal(1, completedCount);

        await controller1.StartAsync();
        harness.Pump();
        Assert.Equal(MediaPlaybackState.Playing, controller1.State);
        Assert.Equal(2, vodPlayer.PlayCallCount);

        await controller1.DisposeAsync();
        await controller2.DisposeAsync();
        harness.Pump();

        Assert.Equal(0, MediaViewRefreshScheduler.ActiveSubscriberCount);
        Assert.False(MediaViewRefreshScheduler.IsRunning);
    }

    [Fact]
    public void DemoMainPage_AwauiMarkup_MountsAndRendersCleanlyInHeadlessHost()
    {
        using var harness = new HeadlessTestHarness();
        harness.Mount(new MainPage());
        harness.Pump();

        var gpuViewport = harness.FindElement<GpuViewportElement>();
        Assert.NotNull(gpuViewport);
    }

    // ------------------------------------------------------------ Test harness & fakes

    private sealed class HeadlessTestHarness : IDisposable
    {
        private readonly HeadlessPlatform _platform;
        private readonly HeadlessWindow _window;
        private readonly RenderBackend _backend;
        private readonly UIHost _host;

        public HeadlessTestHarness(HeadlessGpuInteropFeature? interop = null)
        {
            _platform = new HeadlessPlatform { DefaultScale = 1.0 };
            _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Size = new Size(800, 600) });
            _backend = interop is not null
                ? new GpuInteropRenderBackend(interop)
                : new SoftwareRenderBackend();
            _host = new UIHost(_window, _backend, new TestTextEngine(), _platform.Dispatcher)
            {
                PlatformBackend = _platform
            };
        }

        public UIRoot Root => _host.Root;

        public void Mount(Node root)
        {
            _host.Mount(root);
            Pump();
        }

        public void Pump()
        {
            for (var i = 0; i < 8; i++)
            {
                _platform.RunFrame();
                _host.Root.RunFrame();
                _platform.RunFrame();
            }
        }

        public T? FindElement<T>() where T : Element => FindRecursive<T>(_host.Root.RootElement);

        private static T? FindRecursive<T>(Element current) where T : Element
        {
            if (current is T match)
            {
                return match;
            }

            foreach (var child in current.Children)
            {
                var found = FindRecursive<T>(child);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        public void Dispose()
        {
            _host.Dispose();
            _backend.Dispose();
        }
    }

    private sealed class GpuInteropRenderBackend(HeadlessGpuInteropFeature interop) : RenderBackend
    {
        private readonly SoftwareRenderBackend _inner = new();

        public override string Name => "HeadlessGpu";
        public override BackendCapabilities Capabilities => _inner.Capabilities | BackendCapabilities.Gpu;
        public override RenderTarget CreateRenderTarget(NativeSurface surface) => _inner.CreateRenderTarget(surface);
        public override RenderTarget CreateOffscreenTarget(PixelSize size, double scale) => _inner.CreateOffscreenTarget(size, scale);
        public override T? GetFeature<T>() where T : class => interop as T ?? _inner.GetFeature<T>();

        public override void Dispose()
        {
            _inner.Dispose();
            base.Dispose();
        }
    }

    private sealed class ReactiveHostComponent(Func<Node> render) : Component
    {
        protected override Node Build() => render();
    }

    private sealed class FakeHeadlessGpuCompositionOutput : IAwAuiGpuCompositionMediaOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.D3D11Texture;
        public MediaVideoStretch Stretch { get; set; } = MediaVideoStretch.Uniform;
        public GpuInteropFeature? AttachedInterop { get; private set; }
        public int ResourcesInvalidatedCount { get; private set; }
        public int ContextLostCount { get; private set; }

        public event EventHandler? FramePresented;
        public event Action<object?, MediaPresentationFailure>? PresentationFailed;

        public bool IsSupported(GpuInteropFeature? interop) => interop is { IsAvailable: true };

        public void AttachGpuViewport(
            GpuViewportElement element,
            GpuSurface surface,
            GpuInteropFeature? interop,
            PixelSize pixelSize,
            IDispatcher? dispatcher)
        {
            AttachedInterop = interop;
        }

        public void UpdateViewportSize(PixelSize pixelSize) { }

        public void OnResourcesInvalidated() => ResourcesInvalidatedCount++;

        public void OnContextLost()
        {
            ContextLostCount++;
            PresentationFailed?.Invoke(
                this,
                new MediaPresentationFailure(
                    new GpuInteropException("Simulated GPU context lost"),
                    ConsecutiveFailureCount: 1,
                    RequiresSoftwareFallback: true)
                {
                    FailedMode = MediaVideoPresentationMode.GpuComposition
                });
        }

        public void DetachGpuViewport() => AttachedInterop = null;
        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
            storageKind == MediaFrameStorageKind.D3D11Texture;
        public bool TryPresent(IMediaFrameLease frame)
        {
            FramePresented?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public void Clear() { }
        public ValueTask ReleaseResourcesAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeNativeSurfaceOutput : IAwAuiNativeSurfaceMediaOutput
    {
        public MediaFrameStorageKind PreferredFrameStorage => MediaFrameStorageKind.D3D11Texture;
        public MediaVideoStretch Stretch { get; set; } = MediaVideoStretch.Uniform;
        public NativeViewHandle NativeHandle { get; private set; }

        public event EventHandler? FramePresented;
        public event Action<object?, MediaPresentationFailure>? PresentationFailed;
        public event Action<NativeViewHandle>? NativeHandleChanged;

        public bool CanAttachHost(UIHost host) => true;

        public void AttachHost(NativeViewHostElement element, UIHost host, IDispatcher? dispatcher)
        {
            NativeHandle = new NativeViewHandle(0x1234, "fake-native");
            NativeHandleChanged?.Invoke(NativeHandle);
        }

        public void DetachHost(NativeViewHostElement element)
        {
            NativeHandle = NativeViewHandle.Empty;
            NativeHandleChanged?.Invoke(NativeHandle);
        }

        public bool Supports(MediaFrameStorageKind storageKind, MediaPixelFormat pixelFormat) =>
            storageKind == MediaFrameStorageKind.D3D11Texture;

        public bool TryPresent(IMediaFrameLease frame)
        {
            FramePresented?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public void Clear()
        {
            _ = PresentationFailed;
        }

        public ValueTask ReleaseResourcesAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackingPlayerFactory(Func<IMediaPlayer>? factory = null) : IMediaPlayerFactory
    {
        public int CreateCount { get; private set; }

        public IMediaPlayer Create()
        {
            CreateCount++;
            return factory?.Invoke() ?? new RichStubPlayer(false, null, TimeSpan.Zero);
        }
    }

    private sealed class RichStubPlayer(
        bool canChangePlaybackRate,
        TimeSpan? duration,
        TimeSpan position,
        MediaStreamInfo? streamInfo = null) : IMediaPlayer
    {
        private bool _isRecording;

        public MediaSource? Source { get; private set; }
        public MediaOpenOptions Options { get; private set; } = new();
        public MediaPlaybackState State { get; private set; } = MediaPlaybackState.Idle;
        public MediaCapabilities Capabilities => new(
            IsLive: !duration.HasValue,
            CanPause: true,
            CanSeek: duration.HasValue,
            CanChangePlaybackRate: canChangePlaybackRate,
            CanCaptureSnapshots: true)
        {
            CanRecord = true
        };
        public MediaDiagnostics Diagnostics => MediaDiagnostics.Empty;
        public MediaStreamInfo StreamInfo => streamInfo ?? MediaStreamInfo.Empty;
        public bool IsRecording => _isRecording;
        public MediaRecordingStatistics RecordingStatistics => _isRecording
            ? new MediaRecordingStatistics(true, "test.mp4", TimeSpan.FromSeconds(1), 1234, 10, 10)
            : MediaRecordingStatistics.Empty;
        public double PlaybackRate { get; set; } = 1d;
        public bool IsLooping { get; set; }
        public double Volume { get; set; } = 1d;
        public bool IsMuted { get; set; }
        public IMediaVideoOutput? VideoOutput { get; set; }
        public TimeSpan Position => position;
        public TimeSpan? Duration => duration;
        public int PlayCallCount { get; private set; }

        public event EventHandler<MediaPlaybackStateChangedEventArgs>? StateChanged;
        public event EventHandler<MediaPlaybackErrorEventArgs>? Error;
        public event EventHandler<MediaVideoFrame>? FrameReceived;

        public ValueTask OpenAsync(MediaSource source, MediaOpenOptions? options = null, CancellationToken cancellationToken = default)
        {
            Source = source;
            Options = options ?? new MediaOpenOptions();
            SetState(MediaPlaybackState.Opening);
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

        public ValueTask SeekAsync(TimeSpan newPosition, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<MediaSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<MediaSnapshot?>(new MediaSnapshot(
                new byte[4 * 2 * 4],
                4,
                2,
                16,
                MediaPixelFormat.Bgra32,
                DateTimeOffset.UtcNow));

        public ValueTask StartRecordingAsync(MediaRecordingOptions options, CancellationToken cancellationToken = default)
        {
            _isRecording = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<MediaRecordingStatistics> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            _isRecording = false;
            return ValueTask.FromResult(new MediaRecordingStatistics(false, "test.mp4", TimeSpan.FromSeconds(1), 1234, 10, 10));
        }

        public void EmitCompleted() => SetState(MediaPlaybackState.Completed);

        public ValueTask DisposeAsync()
        {
            _ = Error;
            _ = FrameReceived;
            return ValueTask.CompletedTask;
        }

        private void SetState(MediaPlaybackState next)
        {
            var prev = State;
            if (prev == next)
            {
                return;
            }

            State = next;
            StateChanged?.Invoke(this, new MediaPlaybackStateChangedEventArgs(prev, next));
        }
    }

    private sealed unsafe class TestCpuBgraFrameLease : IMediaFrameLease
    {
        private readonly IntPtr _buffer;
        private readonly int _stride;
        private readonly int _size;
        private bool _disposed;

        public TestCpuBgraFrameLease(int width, int height, byte b, byte g, byte r, byte a)
        {
            Width = width;
            Height = height;
            _stride = width * 4;
            _size = _stride * height;
            _buffer = Marshal.AllocHGlobal(_size);
            var span = new Span<byte>((void*)_buffer, _size);
            for (var i = 0; i < span.Length; i += 4)
            {
                span[i] = b;
                span[i + 1] = g;
                span[i + 2] = r;
                span[i + 3] = a;
            }
        }

        public long Sequence => 1;
        public int Width { get; }
        public int Height { get; }
        public TimeSpan Timestamp => TimeSpan.Zero;
        public MediaPixelFormat PixelFormat => MediaPixelFormat.Bgra32;
        public MediaFrameStorageKind StorageKind => MediaFrameStorageKind.CpuMemory;

        public bool TryGetCpuBuffer(out MediaCpuFrameBuffer buffer)
        {
            if (_disposed)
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

        public bool TryGetDmaBuf(out MediaDmaBufFrameBuffer dmaBuf)
        {
            dmaBuf = default;
            return false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Marshal.FreeHGlobal(_buffer);
        }
    }
}
