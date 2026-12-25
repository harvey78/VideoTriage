using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using VideoTriage.Converters;
using VideoTriage.Localization;
using VideoTriage.Models;

namespace VideoTriage.ViewModels;

/// <summary>
/// UI presentation wrapper for a single candidate inside a duplicate/similar group.
/// </summary>
public sealed partial class DuplicateCandidateViewModel : ObservableObject
{
    public DuplicateCandidateViewModel(DuplicateCandidate candidate)
    {
        Candidate = candidate;
    }

    public DuplicateCandidate Candidate { get; }

    public VideoFileInfo Video => Candidate.Video;

    public bool IsRecommendedBest => Candidate.IsRecommendedBest;

    public string FileName => Video.FileName;

    public string FullPath => Video.FullPath;

    public byte[]? ThumbnailJpeg => Video.ThumbnailJpeg;

    public string ResolutionText => Video.Metadata?.ResolutionLabel ?? "N/D";

    public string CodecText => string.IsNullOrWhiteSpace(Video.Metadata?.VideoCodec)
        ? "N/D"
        : Video.Metadata!.VideoCodec.ToUpperInvariant();

    public string BitrateText => Video.Metadata is { BitrateBps: > 0 } m
        ? (m.BitrateKbps >= 1000.0 ? $"{m.BitrateKbps / 1000.0:0.##} Mbps" : $"{m.BitrateKbps:0} kbps")
        : "N/D";

    public string DurationText => VideoDurationConverter.FormatSeconds(Video.Metadata?.DurationSeconds ?? 0.0);

    public string FileSizeText => FileSizeConverter.FormatBytes(Video.FileSizeBytes);

    public string ModifiedDateText => Video.LastWriteTimeUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");

    public void RefreshBestFlag() => OnPropertyChanged(nameof(IsRecommendedBest));
}

/// <summary>
/// UI presentation wrapper for a Level-1 Exact or Level-2 Similar duplicate group.
/// </summary>
public sealed partial class DuplicateGroupViewModel : ObservableObject
{
    public DuplicateGroupViewModel(DuplicateGroup group)
    {
        Group = group;
        MatchType = group.MatchType;
        AverageHammingDistance = group.AverageHammingDistance;

        foreach (DuplicateCandidate c in group.Candidates)
        {
            Candidates.Add(new DuplicateCandidateViewModel(c));
        }
    }

    public DuplicateGroup Group { get; }

    public DuplicateMatchType MatchType { get; }

    public double AverageHammingDistance { get; }

    public ObservableCollection<DuplicateCandidateViewModel> Candidates { get; } = [];

    public bool IsExact => MatchType == DuplicateMatchType.Exact;

    public string BadgeText => IsExact
        ? Loc.T("BadgeExact")
        : Loc.F("BadgeSimilarFmt", AverageHammingDistance);

    public string HeaderSummary =>
        Loc.F("GroupHeaderFmt", Candidates.Count, FileSizeConverter.FormatBytes(ReclaimableBytes));

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(HeaderSummary));
    }

    public long ReclaimableBytes =>
        Candidates.Skip(1).Sum(c => c.Video.FileSizeBytes);

    public void RecomputeBestCandidate()
    {
        for (int i = 0; i < Candidates.Count; i++)
        {
            Candidates[i].Candidate.IsRecommendedBest = i == 0;
            Candidates[i].RefreshBestFlag();
        }

        OnPropertyChanged(nameof(ReclaimableBytes));
        OnPropertyChanged(nameof(HeaderSummary));
    }
}
