namespace VideoTriage.Models;

public enum ScanPhase
{
    DiscoveringFiles,
    HashingAndProbing,
    ExtractingFingerprints,
    Clustering,
    Completed,
    Cancelled
}

/// <summary>
/// Progress snapshot reported during background scanning and analysis.
/// </summary>
public sealed record ScanProgress
{
    public ScanPhase Phase { get; init; }

    public int ProcessedCount { get; init; }

    public int TotalCount { get; init; }

    public int CacheHits { get; init; }

    public string CurrentFile { get; init; } = string.Empty;

    public double Percentage => TotalCount > 0 ? Math.Clamp((double)ProcessedCount / TotalCount * 100.0, 0.0, 100.0) : 0.0;
}
