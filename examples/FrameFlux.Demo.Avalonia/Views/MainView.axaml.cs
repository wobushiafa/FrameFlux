using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FrameFlux.Avalonia;
#if !ANDROID
using FrameFlux.Capture;
#endif
using FrameFlux.FFmpeg;
using FrameFlux.WebRtc;

namespace FrameFlux.Demo.Avalonia.Views;

public sealed partial class MainView : UserControl
{
    private static readonly IMediaPlayerFactory FfmpegPlayerFactory = new FfmpegMediaPlayerFactory();
    private static readonly IMediaPlayerFactory WebRtcPlayerFactory = WebRtcMediaPlayerFactory.Instance;
#if !ANDROID
    private static readonly IMediaPlayerFactory CapturePlayerFactory = CaptureMediaPlayerFactory.Instance;
    private static readonly IMediaPlayerFactory AutoRoutingPlayerFactory = new RoutingMediaPlayerFactory(
        fallbackFactory: FfmpegPlayerFactory,
        new MediaPlayerRoute(CaptureSource.IsCaptureSource, CapturePlayerFactory),
        new MediaPlayerRoute(WebRtcSource.IsWebRtcSource, WebRtcPlayerFactory));
#else
    private static readonly IMediaPlayerFactory AutoRoutingPlayerFactory = new RoutingMediaPlayerFactory(
        fallbackFactory: FfmpegPlayerFactory,
        new MediaPlayerRoute(WebRtcSource.IsWebRtcSource, WebRtcPlayerFactory));
#endif
    private static readonly IBrush IdleBrush = new SolidColorBrush(Color.Parse("#6B7280"));
    private static readonly IBrush ActiveBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#3B82F6"));
    private static readonly IBrush BusyBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#EF4444"));
    private static readonly Stretch[] StretchCycle =
    [
        Stretch.Uniform,
        Stretch.UniformToFill,
        Stretch.Fill,
        Stretch.None
    ];
    private bool _configuringPlaybackModes;
    private string? _temporaryMediaPath;

#if !ANDROID
    private sealed record CameraChoice(MediaCaptureDeviceInfo? Device, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record AudioInputChoice(CaptureAudioMode Mode, string? DeviceId, string Label)
    {
        public override string ToString() => Label;
    }
#endif

    public MainView()
    {
        InitializeComponent();
        InitializePlaybackControls();
        Player.PlayerFactory = AutoRoutingPlayerFactory;
#if !ANDROID
        BackendComboBox.ItemsSource = new[] { "Auto", "Media (FFmpeg)", "WebRTC", "USB Capture" };
#else
        BackendComboBox.ItemsSource = new[] { "Auto", "Media (FFmpeg)", "WebRTC" };
#endif
        BackendComboBox.SelectedIndex = 0;
        Player.PropertyChanged += Player_OnPropertyChanged;
        var options = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                LatencyMode = MediaLatencyMode.Default,
                Transport = MediaTransport.Tcp,
                ReadTimeout = TimeSpan.FromSeconds(20),
                InitialBufferDuration=TimeSpan.FromSeconds(3)
            },
            Video = new MediaVideoOptions
            {
                DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred
            },
            Audio = new MediaAudioOptions
            {
                GainDecibels = 0d,
                BufferDuration = TimeSpan.FromMilliseconds(500)
            }
        };
        Player.OpenOptions = options;
        Player.PresentationMode = MediaVideoPresentationMode.Automatic;
        _configuringPlaybackModes = true;
        HardwareModeComboBox.ItemsSource =
            Enum.GetValues<MediaVideoDecodingPolicy>();
        RenderModeComboBox.ItemsSource =
            Enum.GetValues<MediaVideoPresentationMode>();
        HardwareModeComboBox.SelectedItem = options.Video.DecodingPolicy;
        RenderModeComboBox.SelectedItem = Player.PresentationMode;
        _configuringPlaybackModes = false;

        var supportsLocalCapture = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
        UsbCapturePanel.IsVisible = supportsLocalCapture;
        if (supportsLocalCapture)
        {
            RefreshCaptureDevices();
        }

        Loaded += MainView_OnLoaded;
    }

    private async void MainView_OnLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= MainView_OnLoaded;
        var args = Environment.GetCommandLineArgs();
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--source", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                var rawSource = args[i + 1];
                SourceTextBox.Text = rawSource;
                try
                {
                    await StartSourceAsync(MediaSource.Parse(rawSource));
                }
                catch (Exception exception)
                {
                    SetStatus(exception.Message, ErrorBrush);
                }
                break;
            }
        }
    }

    private void RefreshCaptureDevices()
    {
#if !ANDROID
        var videoDevices = MediaCaptureDevices.GetVideoDevices(includeFormats: false);
        var cameraChoices = videoDevices.Count > 0
            ? videoDevices.Select(d => new CameraChoice(d, d.UniqueDisplayName)).ToList()
            : [new CameraChoice(null, "(No USB camera found)")];
        CameraComboBox.ItemsSource = cameraChoices;
        CameraComboBox.SelectedIndex = 0;

        var audioChoices = new List<AudioInputChoice>
        {
            new(CaptureAudioMode.AutoPaired, null, "Auto (Paired USB)"),
            new(CaptureAudioMode.Disabled, null, "Disabled (Video Only)"),
            new(CaptureAudioMode.DefaultSystemInput, null, "Default Mic")
        };
        foreach (var audio in MediaCaptureDevices.GetAudioDevices())
        {
            audioChoices.Add(new AudioInputChoice(CaptureAudioMode.SpecificDevice, audio.DeviceId, audio.DisplayName));
        }

        AudioInputComboBox.ItemsSource = audioChoices;
        AudioInputComboBox.SelectedIndex = 0;
#endif
    }

    private void RefreshCamerasButton_OnClick(object? sender, RoutedEventArgs e) =>
        RefreshCaptureDevices();

    private async void OpenCameraButton_OnClick(object? sender, RoutedEventArgs e)
    {
#if !ANDROID
        if (CameraComboBox.SelectedItem is not CameraChoice { Device: { } device })
        {
            SetStatus("No USB camera detected. Connect a camera and click Refresh.", ErrorBrush);
            return;
        }

        var audioChoice = AudioInputComboBox.SelectedItem as AudioInputChoice ??
                          new AudioInputChoice(CaptureAudioMode.AutoPaired, null, "Auto");

        SetSourceCommandsEnabled(false);
        try
        {
            var source = CaptureSource.FromDeviceWithAudioMode(
                device,
                audioChoice.Mode,
                audioChoice.DeviceId);
            SourceTextBox.Text = source.Uri.ToString();
            await StartSourceAsync(source);
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, ErrorBrush);
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
#else
        await Task.CompletedTask;
#endif
    }

    private async void StartButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (Player.State == MediaPlaybackState.Playing)
        {
            if (!Player.Capabilities.CanPause)
            {
                return;
            }
            await Player.PauseAsync();
            return;
        }
        if (Player.State == MediaPlaybackState.Paused)
        {
            await Player.ResumeAsync();
            return;
        }

        SetSourceCommandsEnabled(false);
        try
        {
            var source = MediaSource.Parse(SourceTextBox.Text ?? string.Empty);
            await StartSourceAsync(source);
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, ErrorBrush);
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
    }

    private async void OpenFileButton_OnClick(object? sender, RoutedEventArgs e)
    {
        SetSourceCommandsEnabled(false);
        try
        {
            var topLevel = TopLevel.GetTopLevel(this) ??
                throw new InvalidOperationException("The file picker is unavailable.");
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Open media file",
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType("Video files")
                        {
                            Patterns = ["*.mp4", "*.mkv", "*.mov", "*.avi", "*.webm"],
                            MimeTypes = ["video/*"]
                        }
                    ]
                });
            var file = files.FirstOrDefault();
            if (file is null)
            {
                return;
            }

            var path = file.TryGetLocalPath();
            string? temporaryPath = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                temporaryPath = await CopyToTemporaryFileAsync(file);
                path = temporaryPath;
            }

            SourceTextBox.Text = path;
            await StartSourceAsync(MediaSource.FromFile(path), temporaryPath);
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, ErrorBrush);
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
    }

    private async Task StartSourceAsync(MediaSource source, string? temporaryPath = null)
    {
        await Player.StopAsync();
        Player.PlayerFactory = ResolvePlayerFactory(source);
        DeleteSupersededTemporaryFile(source);
        _temporaryMediaPath = temporaryPath ?? _temporaryMediaPath;
        Player.Source = source;
#if !ANDROID
        var isCapture = CaptureSource.IsCaptureSource(source);
#else
        var isCapture = false;
#endif
        SourceKindTextBlock.Text = isCapture ? "USB" : (source.Uri.IsFile ? "FILE" : "LIVE");
        SourceKindIndicator.Background = source.Uri.IsFile ? IdleBrush : ErrorBrush;
        SetStatus(isCapture ? "Opening USB device" : (source.Uri.IsFile ? "Opening file" : "Opening stream"), BusyBrush);
        await Player.StartAsync();
    }

    private IMediaPlayerFactory ResolvePlayerFactory(MediaSource source)
    {
        return BackendComboBox.SelectedIndex switch
        {
            1 => FfmpegPlayerFactory,
            2 => WebRtcPlayerFactory,
#if !ANDROID
            3 => CapturePlayerFactory,
#endif
            _ => AutoRoutingPlayerFactory
        };
    }

    private static async Task<string> CopyToTemporaryFileAsync(IStorageFile file)
    {
        var extension = Path.GetExtension(file.Name);
        var path = Path.Combine(
            Path.GetTempPath(),
            $"frameflux-demo-{Guid.NewGuid():N}{extension}");
        await using var input = await file.OpenReadAsync();
        await using var output = File.Create(path);
        await input.CopyToAsync(output);
        return path;
    }

    private void DeleteSupersededTemporaryFile(MediaSource source)
    {
        if (_temporaryMediaPath is null ||
            source.Uri.IsFile &&
            string.Equals(
                _temporaryMediaPath,
                source.Uri.LocalPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        File.Delete(_temporaryMediaPath);
        _temporaryMediaPath = null;
    }

    private void SetSourceCommandsEnabled(bool enabled)
    {
        OpenFileButton.IsEnabled = enabled;
        OpenCameraButton.IsEnabled = enabled;
        RefreshCamerasButton.IsEnabled = enabled;
        StartButton.IsEnabled = enabled;
    }

    private async void StopButton_OnClick(object? sender, RoutedEventArgs e)
    {
        await Player.StopAsync();
        SetStatus("Stopped", IdleBrush);
    }

    private void PlaybackMode_OnSelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (_configuringPlaybackModes ||
            HardwareModeComboBox.SelectedItem is not
                MediaVideoDecodingPolicy decodingPolicy ||
            RenderModeComboBox.SelectedItem is not
                MediaVideoPresentationMode presentationMode)
        {
            return;
        }

        Player.OpenOptions = Player.OpenOptions with
        {
            Video = Player.OpenOptions.Video with { DecodingPolicy = decodingPolicy }
        };
        Player.PresentationMode = presentationMode;
    }

    private void Player_OnPlaybackStateChanged(
        object? sender,
        MediaPlaybackStateChangedEventArgs e)
    {
        var brush = e.NewState switch
        {
            MediaPlaybackState.Playing => ActiveBrush,
            MediaPlaybackState.Opening or MediaPlaybackState.Reconnecting => BusyBrush,
            MediaPlaybackState.Faulted => ErrorBrush,
            _ => IdleBrush
        };
        RefreshPlaybackStatus(e.NewState, brush);
    }

    private void OverlayCheckBox_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (Player is null || VideoOverlay is null)
        {
            return;
        }

        Player.Overlay = OverlayCheckBox.IsChecked == true ? VideoOverlay : null;
    }

    private void OverlayMuteButton_OnClick(object? sender, RoutedEventArgs e) =>
        Player.IsMuted = !Player.IsMuted;

    private void OverlayStretchButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var currentIndex = Array.IndexOf(StretchCycle, Player.Stretch);
        var nextStretch = StretchCycle[(currentIndex + 1) % StretchCycle.Length];
        Player.Stretch = nextStretch;
        OverlayStretchButton.Content = nextStretch.ToString();
    }

    private void Player_OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == MediaView.PositionProperty ||
            e.Property == MediaView.DurationProperty ||
            e.Property == MediaView.CapabilitiesProperty ||
            e.Property == MediaView.StateProperty)
        {
            RefreshTimeline();
        }

        if (e.Property == MediaView.IsHardwareVideoDecodingActiveProperty ||
            e.Property == MediaView.VideoDecoderDiagnosticsProperty ||
            e.Property == MediaView.EffectivePresentationModeProperty ||
            e.Property == MediaView.PresentationDiagnosticsProperty ||
            e.Property == MediaView.IsMutedProperty ||
            e.Property == MediaView.StretchProperty)
        {
            RefreshPlaybackStatus(Player.State, GetStateBrush(Player.State));
        }
    }

    private void Player_OnPlaybackError(object? sender, MediaPlaybackErrorEventArgs e) =>
        SetStatus($"{e.Error.Code}: {e.Error.Message}", ErrorBrush);

    private void SetStatus(string text, IBrush brush)
    {
        StatusTextBlock.Text = text;
        StateIndicator.Background = brush;
    }

    private void RefreshPlaybackStatus(MediaPlaybackState state, IBrush brush)
    {
        var presentation = Player.PresentationDiagnostics;
        var stream = Player.StreamInfo;
        var streamSummary = stream.VideoWidth > 0
            ? $" | {stream.VideoWidth}x{stream.VideoHeight}" +
              (stream.VideoFrameRate > 0 ? $"@{stream.VideoFrameRate:F1}fps" : string.Empty) +
              (string.IsNullOrEmpty(stream.VideoCodec) ? string.Empty : $" ({stream.VideoCodec})")
            : string.Empty;
        SetStatus(
            $"{state}{streamSummary} | Presentation: {presentation} | HW decode: {Player.IsHardwareVideoDecodingActive} | Decoder: {Player.VideoDecoderDiagnostics}",
            brush);
        OverlayModeTextBlock.Text = Player.EffectivePresentationMode is null
            ? $"{state} · Overlay Ready"
            : presentation;
        OverlayModeIndicator.Background = Player.EffectivePresentationMode switch
        {
            MediaVideoPresentationMode.NativeSurface => ActiveBrush,
            MediaVideoPresentationMode.GpuComposition => AccentBrush,
            MediaVideoPresentationMode.SoftwareBitmap => BusyBrush,
            _ => IdleBrush
        };
        OverlayMuteButton.Content = Player.IsMuted ? "Unmute" : "Mute";
        OverlayStretchButton.Content = Player.Stretch.ToString();
    }

    private static IBrush GetStateBrush(MediaPlaybackState state) => state switch
    {
        MediaPlaybackState.Playing => ActiveBrush,
        MediaPlaybackState.Opening or MediaPlaybackState.Reconnecting => BusyBrush,
        MediaPlaybackState.Faulted => ErrorBrush,
        _ => IdleBrush
    };
}
