namespace VideoTriage.Models;

/// <summary>
/// Technical metadata extracted from a video file via ffprobe.
/// </summary>
public sealed record VideoMetadata
{
    public double DurationSeconds { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public string VideoCodec { get; init; } = string.Empty;

    public string AudioCodec { get; init; } = string.Empty;

    public long BitrateBps { get; init; }

    public double FrameRate { get; init; }

    public string ResolutionLabel => Width > 0 && Height > 0 ? $"{Width}x{Height}" : "N/D";

    public double BitrateKbps => BitrateBps > 0 ? BitrateBps / 1000.0 : 0.0;

    public long PixelCount => (long)Width * Height;
}
