using System.ComponentModel;
using System.Windows;
using FrameFlux;
using FrameFlux.Capture;
using FrameFlux.FFmpeg;
using FrameFlux.WebRtc;
using Microsoft.Win32;

namespace FrameFlux.Demo.Wpf;

public partial class MainWindow : Window
{
    private static readonly IMediaPlayerFactory FfmpegPlayerFactory = new FfmpegMediaPlayerFactory();
    private static readonly IMediaPlayerFactory WebRtcPlayerFactory = WebRtcMediaPlayerFactory.Instance;
    private static readonly IMediaPlayerFactory CapturePlayerFactory = CaptureMediaPlayerFactory.Instance;
    private static readonly IMediaPlayerFactory AutoRoutingPlayerFactory = new RoutingMediaPlayerFactory(
        fallbackFactory: FfmpegPlayerFactory,
        new MediaPlayerRoute(CaptureSource.IsCaptureSource, CapturePlayerFactory),
        new MediaPlayerRoute(WebRtcSource.IsWebRtcSource, WebRtcPlayerFactory));

    private sealed record CameraChoice(MediaCaptureDeviceInfo? Device, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record AudioInputChoice(CaptureAudioMode Mode, string? DeviceId, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly System.Windows.Media.Stretch[] StretchCycle =
    [
        System.Windows.Media.Stretch.Uniform,
        System.Windows.Media.Stretch.UniformToFill,
        System.Windows.Media.Stretch.Fill,
        System.Windows.Media.Stretch.None
    ];
    private static readonly System.Windows.Media.Brush IdleIndicatorBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6B, 0x72, 0x80));
    private static readonly System.Windows.Media.Brush NativeIndicatorBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly System.Windows.Media.Brush GpuIndicatorBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x82, 0xF6));
    private static readonly System.Windows.Media.Brush SoftwareIndicatorBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));

    private bool _configuringPlaybackModes;
    private readonly DependencyPropertyDescriptor _hardwareDiagnosticsDescriptor;
    private readonly DependencyPropertyDescriptor _decoderDiagnosticsDescriptor;
    private readonly DependencyPropertyDescriptor _presentationDiagnosticsDescriptor;
    private readonly DependencyPropertyDescriptor _isMutedDescriptor;
    private readonly DependencyPropertyDescriptor _stretchDescriptor;
    private readonly DependencyPropertyDescriptor _positionDescriptor;
    private readonly DependencyPropertyDescriptor _durationDescriptor;
    private readonly DependencyPropertyDescriptor _capabilitiesDescriptor;

    public MainWindow()
    {
        InitializeComponent();
        InitializePlaybackControls();
        Player.PlayerFactory = AutoRoutingPlayerFactory;
        BackendComboBox.ItemsSource = new[] { "Auto", "Media (FFmpeg)", "WebRTC", "USB Capture" };
        BackendComboBox.SelectedIndex = 0;
        _hardwareDiagnosticsDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.IsHardwareVideoDecodingActiveProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _decoderDiagnosticsDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.VideoDecoderDiagnosticsProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _presentationDiagnosticsDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.PresentationDiagnosticsProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _isMutedDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.IsMutedProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _stretchDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.StretchProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _positionDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.PositionProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _durationDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.DurationProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _capabilitiesDescriptor = DependencyPropertyDescriptor.FromProperty(
            FrameFlux.Wpf.MediaView.CapabilitiesProperty,
            typeof(FrameFlux.Wpf.MediaView))!;
        _hardwareDiagnosticsDescriptor.AddValueChanged(Player, Player_DiagnosticsChanged);
        _decoderDiagnosticsDescriptor.AddValueChanged(Player, Player_DiagnosticsChanged);
        _presentationDiagnosticsDescriptor.AddValueChanged(Player, Player_DiagnosticsChanged);
        _isMutedDescriptor.AddValueChanged(Player, Player_DiagnosticsChanged);
        _stretchDescriptor.AddValueChanged(Player, Player_DiagnosticsChanged);
        _positionDescriptor.AddValueChanged(Player, Player_TimelineChanged);
        _durationDescriptor.AddValueChanged(Player, Player_TimelineChanged);
        _capabilitiesDescriptor.AddValueChanged(Player, Player_TimelineChanged);
        var options = new MediaOpenOptions
        {
            Network = new MediaNetworkOptions
            {
                LatencyMode = MediaLatencyMode.Low,
                Transport = MediaTransport.Tcp
            },
            Video = new MediaVideoOptions
            {
                DecodingPolicy = MediaVideoDecodingPolicy.HardwareRequired
            }
        };
        Player.OpenOptions = options;
        Player.PresentationMode = MediaVideoPresentationMode.GpuComposition;
        _configuringPlaybackModes = true;
        HardwareModeComboBox.ItemsSource =
            Enum.GetValues<MediaVideoDecodingPolicy>();
        RenderModeComboBox.ItemsSource =
            Enum.GetValues<MediaVideoPresentationMode>();
        HardwareModeComboBox.SelectedItem = options.Video.DecodingPolicy;
        RenderModeComboBox.SelectedItem = Player.PresentationMode;
        _configuringPlaybackModes = false;
        RefreshCaptureDevices();
    }

    private void RefreshCaptureDevices()
    {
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
    }

    private void RefreshCamerasButton_Click(object sender, RoutedEventArgs e) =>
        RefreshCaptureDevices();

    private async void OpenCameraButton_Click(object sender, RoutedEventArgs e)
    {
        if (CameraComboBox.SelectedItem is not CameraChoice { Device: { } device })
        {
            StatusTextBlock.Text = "No USB camera detected. Connect a camera and click Refresh.";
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
            StatusTextBlock.Text = exception.Message;
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (Player.State == MediaPlaybackState.Playing)
        {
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
            await StartSourceAsync(MediaSource.Parse(SourceTextBox.Text));
        }
        catch (Exception exception)
        {
            StatusTextBlock.Text = exception.Message;
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
    }

    private async void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        SetSourceCommandsEnabled(false);
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "Open media file",
                Filter = "Video files|*.mp4;*.mkv;*.mov;*.avi;*.webm|All files|*.*",
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            SourceTextBox.Text = dialog.FileName;
            await StartSourceAsync(MediaSource.FromFile(dialog.FileName));
        }
        catch (Exception exception)
        {
            StatusTextBlock.Text = exception.Message;
        }
        finally
        {
            SetSourceCommandsEnabled(true);
        }
    }

    private async Task StartSourceAsync(MediaSource source)
    {
        await Player.StopAsync();
        var isCapture = CaptureSource.IsCaptureSource(source);
        Player.PlayerFactory = BackendComboBox.SelectedIndex switch
        {
            1 => FfmpegPlayerFactory,
            2 => WebRtcPlayerFactory,
            3 => CapturePlayerFactory,
            _ => AutoRoutingPlayerFactory
        };
        Player.Source = source;
        var isSeekable = !isCapture && !WebRtcSource.IsWebRtcSource(source) && (source.Uri.IsFile ||
            (source.Uri.Scheme is "http" or "https" &&
             ConventionalMediaExtensions.Contains(System.IO.Path.GetExtension(source.Uri.AbsolutePath)) &&
             !source.Uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)));
        SourceKindTextBlock.Text = isCapture ? "USB" : (source.Uri.IsFile ? "FILE" : (isSeekable ? "VOD" : "STREAM"));
        SourceKindIndicator.Background = isSeekable
            ? System.Windows.Media.Brushes.Gray
            : System.Windows.Media.Brushes.Red;
        StatusTextBlock.Text = isCapture ? "Opening USB device" : (isSeekable ? "Opening media" : "Opening stream");

        var targetLatency = isSeekable ? MediaLatencyMode.Default : MediaLatencyMode.Low;
        if (Player.OpenOptions.Network.LatencyMode != targetLatency)
        {
            Player.OpenOptions = Player.OpenOptions with
            {
                Network = Player.OpenOptions.Network with
                {
                    LatencyMode = targetLatency
                }
            };
        }

        await Player.StartAsync();
    }

    private static readonly HashSet<string> ConventionalMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4",
        ".mkv",
        ".mov",
        ".avi",
        ".webm",
        ".flv",
        ".ts",
        ".m3u8",
        ".mpd",
        ".m4v",
        ".wmv",
        ".mp3",
        ".aac",
        ".wav",
        ".ogg",
        ".flac"
    };

    private void SetSourceCommandsEnabled(bool enabled)
    {
        OpenFileButton.IsEnabled = enabled;
        OpenCameraButton.IsEnabled = enabled;
        RefreshCamerasButton.IsEnabled = enabled;
        StartButton.IsEnabled = enabled;
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e) => await Player.StopAsync();

    private void PlaybackMode_SelectionChanged(
        object sender,
        System.Windows.Controls.SelectionChangedEventArgs e)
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

    private void OverlayCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (VideoOverlay is null)
        {
            return;
        }

        VideoOverlay.Visibility = OverlayCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OverlayMuteButton_Click(object sender, RoutedEventArgs e) =>
        Player.IsMuted = !Player.IsMuted;

    private void OverlayStretchButton_Click(object sender, RoutedEventArgs e)
    {
        var currentIndex = Array.IndexOf(StretchCycle, Player.Stretch);
        Player.Stretch = StretchCycle[(currentIndex + 1) % StretchCycle.Length];
    }

    private void Player_PlaybackStateChanged(object? sender, MediaPlaybackStateChangedEventArgs eventArgs)
    {
        RefreshPlaybackStatus(eventArgs.NewState);
        RefreshTimeline();
    }

    private void Player_TimelineChanged(object? sender, EventArgs eventArgs) =>
        RefreshTimeline();

    private void Player_DiagnosticsChanged(object? sender, EventArgs eventArgs) =>
        RefreshPlaybackStatus(Player.State);

    private void RefreshPlaybackStatus(MediaPlaybackState state)
    {
        var presentation = Player.PresentationDiagnostics;
        var stream = Player.StreamInfo;
        var streamSummary = stream.VideoWidth > 0
            ? $" | {stream.VideoWidth}x{stream.VideoHeight}" +
              (stream.VideoFrameRate > 0 ? $"@{stream.VideoFrameRate:F1}fps" : string.Empty) +
              (string.IsNullOrEmpty(stream.VideoCodec) ? string.Empty : $" ({stream.VideoCodec})")
            : string.Empty;
        StatusTextBlock.Text =
            $"State: {state}{streamSummary} | Presentation: {presentation} | HW decode: {Player.IsHardwareVideoDecodingActive} | Decoder: {Player.VideoDecoderDiagnostics}";
        OverlayModeTextBlock.Text = Player.EffectivePresentationMode is null
            ? $"{state} · Overlay Ready"
            : presentation;
        OverlayModeIndicator.Background = Player.EffectivePresentationMode switch
        {
            MediaVideoPresentationMode.NativeSurface => NativeIndicatorBrush,
            MediaVideoPresentationMode.GpuComposition => GpuIndicatorBrush,
            MediaVideoPresentationMode.SoftwareBitmap => SoftwareIndicatorBrush,
            _ => IdleIndicatorBrush
        };
        OverlayMuteButton.Content = Player.IsMuted ? "Unmute" : "Mute";
        OverlayStretchButton.Content = Player.Stretch.ToString();
    }

    private void Player_PlaybackError(object? sender, MediaPlaybackErrorEventArgs eventArgs) =>
        StatusTextBlock.Text = $"{eventArgs.Error.Code}: {eventArgs.Error.Message}";

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _hardwareDiagnosticsDescriptor.RemoveValueChanged(Player, Player_DiagnosticsChanged);
        _decoderDiagnosticsDescriptor.RemoveValueChanged(Player, Player_DiagnosticsChanged);
        _presentationDiagnosticsDescriptor.RemoveValueChanged(Player, Player_DiagnosticsChanged);
        _isMutedDescriptor.RemoveValueChanged(Player, Player_DiagnosticsChanged);
        _stretchDescriptor.RemoveValueChanged(Player, Player_DiagnosticsChanged);
        _positionDescriptor.RemoveValueChanged(Player, Player_TimelineChanged);
        _durationDescriptor.RemoveValueChanged(Player, Player_TimelineChanged);
        _capabilitiesDescriptor.RemoveValueChanged(Player, Player_TimelineChanged);
        await Player.DisposeAsync();
    }
}
