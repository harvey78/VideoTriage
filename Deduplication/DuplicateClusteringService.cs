using VideoTriage.Models;

namespace VideoTriage.Deduplication;

/// <summary>
/// Clusters scanned videos into Level-1 exact duplicates (same size + partial hash)
/// and Level-2 visually similar videos (pHash average Hamming distance within duration tolerance).
/// </summary>
public sealed class DuplicateClusteringService
{
    public (IReadOnlyList<DuplicateGroup> ExactGroups, IReadOnlyList<DuplicateGroup> SimilarGroups) FindDuplicateGroups(
        IReadOnlyList<VideoFileInfo> videos,
        AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(videos);
        ArgumentNullException.ThrowIfNull(settings);

        // --- Level 1: Exact duplicates (same FileSizeBytes + same PartialHash) ---
        var exactGroups = new List<DuplicateGroup>();
        var level2Pool = new List<VideoFileInfo>(videos.Count);

        var exactBuckets = videos
            .Where(v => v.FileSizeBytes > 0 && !string.IsNullOrEmpty(v.PartialHash))
            .GroupBy(v => (v.FileSizeBytes, Hash: v.PartialHash!));

        var handledInExactBuckets = new HashSet<VideoFileInfo>(ReferenceEqualityComparer.Instance);

        foreach (var bucket in exactBuckets)
        {
            List<VideoFileInfo> members = bucket.ToList();
            if (members.Count >= 2)
            {
                DuplicateGroup group = BuildGroup(members, DuplicateMatchType.Exact, averageHammingDistance: 0.0);
                exactGroups.Add(group);

                // Keep only the best-ranked representative for Level-2 similarity matching
                // so exact copies do not create duplicate visual clusters.
                level2Pool.Add(group.RecommendedBest);
                foreach (VideoFileInfo member in members)
                {
                    handledInExactBuckets.Add(member);
                }
            }
        }

        foreach (VideoFileInfo video in videos)
        {
            if (!handledInExactBuckets.Contains(video))
            {
                level2Pool.Add(video);
            }
        }

        exactGroups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));

        // --- Level 2: Visually similar videos (duration sliding window + pHash + Union-Find) ---
        List<DuplicateGroup> similarGroups = FindSimilarGroups(level2Pool, settings);

        return (exactGroups, similarGroups);
    }

    private static List<DuplicateGroup> FindSimilarGroups(
        List<VideoFileInfo> candidates,
        AppSettings settings)
    {
        List<VideoFileInfo> eligible = candidates
            .Where(v => v.Metadata is { DurationSeconds: > 0 } &&
                        PerceptualHashService.HasInformativeHashes(v.FrameHashes))
            .OrderBy(v => v.Metadata!.DurationSeconds)
            .ToList();

        int n = eligible.Count;
        if (n < 2)
        {
            return [];
        }

        double toleranceRatio = Math.Clamp(settings.DurationTolerancePercent, 0.0, 50.0) / 100.0;
        double threshold = Math.Clamp(settings.SimilarityThreshold, 0.0, 64.0);

        var dsu = new DisjointSet(n);
        var matchedEdges = new List<(int A, int B, double Distance)>();

        for (int i = 0; i < n; i++)
        {
            VideoFileInfo videoA = eligible[i];
            double durationA = videoA.Metadata!.DurationSeconds;
            ulong[] hashesA = videoA.FrameHashes!;

            // Because eligible is sorted by duration ascending, stop once durationB exceeds tolerance window.
            double maxDurationB = toleranceRatio < 1.0
                ? durationA / (1.0 - toleranceRatio) + 1e-6
                : double.MaxValue;

            for (int j = i + 1; j < n; j++)
            {
                VideoFileInfo videoB = eligible[j];
                double durationB = videoB.Metadata!.DurationSeconds;

                if (durationB > maxDurationB)
                {
                    break;
                }

                if (!AreDurationsWithinTolerance(durationA, durationB, toleranceRatio))
                {
                    continue;
                }

                double avgDistance = PerceptualHashService.ComputeAverageHammingDistance(hashesA, videoB.FrameHashes!);
                if (avgDistance <= threshold)
                {
                    dsu.Union(i, j);
                    matchedEdges.Add((i, j, avgDistance));
                }
            }
        }

        if (matchedEdges.Count == 0)
        {
            return [];
        }

        // Group indices by connected component root.
        var components = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int root = dsu.Find(i);
            if (!components.TryGetValue(root, out List<int>? list))
            {
                list = [];
                components[root] = list;
            }

            list.Add(i);
        }

        // Accumulate average edge distance per component.
        var distanceSums = new Dictionary<int, (double Sum, int Count)>();
        foreach (var (a, _, distance) in matchedEdges)
        {
            int root = dsu.Find(a);
            if (distanceSums.TryGetValue(root, out var acc))
            {
                distanceSums[root] = (acc.Sum + distance, acc.Count + 1);
            }
            else
            {
                distanceSums[root] = (distance, 1);
            }
        }

        var similarGroups = new List<DuplicateGroup>();
        foreach (var (root, memberIndices) in components)
        {
            if (memberIndices.Count < 2)
            {
                continue;
            }

            double avgClusterDistance = distanceSums.TryGetValue(root, out var acc) && acc.Count > 0
                ? acc.Sum / acc.Count
                : 0.0;

            List<VideoFileInfo> members = memberIndices.Select(idx => eligible[idx]).ToList();
            similarGroups.Add(BuildGroup(members, DuplicateMatchType.Similar, avgClusterDistance));
        }

        similarGroups.Sort((a, b) =>
        {
            int distCmp = a.AverageHammingDistance.CompareTo(b.AverageHammingDistance);
            return distCmp != 0 ? distCmp : b.ReclaimableBytes.CompareTo(a.ReclaimableBytes);
        });

        return similarGroups;
    }

    private static bool AreDurationsWithinTolerance(double durationA, double durationB, double toleranceRatio)
    {
        double maxDur = Math.Max(durationA, durationB);
        if (maxDur <= 0)
        {
            return false;
        }

        return Math.Abs(durationA - durationB) / maxDur <= toleranceRatio + 1e-9;
    }

    private static DuplicateGroup BuildGroup(
        List<VideoFileInfo> members,
        DuplicateMatchType matchType,
        double averageHammingDistance)
    {
        List<DuplicateCandidate> candidates = members
            .Select(v => new DuplicateCandidate
            {
                Video = v,
                QualityScore = ComputeQualityScore(v)
            })
            .OrderByDescending(c => c.QualityScore)
            .ThenBy(c => c.Video.IsInRootFolder ? 1 : 0) // Prefer already-triaged files in subfolders over Root
            .ThenBy(c => c.Video.LastWriteTimeUtc)        // Then prefer the oldest original copy
            .ThenBy(c => c.Video.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count > 0)
        {
            candidates[0].IsRecommendedBest = true;
        }

        return new DuplicateGroup
        {
            MatchType = matchType,
            AverageHammingDistance = Math.Round(averageHammingDistance, 2),
            Candidates = candidates
        };
    }

    /// <summary>
    /// Computes a heuristic quality score favoring higher resolution first, then higher bitrate,
    /// with a mild preference for modern efficient codecs and larger file size as tie-breaker.
    /// </summary>
    public static double ComputeQualityScore(VideoFileInfo video)
    {
        VideoMetadata? meta = video.Metadata;
        if (meta is null)
        {
            return video.FileSizeBytes / (1024.0 * 1024.0);
        }

        // Megapixels dominate ranking (e.g., 4K ~ 8.3 MP, 1080p ~ 2.07 MP, 720p ~ 0.92 MP).
        double megapixels = meta.PixelCount / 1_000_000.0;
        double resolutionScore = megapixels * 1000.0;

        // Effective bitrate weighted by codec efficiency (log-scaled to avoid huge uncompressed files beating 4K).
        double codecFactor = GetCodecEfficiencyFactor(meta.VideoCodec);
        double effectiveBitrateKbps = meta.BitrateKbps * codecFactor;
        double bitrateScore = effectiveBitrateKbps > 0
            ? Math.Log10(effectiveBitrateKbps + 1.0) * 100.0
            : 0.0;

        double sizeTieBreaker = Math.Log10(Math.Max(1L, video.FileSizeBytes)) * 5.0;

        return resolutionScore + bitrateScore + sizeTieBreaker;
    }

    private static double GetCodecEfficiencyFactor(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return 1.0;
        }

        return codec.ToLowerInvariant() switch
        {
            "av1" => 1.35,
            "hevc" or "h265" => 1.25,
            "vp9" => 1.20,
            "h264" or "avc" or "avc1" => 1.00,
            "vp8" => 0.90,
            "mpeg4" or "msmpeg4v3" or "wmv3" => 0.75,
            _ => 0.85
        };
    }

    private sealed class DisjointSet
    {
        private readonly int[] _parent;
        private readonly int[] _rank;

        public DisjointSet(int size)
        {
            _parent = new int[size];
            _rank = new int[size];
            for (int i = 0; i < size; i++)
            {
                _parent[i] = i;
            }
        }

        public int Find(int x)
        {
            while (_parent[x] != x)
            {
                _parent[x] = _parent[_parent[x]];
                x = _parent[x];
            }

            return x;
        }

        public void Union(int a, int b)
        {
            int rootA = Find(a);
            int rootB = Find(b);
            if (rootA == rootB)
            {
                return;
            }

            if (_rank[rootA] < _rank[rootB])
            {
                _parent[rootA] = rootB;
            }
            else if (_rank[rootA] > _rank[rootB])
            {
                _parent[rootB] = rootA;
            }
            else
            {
                _parent[rootB] = rootA;
                _rank[rootA]++;
            }
        }
    }
}
