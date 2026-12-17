using FrameFlux.Capture;
using Xunit;

namespace FrameFlux.Capture.Tests;

public sealed class CaptureSourceTests
{
    [Fact]
    public void FromDeviceIndex_CreatesAndParsesCaptureUri()
    {
        var source = CaptureSource.FromDeviceIndex(
            index: 1,
            width: 1920,
            height: 1080,
            frameRate: 60,
            pixelFormat: MediaCapturePixelFormat.Mjpeg,
            enablePairedAudio: false);

        Assert.True(CaptureSource.IsCaptureSource(source));
        var parsed = CaptureSource.Parse(source.Uri);

        Assert.Equal(1, parsed.DeviceIndex);
        Assert.Null(parsed.DeviceId);
        Assert.Equal(1920, parsed.Width);
        Assert.Equal(1080, parsed.Height);
        Assert.Equal(60d, parsed.FrameRate);
        Assert.Equal(MediaCapturePixelFormat.Mjpeg, parsed.PixelFormat);
        Assert.Equal(CaptureAudioMode.Disabled, parsed.AudioMode);
    }

    [Fact]
    public void FromDeviceId_PreservesWindowsSymbolicLinkWithHashAndQuestionMark()
    {
        const string symbolicLink =
            @"\\?\usb#vid_0bda&pid_5846&mi_00#7&169eee4a&0&0000#{e5323777-f976-4f5b-9b55-b94699c46e44}\global";
        const string audioId = "{0.0.1.00000000}.{1734c0e8-7c09-4ff7-99da-582d39f12717}";

        var source = CaptureSource.FromDeviceId(
            symbolicLink,
            width: 1280,
            height: 720,
            frameRate: 30,
            pixelFormat: MediaCapturePixelFormat.Nv12,
            audioDeviceId: audioId);

        var parsed = CaptureSource.Parse(source.Uri);

        Assert.Null(parsed.DeviceIndex);
        Assert.Equal(symbolicLink, parsed.DeviceId);
        Assert.Equal(1280, parsed.Width);
        Assert.Equal(720, parsed.Height);
        Assert.Equal(30d, parsed.FrameRate);
        Assert.Equal(MediaCapturePixelFormat.Nv12, parsed.PixelFormat);
        Assert.Equal(CaptureAudioMode.SpecificDevice, parsed.AudioMode);
        Assert.Equal(audioId, parsed.AudioDeviceId);
    }

    [Fact]
    public void Parse_RejectsNonCaptureSchemeAndMissingDeviceId()
    {
        Assert.Throws<NotSupportedException>(() =>
            CaptureSource.Parse(new Uri("rtsp://example.com/stream")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://audio/0")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/device")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?width=0")));
    }

    [Fact]
    public void AssignUniqueDisplayNames_DisambiguatesIdenticalDeviceNames()
    {
        var devices = CaptureDeviceDiscovery.AssignUniqueDisplayNames(
        [
            ("id-1", "USB Camera", [], null),
            ("id-2", "USB Camera", [], null),
            ("id-3", "Capture Card", [], "audio-1")
        ]);

        Assert.Equal(3, devices.Count);
        Assert.Equal("USB Camera (#1)", devices[0].UniqueDisplayName);
        Assert.Equal("USB Camera (#2)", devices[1].UniqueDisplayName);
        Assert.Equal("Capture Card", devices[2].UniqueDisplayName);
    }

    [Fact]
    public void Parse_ParsesWinUsbUvcBackendAndBandwidthQueryParameters()
    {
        var parsed = CaptureSource.Parse(new Uri(
            "capture://video/2?width=1280&height=720&fps=20&format=mjpeg&backend=winusb&alt=4&maxPacketSize=1536&maxBandwidthMbps=100.5&allowAltFallback=true&autoBindWinUsb=true"));

        Assert.Equal(2, parsed.DeviceIndex);
        Assert.Equal(CaptureBackendPreference.WinUsbUvc, parsed.BackendPreference);
        Assert.Equal(4, parsed.AlternateSetting);
        Assert.Equal(1536, parsed.MaximumIsochronousPacketSize);
        Assert.Equal(100.5d, parsed.MaximumBandwidthMbps);
        Assert.True(parsed.AllowAlternateSettingFallback);
        Assert.True(parsed.AutoManageWinUsbDriver);

        var aliasParsed = CaptureSource.Parse(new Uri(
            "capture://video/0?backend=mf&bandwidth=98.3&allowAltFallback=false&autoManageWinUsb=false"));
        Assert.Equal(CaptureBackendPreference.Native, aliasParsed.BackendPreference);
        Assert.Equal(98.3d, aliasParsed.MaximumBandwidthMbps);
        Assert.False(aliasParsed.AllowAlternateSettingFallback);
        Assert.False(aliasParsed.AutoManageWinUsbDriver);
    }

    [Fact]
    public void Parse_RejectsInvalidWinUsbUvcQueryParameters()
    {
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?backend=unknown")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?alt=0")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?alt=256")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?maxPacketSize=0")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?maxBandwidthMbps=-10")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?allowAltFallback=maybe")));
        Assert.Throws<ArgumentException>(() =>
            CaptureSource.Parse(new Uri("capture://video/0?autoBindWinUsb=invalid")));
    }

    [Fact]
    public void CapturePlayerOptions_Validate_ChecksWinUsbUvcConstraints()
    {
        var valid = new CapturePlayerOptions
        {
            BackendPreference = CaptureBackendPreference.WinUsbUvc,
            PreferredAlternateSetting = 4,
            MaximumIsochronousPacketSize = 1536,
            MaximumBandwidthMbps = 100d,
            AllowAlternateSettingFallback = true
        };
        valid.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CapturePlayerOptions { PreferredAlternateSetting = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CapturePlayerOptions { PreferredAlternateSetting = 256 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CapturePlayerOptions { MaximumIsochronousPacketSize = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CapturePlayerOptions { MaximumBandwidthMbps = 0d }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CapturePlayerOptions { MaximumBandwidthMbps = double.PositiveInfinity }.Validate());
    }

    [Fact]
    public void FromUsbPort_CreatesAndParsesPhysicalHubPortUri()
    {
        const string hubId = @"USB\VID_1234&PID_5678\5&1234ABCD&0&2";
        var source = CaptureSource.FromUsbPort(
            usbPortNumber: 3,
            usbHubInstanceId: hubId,
            width: 1280,
            height: 720,
            frameRate: 20,
            pixelFormat: MediaCapturePixelFormat.Mjpeg);

        var parsed = CaptureSource.Parse(source.Uri);
        Assert.Null(parsed.DeviceIndex);
        Assert.Null(parsed.DeviceId);
        Assert.Equal(hubId, parsed.UsbHubInstanceId);
        Assert.Equal(3, parsed.UsbPortNumber);
        Assert.Equal(1280, parsed.Width);
        Assert.Equal(720, parsed.Height);

        var portOnly = CaptureSource.Parse(new Uri(
            "capture://video/device?usbPort=2&backend=winusb&maxBandwidthMbps=100"));
        Assert.Null(portOnly.DeviceIndex);
        Assert.Null(portOnly.DeviceId);
        Assert.Null(portOnly.UsbHubInstanceId);
        Assert.Equal(2, portOnly.UsbPortNumber);
        Assert.Equal(CaptureBackendPreference.WinUsbUvc, portOnly.BackendPreference);
        Assert.Equal(100d, portOnly.MaximumBandwidthMbps);
    }
}
