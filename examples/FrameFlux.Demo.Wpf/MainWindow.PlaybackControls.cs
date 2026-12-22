using System.Windows.Controls;
using System.Windows.Input;

namespace FrameFlux.Demo.Wpf;

public partial class MainWindow
{
    private readonly double[] _playbackRates = [0.25d, 0.5d, 1d, 1.5d, 2d, 3d, 4d];
    private bool _seeking;

    private void InitializePlaybackControls()
    {
        PlaybackRateComboBox.ItemsSource = _playbackRates.Select(rate => $"{rate:0.##}x").ToArray();
        PlaybackRateComboBox.SelectedIndex = Array.IndexOf(_playbackRates, 1d);
        RefreshTimeline();
    }

    private void PositionSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        _seeking = true;

    private async void PositionSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (Player.Capabilities.CanSeek)
            {
                await Player.SeekAsync(TimeSpan.FromSeconds(PositionSlider.Value));
            }
        }
        catch (Exception exception)
        {
            StatusTextBlock.Text = exception.Message;
        }
        finally
        {
            _seeking = false;
            RefreshTimeline();
        }
    }

    private void PlaybackRateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaybackRateComboBox.SelectedIndex is < 0 ||
            PlaybackRateComboBox.SelectedIndex >= _playbackRates.Length)
        {
            return;
        }

        var rate = _playbackRates[PlaybackRateComboBox.SelectedIndex];
        if (Player.Capabilities.CanChangePlaybackRate || !Player.Capabilities.IsLive)
        {
            Player.PlaybackRate = rate;
        }
    }

    private void RefreshTimeline()
    {
        var position = Player.Position;
        var duration = Player.Duration ?? TimeSpan.Zero;
        var positionText = FormatTime(position);
        var durationText = FormatTime(duration);
        PositionTextBlock.Text = positionText;
        DurationTextBlock.Text = durationText;
        OverlayTimeTextBlock.Text = $"{positionText} / {durationText}";
        PositionSlider.IsEnabled = Player.Capabilities.CanSeek;
        PlaybackRateComboBox.IsEnabled = Player.Capabilities.CanChangePlaybackRate;
        PositionSlider.Maximum = Math.Max(1d, duration.TotalSeconds);
        if (!_seeking)
        {
            PositionSlider.Value = Math.Clamp(position.TotalSeconds, 0d, PositionSlider.Maximum);
        }

        var actionLabel = Player.State == MediaPlaybackState.Playing ? "Pause" : "Play";
        StartButton.Content = actionLabel;
        OverlayPlayPauseButton.Content = actionLabel;
    }

    private static string FormatTime(TimeSpan value) =>
        value.TotalHours >= 1d
            ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
}
