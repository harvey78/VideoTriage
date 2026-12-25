using System.Collections.Concurrent;
using VideoTriage.Models;
using VideoTriage.Persistence;

namespace VideoTriage.Scanning;

/// <summary>
/// Performs recursive video file discovery, fast parallel MP4/MOV header parsing (with LibVLC fallback),
/// partial SHA-256 hashing, single-query SQLite preload, and frequent batch checkpointing so interrupted scans resume seamlessly.
/// </summary>
public sealed class VideoScannerService
{
    private const int CheckpointBatchSize = 25;

    private readonly IVideoCacheRepository _cacheRepository;
    private readonly PartialHashService _partialHashService;
    private readonly LibVlcMetadataService _metadataService;

    public VideoScannerService(
        IVideoCacheRepository cacheRepository,
        PartialHashService partialHashService,
        LibVlcMetadataService metadataService)
    {
        _cacheRepository = cacheRepository;
        _partialHashService = partialHashService;
        _metadataService = metadataService;
    }

    public async Task<ScanResult> ScanAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(settings.RootFolder) || !Directory.Exists(settings.RootFolder))
        {
            throw new DirectoryNotFoundException($"Root folder not found: '{settings.RootFolder}'.");
        }

        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.RootFolder));

        await _cacheRepository.InitializeAsync(cancellationToken).ConfigureAwait(false);

        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.DiscoveringFiles,
            CurrentFile = normalizedRoot
        });

        // Bulk-load existing cache rows under root in ONE query + discover files on disk in parallel.
        Task<Dictionary<string, VideoFileInfo>> preloadTask = _cacheRepository
            .LoadAllUnderRootAsync(normalizedRoot, cancellationToken);

        Task<(List<string> Subfolders, List<FileInfo> VideoFiles)> discoverTask = Task.Run(
            () => DiscoverFilesAndSubfolders(normalizedRoot, settings.SupportedExtensions, cancellationToken),
            cancellationToken);

        await Task.WhenAll(preloadTask, discoverTask).ConfigureAwait(false);

        Dictionary<string, VideoFileInfo> cachedByPath = preloadTask.Result;
        (List<string> firstLevelSubfolders, List<FileInfo> discoveredFiles) = discoverTask.Result;

        int totalCount = discoveredFiles.Count;
        int processedCount = 0;
        int cacheHits = 0;
        int newlyProcessed = 0;
        int errorCount = 0;

        var results = new ConcurrentBag<VideoFileInfo>();
        var pendingDbWrites = new ConcurrentQueue<VideoFileInfo>();
        var flushLock = new SemaphoreSlim(1, 1);

        var existingPaths = new HashSet<string>(discoveredFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (FileInfo fi in discoveredFiles)
        {
            existingPaths.Add(fi.FullName);
        }

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(settings.MaxDegreeOfParallelism, 1, 16),
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(discoveredFiles, parallelOptions, async (fileInfo, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                string fullPath = fileInfo.FullName;
                string parentDir = Path.TrimEndingDirectorySeparator(fileInfo.DirectoryName ?? string.Empty);
                bool isInRootFolder = parentDir.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase);
                long size = fileInfo.Length;
                DateTime lastWriteUtc = fileInfo.LastWriteTimeUtc;

                VideoFileInfo? cached = null;
                if (cachedByPath.TryGetValue(fullPath, out VideoFileInfo? candidate) &&
                    candidate.FileSizeBytes == size &&
                    candidate.LastWriteTimeUtc.Ticks == lastWriteUtc.Ticks)
                {
                    candidate.IsInRootFolder = isInRootFolder;
                    cached = candidate;
                }

                bool isCompleteCacheHit = cached is not null &&
                                          !string.IsNullOrEmpty(cached.PartialHash) &&
                                          cached.Metadata is not null;

                VideoFileInfo entry;
                if (isCompleteCacheHit)
                {
                    entry = cached!;
                    Interlocked.Increment(ref cacheHits);
                }
                else
                {
                    entry = cached ?? new VideoFileInfo
                    {
                        FullPath = fullPath,
                        IsInRootFolder = isInRootFolder,
                        FileSizeBytes = size,
                        LastWriteTimeUtc = lastWriteUtc
                    };

                    try
                    {
                        if (string.IsNullOrEmpty(entry.PartialHash))
                        {
                            entry.PartialHash = await _partialHashService
                                .ComputePartialHashAsync(fullPath, ct)
                                .ConfigureAwait(false);
                        }

                        if (entry.Metadata is null)
                        {
                            // Fast path: pure-C# parallel MP4/MOV header parser (<0.3 ms/file).
                            VideoMetadata? fastMeta = FastMp4MetadataReader.TryRead(fullPath, size);
                            entry.Metadata = fastMeta ?? await _metadataService
                                .ProbeAsync(fullPath, size, ct)
                                .ConfigureAwait(false);
                        }

                        pendingDbWrites.Enqueue(entry);
                        Interlocked.Increment(ref newlyProcessed);

                        if (pendingDbWrites.Count >= CheckpointBatchSize)
                        {
                            await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        entry.ProbeError = ex.Message;
                        Interlocked.Increment(ref errorCount);

                        // Still persist partial hash if computed so next run doesn't redo it.
                        if (!string.IsNullOrEmpty(entry.PartialHash))
                        {
                            pendingDbWrites.Enqueue(entry);
                        }
                    }
                }

                results.Add(entry);

                int done = Interlocked.Increment(ref processedCount);
                if (done == totalCount || done % 5 == 0 || !isCompleteCacheHit)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = ScanPhase.HashingAndProbing,
                        ProcessedCount = done,
                        TotalCount = totalCount,
                        CacheHits = Volatile.Read(ref cacheHits),
                        CurrentFile = entry.FileName
                    });
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            // Always persist all completed items to SQLite — even if the user cancelled or closed mid-scan!
            await FlushPendingBatchAsync(pendingDbWrites, flushLock, CancellationToken.None).ConfigureAwait(false);
            flushLock.Dispose();
        }

        // Clean up cache entries under this root that were deleted/moved externally.
        await _cacheRepository
            .PruneMissingUnderRootAsync(normalizedRoot, existingPaths, cancellationToken)
            .ConfigureAwait(false);

        List<VideoFileInfo> allVideos = results
            .OrderBy(v => v.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Triage queue: strictly root-level videos, ordered oldest first by LastWriteTimeUtc.
        List<VideoFileInfo> rootTriageQueue = allVideos
            .Where(v => v.IsInRootFolder)
            .OrderBy(v => v.LastWriteTimeUtc)
            .ThenBy(v => v.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        progress?.Report(new ScanProgress
        {
            Phase = ScanPhase.Completed,
            ProcessedCount = totalCount,
            TotalCount = totalCount,
            CacheHits = cacheHits,
            CurrentFile = string.Empty
        });

        return new ScanResult
        {
            RootFolder = normalizedRoot,
            AllVideos = allVideos,
            RootTriageQueue = rootTriageQueue,
            FirstLevelSubfolders = firstLevelSubfolders,
            CacheHits = cacheHits,
            NewlyProcessed = newlyProcessed,
            ErrorCount = errorCount
        };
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

    /// <summary>
    /// Enumerates first-level triage destination folders inside the given root folder.
    /// </summary>
    public static List<string> GetFirstLevelSubfolders(string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        return Directory
            .EnumerateDirectories(rootFolder, "*", options)
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (List<string> Subfolders, List<FileInfo> VideoFiles) DiscoverFilesAndSubfolders(
        string normalizedRoot,
        HashSet<string> supportedExtensions,
        CancellationToken cancellationToken)
    {
        List<string> subfolders = GetFirstLevelSubfolders(normalizedRoot);

        var fileEnumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
        };

        var videoFiles = new List<FileInfo>();
        foreach (string filePath in Directory.EnumerateFiles(normalizedRoot, "*", fileEnumOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string ext = Path.GetExtension(filePath);
            if (string.IsNullOrEmpty(ext) || !supportedExtensions.Contains(ext))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.Exists)
                {
                    videoFiles.Add(info);
                }
            }
            catch
            {
                // Skip files that disappeared or cannot be stat'd during enumeration.
            }
        }

        return (subfolders, videoFiles);
    }
}
