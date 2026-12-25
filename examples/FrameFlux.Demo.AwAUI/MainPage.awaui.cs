using AwAUI.UI;
using FrameFlux.AwAUI;
using FrameFlux.FFmpeg;
using FrameFlux.WebRtc;
#if !ANDROID
using FrameFlux.Capture;
#endif

namespace FrameFlux.Demo.AwAUI;

public partial class MainPage
{
    private readonly MediaViewController _controller = new();
    private readonly IMediaPlayerFactory _playerFactory;
    private readonly MediaOpenOptions _openOptions = new()
    {
        Network = new MediaNetworkOptions
        {
            Transport = MediaTransport.Automatic,
            LatencyMode = MediaLatencyMode.Default,
            Reconnect = new MediaReconnectOptions
            {
                IsEnabled = true,
                MaximumAttempts = 5,
                InitialDelay = TimeSpan.FromSeconds(1),
                MaximumDelay = TimeSpan.FromSeconds(5)
            }
        },
        Video = new MediaVideoOptions
        {
            DecodingPolicy = MediaVideoDecodingPolicy.HardwarePreferred,
            SnapshotPolicy = MediaSnapshotPolicy.OnDemand
        }
    };

    private readonly State<string> _sourceText = new(string.Empty);
    private readonly State<MediaSource?> _activeSource = new((MediaSource?)null);
    private readonly State<MediaVideoPresentationMode> _presentationMode = new(MediaVideoPresentationMode.Automatic);
    private readonly State<MediaVideoStretch> _stretch = new(MediaVideoStretch.Uniform);
    private readonly State<MediaVideoRotation> _rotation = new(MediaVideoRotation.Auto);
    private readonly State<bool> _isMirrored = new(false);
    private readonly State<bool> _showOverlay = new(true);
    private readonly State<bool> _isMuted = new(false);
    private readonly State<bool> _isLooping = new(false);
    private readonly State<double> _playbackRate = new(1d);
    private readonly State<string> _statusNote = new(string.Empty);

    public MainPage()
    {
        var routes = new List<MediaPlayerRoute>
        {
            new(WebRtcSource.IsWebRtcSource, WebRtcMediaPlayerFactory.Instance)
        };
#if !ANDROID
        routes.Add(new(CaptureSource.IsCaptureSource, CaptureMediaPlayerFactory.Instance));
#endif
        _playerFactory = new RoutingMediaPlayerFactory(
            fallbackFactory: new FfmpegMediaPlayerFactory(),
            routes.ToArray());
    }

    protected override void OnMount()
    {
        DemoThemeAndFonts.Apply(Root);
    }

    protected override void OnUnmount()
    {
        _ = _controller.DisposeAsync();
    }

    private Node? BuildOverlay()
    {
        if (!_showOverlay.Value)
        {
            return null;
        }

        return new Div
        {
            Style = "position: absolute; top: 12px; left: 12px; display: flex; flex-direction: column; gap: 2px; padding: 8px 12px; border-radius: 8px; background-color: rgba(15, 23, 42, 0.78); border: 1px solid rgba(56, 189, 248, 0.45); color: #f8fafc; font-size: 12px; pointer-events: none;",
            Children =
            [
                new Text($"FrameFlux AwAUI · {_controller.EffectivePresentationMode?.ToString() ?? "Ready"}"),
                new Text(_controller.NaturalVideoWidth > 0
                    ? $"{_controller.NaturalVideoWidth}×{_controller.NaturalVideoHeight} · {FormatTime(_controller.Position)}"
                    : "等待媒体流...")
            ]
        };
    }

    private async void OpenAndPlay()
    {
        var raw = _sourceText.Value.Trim();
        if (raw.Length == 0)
        {
            _statusNote.Value = "请先输入媒体地址或本地路径。";
            return;
        }

        try
        {
            _statusNote.Value = string.Empty;
            var parsed = MediaSource.Parse(raw);
            if (Equals(_activeSource.Value, parsed))
            {
                await _controller.StopAsync();
                await _controller.StartAsync();
            }
            else
            {
                _activeSource.Value = parsed;
            }
        }
        catch (Exception exception)
        {
            _statusNote.Value = $"媒体地址解析失败: {exception.Message}";
        }
    }

    private async void TogglePause()
    {
        try
        {
            if (_controller.State == MediaPlaybackState.Paused)
            {
                await _controller.ResumeAsync();
            }
            else if (_controller.State == MediaPlaybackState.Playing)
            {
                await _controller.PauseAsync();
            }
            else if (_activeSource.Value is not null)
            {
                await _controller.StartAsync();
            }
        }
        catch (Exception exception)
        {
            _statusNote.Value = exception.Message;
        }
    }

    private async void StopPlayback()
    {
        try
        {
            await _controller.StopAsync();
        }
        catch (Exception exception)
        {
            _statusNote.Value = exception.Message;
        }
    }

    private async void CaptureSnapshot()
    {
        try
        {
            var snapshot = await _controller.CaptureSnapshotAsync();
            if (snapshot is null)
            {
                _statusNote.Value = "当前没有可抓取的视频帧。";
                return;
            }

            var path = Path.Combine(
                Path.GetTempPath(),
                $"frameflux-awaui-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.png");
            await snapshot.SaveAsync(path);
            _statusNote.Value = $"截图已保存: {path} ({snapshot.Width}x{snapshot.Height})";
        }
        catch (Exception exception)
        {
            _statusNote.Value = $"截图失败: {exception.Message}";
        }
    }

    private void SetMode(MediaVideoPresentationMode mode)
    {
        _statusNote.Value = string.Empty;
        _presentationMode.Value = mode;
    }

    private void SetStretch(MediaVideoStretch stretch) => _stretch.Value = stretch;

    private void CycleRotation() => _rotation.Value = _rotation.Value switch
    {
        MediaVideoRotation.Auto => MediaVideoRotation.Degrees0,
        MediaVideoRotation.Degrees0 => MediaVideoRotation.Degrees90,
        MediaVideoRotation.Degrees90 => MediaVideoRotation.Degrees180,
        MediaVideoRotation.Degrees180 => MediaVideoRotation.Degrees270,
        _ => MediaVideoRotation.Auto
    };

    private void ToggleMirror() => _isMirrored.Value = !_isMirrored.Value;

    private void ToggleOverlay() => _showOverlay.Value = !_showOverlay.Value;

    private void ToggleMute() => _isMuted.Value = !_isMuted.Value;

    private void ToggleLoop()
    {
        if (_controller.State is MediaPlaybackState.Playing or MediaPlaybackState.Paused or MediaPlaybackState.Buffering or MediaPlaybackState.Ready &&
            !_controller.Capabilities.CanLoop)
        {
            _statusNote.Value = "当前媒体流不支持循环播放。";
            _isLooping.Value = false;
            return;
        }

        _statusNote.Value = string.Empty;
        _isLooping.Value = !_isLooping.Value;
    }

    private void CycleSpeed()
    {
        if (_controller.State is MediaPlaybackState.Playing or MediaPlaybackState.Paused or MediaPlaybackState.Buffering or MediaPlaybackState.Ready &&
            !_controller.Capabilities.CanChangePlaybackRate)
        {
            _statusNote.Value = "当前媒体流（如 WebRTC 实时流）不支持倍速调节。";
            _playbackRate.Value = 1.0d;
            return;
        }

        _statusNote.Value = string.Empty;
        _playbackRate.Value = _playbackRate.Value switch
        {
            < 0.75d => 1.0d,
            < 1.25d => 1.5d,
            < 1.75d => 2.0d,
            _ => 0.5d
        };
    }

    private string BuildStreamMetricsText()
    {
        var durationText = _controller.Duration is { } d ? FormatTime(d) : "LIVE";
        var firstFrameText = _controller.HasPresentedFrame ? "已上屏" : "等待中";
        return $"分辨率: {_controller.NaturalVideoWidth}x{_controller.NaturalVideoHeight}"
            + $"  |  进度: {FormatTime(_controller.Position)} / {durationText}"
            + $"  |  首帧: {firstFrameText}";
    }

    private string BuildPipelineDiagnosticsText() =>
        $"呈现: {_controller.PresentationDiagnostics}"
        + $"  |  解码: {_controller.VideoDecoderDiagnostics}";

    private static string FormatTime(TimeSpan value) =>
        value.TotalHours >= 1d ? value.ToString(@"hh\:mm\:ss") : value.ToString(@"mm\:ss");
}
