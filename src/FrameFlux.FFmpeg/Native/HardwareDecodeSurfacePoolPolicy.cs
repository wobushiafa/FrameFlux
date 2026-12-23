namespace FrameFlux.FFmpeg;

internal readonly record struct HardwareSurfacePoolDecision(
    int TargetPoolSize,
    int FullPoolSize,
    bool IsTrimmed);

internal readonly record struct HardwareFramesContextLayout(
    int HwCtxOffset,
    int InitialPoolSizeOffset,
    int FormatOffset,
    int SwFormatOffset,
    int WidthOffset,
    int HeightOffset);

/// <summary>
/// Pure, ABI-verified policy for computing hardware decoder surface pool sizes
/// (<c>AVHWFramesContext.initial_pool_size</c>) from bitstream SPS metadata
/// (<c>AVCodecContext.refs</c> and <c>AVCodecContext.has_b_frames</c>) and resolving
/// runtime <c>AVHWFramesContext</c> layouts across FFmpeg 7, 8, and 9.
/// </summary>
internal static class HardwareDecodeSurfacePoolPolicy
{
    private const int MaxCodecDpb = 16;
    private const int DefaultInternalMargin = 3;
    private const int BalancedSafetyMargin = 4;
    private const int BalancedFloor = 10;
    private const int LowMemorySafetyMargin = 2;
    private const int LowMemoryFloor = 6;

    internal static HardwareSurfacePoolDecision ComputeInitialPoolSize(
        MediaHardwareMemoryProfile profile,
        int defaultPoolSize,
        int extraHardwareFrames,
        int codecRefs,
        int hasBFrames,
        bool allowAdaptiveTrim = true)
    {
        var clampedDefault = Math.Max(1, defaultPoolSize);
        var clampedExtra = Math.Clamp(extraHardwareFrames, 0, 32);
        var fullPoolSize = clampedDefault + Math.Max(DefaultInternalMargin, clampedExtra);

        if (!allowAdaptiveTrim || profile == MediaHardwareMemoryProfile.HighQuality)
        {
            return new HardwareSurfacePoolDecision(fullPoolSize, fullPoolSize, IsTrimmed: false);
        }

        // Only trim when SPS actually reported reference / reorder depth.
        // Codecs without refs/has_b_frames metadata (e.g. VP9/AV1/unknown) keep FFmpeg's default.
        if (codecRefs <= 0 && hasBFrames <= 0)
        {
            return new HardwareSurfacePoolDecision(fullPoolSize, fullPoolSize, IsTrimmed: false);
        }

        var safeRefs = Math.Clamp(codecRefs, 0, MaxCodecDpb);
        var safeBFrames = Math.Clamp(hasBFrames, 0, MaxCodecDpb);

        // H.264 IPPP streams typically report refs=1..2, has_b_frames=0.
        // HEVC B-frame streams can report refs=1 with has_b_frames up to 15 (max_dec_pic_buffering - 1).
        // Accounting for both prevents pool starvation on B-frame and HEVC GOPs.
        var streamDpb = safeBFrames == 0
            ? safeRefs
            : Math.Min(MaxCodecDpb, Math.Max(safeRefs, safeBFrames) + Math.Min(safeRefs, safeBFrames));

        var (safetyMargin, floor) = profile == MediaHardwareMemoryProfile.LowMemory
            ? (LowMemorySafetyMargin, LowMemoryFloor)
            : (BalancedSafetyMargin, BalancedFloor);

        var candidate = Math.Max(floor, streamDpb + safetyMargin + clampedExtra);
        var target = Math.Min(fullPoolSize, candidate);
        return new HardwareSurfacePoolDecision(target, fullPoolSize, IsTrimmed: target < fullPoolSize);
    }

    internal static bool TryResolveFramesContextLayout(
        long bufferSize,
        out HardwareFramesContextLayout layout)
    {
        // Verified against x64 FFmpeg 8/9 (avutil 60/61, internal* removed => 80 bytes)
        // and FFmpeg 7 (avutil 59, internal* present => 88 bytes).
        if (IntPtr.Size == 8 && bufferSize == 80)
        {
            layout = new HardwareFramesContextLayout(
                HwCtxOffset: 24,
                InitialPoolSizeOffset: 56,
                FormatOffset: 60,
                SwFormatOffset: 64,
                WidthOffset: 68,
                HeightOffset: 72);
            return true;
        }

        if (IntPtr.Size == 8 && bufferSize == 88)
        {
            layout = new HardwareFramesContextLayout(
                HwCtxOffset: 32,
                InitialPoolSizeOffset: 64,
                FormatOffset: 68,
                SwFormatOffset: 72,
                WidthOffset: 76,
                HeightOffset: 80);
            return true;
        }

        layout = default;
        return false;
    }
}
