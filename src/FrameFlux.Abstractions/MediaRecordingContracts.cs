namespace FrameFlux;

/// <summary>
/// Configuration options for recording an active media stream to disk.
/// </summary>
public sealed record MediaRecordingOptions
{
    /// <summary>
    /// Destination file path (for example <c>.mp4</c>, <c>.mkv</c>, or <c>.ts</c>).
    /// </summary>
    public string OutputPath { get; init; } = string.Empty;

    /// <summary>
    /// Optional container format override (for example <c>mp4</c>, <c>matroska</c>, or <c>mpegts</c>).
    /// When omitted, the container format is inferred from <see cref="OutputPath"/>.
    /// </summary>
    public string? ContainerFormat { get; init; }

    /// <summary>
    /// Whether to include audio packets when an audio track is present and compatible with the container.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeAudio { get; init; } = true;

    /// <summary>
    /// Optional maximum recording duration before recording stops automatically.
    /// </summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Optional maximum approximate output size in bytes before recording stops automatically.
    /// </summary>
    public long? MaxFileSizeBytes { get; init; }

    public void Validate()
    {
        RuntimeCompat.NotBlank(OutputPath, nameof(OutputPath));

        if (ContainerFormat is not null && string.IsNullOrWhiteSpace(ContainerFormat))
        {
            throw new ArgumentException(
                "Container format cannot be empty or whitespace.",
                nameof(ContainerFormat));
        }

        if (MaxDuration is { } maxDuration && maxDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDuration),
                maxDuration,
                "Maximum recording duration must be greater than zero.");
        }

        if (MaxFileSizeBytes is { } maxBytes && maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxFileSizeBytes),
                maxBytes,
                "Maximum recording file size must be greater than zero.");
        }
    }
}

/// <summary>
/// Point-in-time statistics describing an active or completed media recording.
/// </summary>
public sealed record MediaRecordingStatistics(
    bool IsRecording,
    string? OutputPath,
    TimeSpan Duration,
    long BytesWritten,
    long VideoFramesWritten,
    long AudioPacketsWritten)
{
    public static MediaRecordingStatistics Empty { get; } =
        new(false, null, TimeSpan.Zero, 0L, 0L, 0L);
}
