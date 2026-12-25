using System.Collections.Concurrent;
using VideoTriage.Models;
using VideoTriage.Persistence;

namespace VideoTriage.Deduplication;

/// <summary>
/// Orchestrates background perceptual-hash extraction (via LibVLCSharp headless), SQLite batch checkpointing,
/// smart duration pre-filtering, Level 1 & Level 2 clustering, and on-demand 50% static JPEG thumbnail caching.
/// </summary>
public sealed class DeduplicationService
{
    private const int CheckpointBatchSize = 15;

    private readonly IVideoCacheRepository _cacheRepository;
    private readonly LibVlcFrameExtractor _frameExtractor;
    private readonly PerceptualHashService _perceptualHashService;
    private readonly DuplicateClusteringService _clusteringService;

    public DeduplicationService(
        IVideoCacheRepository cacheRepository,
        LibVlcFrameExtractor frameExtractor,
        PerceptualHashService perceptualHashService,
        DuplicateClusteringService clusteringService)
    {
        _cacheRepository = cacheRepository;
        _frameExtractor = frameExtractor;
        _perceptualHashService = perceptualHashService;
        _clusteringService = clusteringService;
    }

    /// <summary>
    /// Computes missing 5-frame perceptual hashes ONLY for duration-compatible candidates,
    /// checkpoints results frequently to SQLite (so cancelling/closing resumes cleanly),
    /// clusters Level 1 & Level 2 duplicates, and caches 50% JPEG thumbnails for duplicate candidates.
    /// </summary>
    public async Task<DeduplicationResult> AnalyzeAsync(
        IReadOnlyList<VideoFileInfo> videos,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(videos);
        ArgumentNullException.ThrowIfNull(settings);

        // Pre-filter: only videos that have at least one duration-compatible neighbor (using at least ±5% margin)
        // can possibly match at Level 2. Skipping unique-duration videos drastically speeds up first-time analysis.
        double prefilterToleranceRatio = Math.Max(Math.Clamp(settings.DurationTolerancePercent, 0.0, 50.0), 5.0) / 100.0;
        (List<VideoFileInfo> hashCandidates, int skippedUniqueDuration) = SelectDurationCompatibleCandidates(
            videos,
            prefilterToleranceRatio);

        int fromCache = 0;
        int computed = 0;
        int failed = 0;
        int totalToCheck = hashCandidates.Count;
        int processed = 0;

        var pendingDbWrites = new ConcurrentQueue<VideoFileInfo>();
        var flushLock = new SemaphoreSlim(1, 1);

        int headlessParallelism = Math.Clamp(settings.MaxDegreeOfParallelism, 1, 2);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = headlessParallelism,
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(hashCandidates, parallelOptions, async (video, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                if (video.FrameHashes is { Length: > 0 })
                {
                    Interlocked.Increment(ref fromCache);
                }
                else
                {
                    try
                    {
                        byte[]? rawFrames = await _frameExtractor
                            .ExtractSampleFramesRawAsync(video.FullPath, video.Metadata!.DurationSeconds, ct)
                            .ConfigureAwait(false);

                        if (rawFrames is not null)
                        {
                            video.FrameHashes = _perceptualHashService.ComputeBatchPHashes(
                                rawFrames,
                                LibVlcFrameExtractor.DefaultSamplePositions.Length);

                            pendingDbWrites.Enqueue(video);
                            Interlocked.Increment(ref computed);

                            if (pendingDbWrites.Count >= CheckpointBatchSize)
                            {
                                await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        Interlocked.Increment(ref failed);
                    }
                }

                int done = Interlocked.Increment(ref processed);
                progress?.Report(new ScanProgress
                {
                    Phase = ScanPhase.ExtractingFingerprints,
                    ProcessedCount = done,
                    TotalCount = totalToCheck,
                    CacheHits = Volatile.Read(ref fromCache),
                    CurrentFile = video.FileName
                });
            }).ConfigureAwait(false);
        }
        finally
        {
            // Persist all newly computed pHashes to SQLite even if cancelled mid-run!
            await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None).ConfigureAwait(false);
            flushLock.Dispose();
        }

        // Run Level 1 & Level 2 clustering in memory (milliseconds).
        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.Clustering,
            ProcessedCount = 0,
            TotalCount = 1,
            CacheHits = fromCache,
            CurrentFile = string.Empty
        });

        var (exactGroups, similarGroups) = await Task.Run(
            () => _clusteringService.FindDuplicateGroups(videos, settings),
            cancellationToken).ConfigureAwait(false);

        // Extract and cache 50% static JPEG thumbnails strictly for videos inside duplicate/similar groups.
        int thumbsGenerated = await EnsureThumbnailsAsync(
            exactGroups.Concat(similarGroups),
            headlessParallelism,
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.Completed,
            ProcessedCount = totalToCheck,
            TotalCount = totalToCheck,
            CacheHits = fromCache,
            CurrentFile = string.Empty
        });

        return new DeduplicationResult
        {
            ExactGroups = exactGroups,
            SimilarGroups = similarGroups,
            FingerprintsFromCache = fromCache,
            FingerprintsComputed = computed,
            FingerprintsFailed = failed,
            SkippedUniqueDuration = skippedUniqueDuration,
            ThumbnailsGenerated = thumbsGenerated
        };
    }

    /// <summary>
    /// Re-runs clustering immediately using already computed hashes cached in memory/SQLite
    /// and ensures cached 50% thumbnails exist for any newly matched candidates.
    /// </summary>
    public async Task<DeduplicationResult> ReclusterAsync(
        IReadOnlyList<VideoFileInfo> videos,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var (exactGroups, similarGroups) = await Task.Run(
            () => _clusteringService.FindDuplicateGroups(videos, settings),
            cancellationToken).ConfigureAwait(false);

        int headlessParallelism = Math.Clamp(settings.MaxDegreeOfParallelism, 1, 2);
        int thumbsGenerated = await EnsureThumbnailsAsync(
            exactGroups.Concat(similarGroups),
            headlessParallelism,
            progress,
            cancellationToken).ConfigureAwait(false);

        return new DeduplicationResult
        {
            ExactGroups = exactGroups,
            SimilarGroups = similarGroups,
            FingerprintsFromCache = videos.Count(v => v.FrameHashes is { Length: > 0 }),
            FingerprintsComputed = 0,
            FingerprintsFailed = 0,
            SkippedUniqueDuration = 0,
            ThumbnailsGenerated = thumbsGenerated
        };
    }

    private static (List<VideoFileInfo> Candidates, int SkippedCount) SelectDurationCompatibleCandidates(
        IReadOnlyList<VideoFileInfo> allVideos,
        double toleranceRatio)
    {
        // Keep only one representative per Level-1 exact bucket so we don't fingerprint byte-identical copies twice.
        var exactSeen = new HashSet<(long Size, string Hash)>();
        var withDuration = new List<VideoFileInfo>(allVideos.Count);

        foreach (VideoFileInfo v in allVideos)
        {
            if (v.Metadata is not { DurationSeconds: > 0 })
            {
                continue;
            }

            if (v.FileSizeBytes > 0 && !string.IsNullOrEmpty(v.PartialHash))
            {
                if (!exactSeen.Add((v.FileSizeBytes, v.PartialHash)))
                {
                    continue;
                }
            }

            withDuration.Add(v);
        }

        if (withDuration.Count < 2)
        {
            return ([], withDuration.Count);
        }

        withDuration.Sort((a, b) => a.Metadata!.DurationSeconds.CompareTo(b.Metadata!.DurationSeconds));

        var candidates = new List<VideoFileInfo>(withDuration.Count);
        int skipped = 0;

        for (int i = 0; i < withDuration.Count; i++)
        {
            double dur = withDuration[i].Metadata!.DurationSeconds;
            bool hasNeighbor = false;

            if (i > 0)
            {
                double prev = withDuration[i - 1].Metadata!.DurationSeconds;
                if (Math.Abs(dur - prev) / Math.Max(dur, prev) <= toleranceRatio + 1e-9)
                {
                    hasNeighbor = true;
                }
            }

            if (!hasNeighbor && i + 1 < withDuration.Count)
            {
                double next = withDuration[i + 1].Metadata!.DurationSeconds;
                if (Math.Abs(next - dur) / Math.Max(dur, next) <= toleranceRatio + 1e-9)
                {
                    hasNeighbor = true;
                }
            }

            if (hasNeighbor)
            {
                candidates.Add(withDuration[i]);
            }
            else
            {
                skipped++;
            }
        }

        return (candidates, skipped);
    }

    private async Task<int> EnsureThumbnailsAsync(
        IEnumerable<DuplicateGroup> groups,
        int maxDegreeOfParallelism,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        List<VideoFileInfo> missingThumbs = groups
            .SelectMany(g => g.Candidates)
            .Select(c => c.Video)
            .Distinct(ReferenceEqualityComparer.Instance)
            .OfType<VideoFileInfo>()
            .Where(v => v.ThumbnailJpeg is null || v.ThumbnailJpeg.Length == 0)
            .ToList();

        if (missingThumbs.Count == 0)
        {
            return 0;
        }

        int generated = 0;
        int processed = 0;
        int total = missingThumbs.Count;

        var pendingDbWrites = new ConcurrentQueue<VideoFileInfo>();
        var flushLock = new SemaphoreSlim(1, 1);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(maxDegreeOfParallelism, 1, 2),
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(missingThumbs, parallelOptions, async (video, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    byte[]? jpeg = await _frameExtractor
                        .ExtractThumbnailJpegAsync(video.FullPath, video.Metadata, maxWidth: 320, ct)
                        .ConfigureAwait(false);

                    if (jpeg is { Length: > 0 })
                    {
                        video.ThumbnailJpeg = jpeg;
                        pendingDbWrites.Enqueue(video);
                        Interlocked.Increment(ref generated);

                        if (pendingDbWrites.Count >= CheckpointBatchSize)
                        {
                            await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Non-fatal: UI displays a placeholder if a thumbnail cannot be decoded.
                }

                int done = Interlocked.Increment(ref processed);
                progress?.Report(new ScanProgress
                {
                    Phase = ScanPhase.Clustering,
                    ProcessedCount = done,
                    TotalCount = total,
                    CurrentFile = video.FileName
                });
            }).ConfigureAwait(false);
        }
        finally
        {
            await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None).ConfigureAwait(false);
            flushLock.Dispose();
        }

        return generated;
    }

    private async Task FlushPendingBatchAsync(
        ConcurrentQueue<VideoFileInfo> queue,
        SemaphoreSlim flushLock,
        CancellationToken cancellationToken)
    {
        if (queue.IsEmpty)
        {
            return;
        }

        await flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var batch = new List<VideoFileInfo>(CheckpointBatchSize * 2);
            while (queue.TryDequeue(out VideoFileInfo? item))
            {
                batch.Add(item);
            }

            if (batch.Count > 0)
            {
                await _cacheRepository.UpsertBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            flushLock.Release();
        }
    }
}
