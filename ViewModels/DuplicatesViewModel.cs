using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoTriage.Converters;
using VideoTriage.FileOperations;
using VideoTriage.Localization;
using VideoTriage.Models;
using VideoTriage.Persistence;

namespace VideoTriage.ViewModels;

public enum DuplicateFilterMode
{
    All,
    ExactOnly,
    SimilarOnly
}

/// <summary>
/// ViewModel for the Duplicates & Similar Videos tab:
/// displays side-by-side comparison cards with cached 50% static thumbnails and technical metadata,
/// and supports safe Recycle Bin deletion (single candidate or Keep Best).
/// </summary>
public sealed partial class DuplicatesViewModel : ObservableObject
{
    private readonly SafeFileOperationService _fileOperations;
    private readonly IVideoCacheRepository _cacheRepository;
    private readonly PlayerTriageViewModel _triageViewModel;

    private readonly List<DuplicateGroupViewModel> _allGroups = [];

    public DuplicatesViewModel(
        SafeFileOperationService fileOperations,
        IVideoCacheRepository cacheRepository,
        PlayerTriageViewModel triageViewModel)
    {
        _fileOperations = fileOperations;
        _cacheRepository = cacheRepository;
        _triageViewModel = triageViewModel;

        Loc.Instance.PropertyChanged += (_, _) =>
        {
            foreach (DuplicateGroupViewModel g in _allGroups)
            {
                g.RefreshLocalizedText();
            }

            OnPropertyChanged(nameof(SummaryText));
        };
    }

    public ObservableCollection<DuplicateGroupViewModel> FilteredGroups { get; } = [];

    public event Action<VideoFileInfo>? VideoRecycled;
    public event Action<string>? StatusMessagePublished;

    [ObservableProperty]
    private double _similarityThreshold = 10.0;

    [ObservableProperty]
    private double _durationTolerancePercent = 3.0;

    [ObservableProperty]
    private DuplicateFilterMode _selectedFilter = DuplicateFilterMode.All;

    [ObservableProperty]
    private bool _hasAnalyzed;

    [ObservableProperty]
    private bool _isBusy;

    public int ExactGroupCount => _allGroups.Count(g => g.IsExact);

    public int SimilarGroupCount => _allGroups.Count(g => !g.IsExact);

    public string SummaryText
    {
        get
        {
            if (!HasAnalyzed)
            {
                return Loc.T("DupPromptInitial");
            }

            long reclaimable = _allGroups.Sum(g => g.ReclaimableBytes);
            return _allGroups.Count == 0
                ? Loc.T("DupNoneFound")
                : Loc.F("DupSummaryFmt", ExactGroupCount, SimilarGroupCount, FileSizeConverter.FormatBytes(reclaimable));
        }
    }

    public bool ShowEmptyState => FilteredGroups.Count == 0;

    partial void OnSelectedFilterChanged(DuplicateFilterMode value) => ApplyFilter();

    public void LoadSettings(AppSettings settings)
    {
        SimilarityThreshold = settings.SimilarityThreshold;
        DurationTolerancePercent = settings.DurationTolerancePercent;
    }

    public void LoadResult(DeduplicationResult result)
    {
        _allGroups.Clear();
        foreach (DuplicateGroup group in result.AllGroups)
        {
            _allGroups.Add(new DuplicateGroupViewModel(group));
        }

        HasAnalyzed = true;
        ApplyFilter();
        NotifyStatsChanged();
    }

    public void Clear()
    {
        _allGroups.Clear();
        FilteredGroups.Clear();
        HasAnalyzed = false;
        NotifyStatsChanged();
    }

    /// <summary>
    /// Removes a video that was recycled from the Triage tab from any active duplicate group.
    /// </summary>
    public void RemoveVideoReference(VideoFileInfo video)
    {
        bool changed = false;
        for (int i = _allGroups.Count - 1; i >= 0; i--)
        {
            DuplicateGroupViewModel group = _allGroups[i];
            DuplicateCandidateViewModel? match = group.Candidates.FirstOrDefault(c => ReferenceEquals(c.Video, video));
            if (match is not null)
            {
                group.Candidates.Remove(match);
                changed = true;

                if (group.Candidates.Count < 2)
                {
                    _allGroups.RemoveAt(i);
                }
                else
                {
                    group.RecomputeBestCandidate();
                }
            }
        }

        if (changed)
        {
            ApplyFilter();
            NotifyStatsChanged();
        }
    }

    [RelayCommand]
    private async Task RecycleCandidateAsync(DuplicateCandidateViewModel? candidateVm)
    {
        if (candidateVm is null || IsBusy)
        {
            return;
        }

        DuplicateGroupViewModel? parentGroup = _allGroups.FirstOrDefault(g => g.Candidates.Contains(candidateVm));
        if (parentGroup is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await RecycleSingleVideoCoreAsync(candidateVm.Video);

            parentGroup.Candidates.Remove(candidateVm);
            if (parentGroup.Candidates.Count < 2)
            {
                _allGroups.Remove(parentGroup);
                FilteredGroups.Remove(parentGroup);
            }
            else
            {
                parentGroup.RecomputeBestCandidate();
            }

            NotifyStatsChanged();
            StatusMessagePublished?.Invoke(Loc.F("StatusRecycledFmt", candidateVm.FileName));
        }
        catch (Exception ex)
        {
            StatusMessagePublished?.Invoke($"Errore invio al Cestino: {ex.Message}");
            MessageBox.Show(
                $"Impossibile inviare il file nel Cestino:\n{ex.Message}",
                "Errore eliminazione",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task KeepBestRecycleOthersAsync(DuplicateGroupViewModel? groupVm)
    {
        if (groupVm is null || IsBusy || groupVm.Candidates.Count < 2)
        {
            return;
        }

        List<DuplicateCandidateViewModel> toRecycle = groupVm.Candidates.Where(c => !c.IsRecommendedBest).ToList();
        if (toRecycle.Count == 0)
        {
            toRecycle = groupVm.Candidates.Skip(1).ToList();
        }

        MessageBoxResult confirm = MessageBox.Show(
            Loc.F("ConfirmKeepBestMsgFmt", toRecycle.Count, groupVm.Candidates[0].FullPath),
            Loc.T("ConfirmKeepBestTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        int recycledCount = 0;

        try
        {
            foreach (DuplicateCandidateViewModel candidate in toRecycle)
            {
                await RecycleSingleVideoCoreAsync(candidate.Video);
                groupVm.Candidates.Remove(candidate);
                recycledCount++;
            }

            if (groupVm.Candidates.Count < 2)
            {
                _allGroups.Remove(groupVm);
                FilteredGroups.Remove(groupVm);
            }
            else
            {
                groupVm.RecomputeBestCandidate();
            }

            NotifyStatsChanged();
            StatusMessagePublished?.Invoke(Loc.F("StatusRecycledGroupFmt", recycledCount));
        }
        catch (Exception ex)
        {
            StatusMessagePublished?.Invoke($"Errore durante l'eliminazione del gruppo: {ex.Message}");
            MessageBox.Show(
                $"Eliminati {recycledCount} file, poi si è verificato un errore:\n{ex.Message}",
                "Errore eliminazione",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RecycleSingleVideoCoreAsync(VideoFileInfo video)
    {
        // Release LibVLC handle if this file is currently open in the Player tab.
        await _triageViewModel.ReleaseIfLoadedAsync(video.FullPath);

        // Send to Windows Recycle Bin (never hard delete).
        await _fileOperations.SendToRecycleBinAsync(video.FullPath);
        await _cacheRepository.RemoveAsync(video.FullPath);

        // Synchronize Triage queue and global video collection.
        await _triageViewModel.HandleExternalVideoDeletedAsync(video);
        VideoRecycled?.Invoke(video);
    }

    private void ApplyFilter()
    {
        FilteredGroups.Clear();
        IEnumerable<DuplicateGroupViewModel> query = SelectedFilter switch
        {
            DuplicateFilterMode.ExactOnly => _allGroups.Where(g => g.IsExact),
            DuplicateFilterMode.SimilarOnly => _allGroups.Where(g => !g.IsExact),
            _ => _allGroups
        };

        foreach (DuplicateGroupViewModel g in query)
        {
            FilteredGroups.Add(g);
        }

        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private void NotifyStatsChanged()
    {
        OnPropertyChanged(nameof(ExactGroupCount));
        OnPropertyChanged(nameof(SimilarGroupCount));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ShowEmptyState));
    }
}
