namespace VideoTriage.Models;

public enum DuplicateMatchType
{
    /// <summary>
    /// Level 1: identical file size and identical partial SHA-256 hash.
    /// </summary>
    Exact,

    /// <summary>
    /// Level 2: visually similar perceptual frame hashes within duration tolerance.
    /// </summary>
    Similar
}

/// <summary>
/// A video belonging to a duplicate/similar group together with its quality ranking.
/// </summary>
public sealed class DuplicateCandidate
{
    public required VideoFileInfo Video { get; init; }

    public double QualityScore { get; init; }

    public bool IsRecommendedBest { get; set; }
}

/// <summary>
/// A cluster of two or more exact-duplicate or visually-similar videos.
/// </summary>
public sealed class DuplicateGroup
{
    public Guid GroupId { get; init; } = Guid.NewGuid();

    public required DuplicateMatchType MatchType { get; init; }

    /// <summary>
    /// Average Hamming distance across sampled frames (0.0 for Level-1 exact matches).
    /// </summary>
    public double AverageHammingDistance { get; init; }

    /// <summary>
    /// Candidates ordered from highest quality (recommended to keep) to lowest quality.
    /// </summary>
    public required IReadOnlyList<DuplicateCandidate> Candidates { get; init; }

    public VideoFileInfo RecommendedBest => Candidates[0].Video;

    public long ReclaimableBytes =>
        Candidates.Skip(1).Sum(c => c.Video.FileSizeBytes);
}

/// <summary>
/// Full result returned by the deduplication pipeline.
/// </summary>
public sealed class DeduplicationResult
{
    public required IReadOnlyList<DuplicateGroup> ExactGroups { get; init; }

    public required IReadOnlyList<DuplicateGroup> SimilarGroups { get; init; }

    public IReadOnlyList<DuplicateGroup> AllGroups =>
        ExactGroups.Concat(SimilarGroups).ToList();

    public int FingerprintsFromCache { get; init; }

    public int FingerprintsComputed { get; init; }

    public int FingerprintsFailed { get; init; }

    public int SkippedUniqueDuration { get; init; }

    public int ThumbnailsGenerated { get; init; }
}
