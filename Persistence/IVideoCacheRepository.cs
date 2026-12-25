using VideoTriage.Models;

namespace VideoTriage.Persistence;

/// <summary>
/// Persistent cache contract for video metadata, partial hashes, perceptual frame hashes, and thumbnails.
/// </summary>
public interface IVideoCacheRepository : IDisposable, IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Bulk-loads all cached entries under the specified root folder in a single SQLite query for ultra-fast startup scans.
    /// </summary>
    Task<Dictionary<string, VideoFileInfo>> LoadAllUnderRootAsync(
        string rootFolder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts to load a cached entry whose size and LastWriteTimeUtc match the current file on disk.
    /// </summary>
    Task<VideoFileInfo?> TryGetValidAsync(
        string fullPath,
        long fileSizeBytes,
        DateTime lastWriteTimeUtc,
        bool isInRootFolder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates a cached video entry.
    /// </summary>
    Task UpsertAsync(VideoFileInfo video, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates multiple cached video entries inside a single SQLite transaction for fast checkpointing.
    /// </summary>
    Task UpsertBatchAsync(IReadOnlyCollection<VideoFileInfo> videos, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates cached path metadata when a video is moved during triage or undo, preserving computed data.
    /// </summary>
    Task UpdatePathAsync(string oldFullPath, string newFullPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a single entry from the cache (e.g., when moved to Recycle Bin).
    /// </summary>
    Task RemoveAsync(string fullPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes stale entries under the given root folder that are no longer present in the discovered path set.
    /// </summary>
    Task<int> PruneMissingUnderRootAsync(
        string rootFolder,
        IReadOnlySet<string> existingFullPaths,
        CancellationToken cancellationToken = default);
}
