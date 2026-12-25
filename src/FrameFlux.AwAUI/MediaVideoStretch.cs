using FrameFlux.Presentation;

namespace FrameFlux.AwAUI;

/// <summary>
/// Controls how video frames are scaled inside a <see cref="MediaView"/>.
/// </summary>
public enum MediaVideoStretch
{
    /// <summary>
    /// Displays video at its natural pixel dimensions without scaling.
    /// </summary>
    None,

    /// <summary>
    /// Stretches video to fill the viewport without preserving aspect ratio.
    /// </summary>
    Fill,

    /// <summary>
    /// Scales video uniformly to fit inside the viewport while preserving aspect ratio.
    /// </summary>
    Uniform,

    /// <summary>
    /// Scales video uniformly to fill the viewport while preserving aspect ratio, cropping overflow.
    /// </summary>
    UniformToFill
}

internal static class MediaVideoStretchExtensions
{
    internal static string ToCssObjectFit(this MediaVideoStretch stretch) => stretch switch
    {
        MediaVideoStretch.None => "none",
        MediaVideoStretch.Fill => "fill",
        MediaVideoStretch.UniformToFill => "cover",
        _ => "contain"
    };

    internal static CompositionStretchKind ToCompositionStretchKind(this MediaVideoStretch stretch) => stretch switch
    {
        MediaVideoStretch.None => CompositionStretchKind.None,
        MediaVideoStretch.Fill => CompositionStretchKind.Fill,
        MediaVideoStretch.UniformToFill => CompositionStretchKind.UniformToFill,
        _ => CompositionStretchKind.Uniform
    };
}
