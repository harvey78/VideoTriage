namespace VideoTriage.Models;

/// <summary>
/// Aggregated output of a recursive root folder scan.
/// </summary>
public sealed class ScanResult
{
    public required string RootFolder { get; init; }

    /// <summary>
    /// All videos discovered recursively across the root folder and all subdirectories.
    /// </summary>
    public required IReadOnlyList<VideoFileInfo> AllVideos { get; init; }

    /// <summary>
    /// Videos directly inside the root folder, ordered by LastWriteTimeUtc ascending (oldest first).
    /// </summary>
    public required IReadOnlyList<VideoFileInfo> RootTriageQueue { get; init; }

    /// <summary>
    /// Full paths of first-level subdirectories inside the root folder (triage destinations).
    /// </summary>
    public required IReadOnlyList<string> FirstLevelSubfolders { get; init; }

    public int CacheHits { get; init; }

    public int NewlyProcessed { get; init; }

    public int ErrorCount { get; init; }
}
