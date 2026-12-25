using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using VideoTriage.Configuration;
using VideoTriage.Deduplication;
using VideoTriage.FileOperations;
using VideoTriage.Localization;
using VideoTriage.Models;
using VideoTriage.Scanning;

namespace VideoTriage.ViewModels;

/// <summary>
/// Top-level application ViewModel orchestrating root folder selection, background scanning,
/// duplicate analysis with cancellation/progress, settings persistence, and tab coordination.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly IniSettingsService _iniSettingsService;
    private readonly VideoScannerService _scannerService;
    private readonly DeduplicationService _deduplicationService;
    private readonly SafeFileOperationService _fileOperations;

    private List<VideoFileInfo> _allScannedVideos = [];
    private CancellationTokenSource? _activeOperationCts;

    public MainViewModel(
        IniSettingsService iniSettingsService,
        VideoScannerService scannerService,
        DeduplicationService deduplicationService,
        SafeFileOperationService fileOperations,
        PlayerTriageViewModel triageViewModel,
        DuplicatesViewModel duplicatesViewModel)
    {
        _iniSettingsService = iniSettingsService;
        _scannerService = scannerService;
        _deduplicationService = deduplicationService;
        _fileOperations = fileOperations;

        Triage = triageViewModel;
        Duplicates = duplicatesViewModel;

        Settings = _iniSettingsService.Load();
        Loc.Instance.ApplyLanguage(Settings.Language);
        RootFolder = Settings.RootFolder;
        StatusText = Loc.T("StatusSelectRoot");
        Duplicates.LoadSettings(Settings);

        Triage.StatusMessagePublished += msg => StatusText = msg;
        Triage.VideoDeletedExternally += video =>
        {
            _allScannedVideos.Remove(video);
            Duplicates.RemoveVideoReference(video);
            OnPropertyChanged(nameof(TotalVideosCount));
        };

        Duplicates.StatusMessagePublished += msg => StatusText = msg;
        Duplicates.VideoRecycled += video =>
        {
            _allScannedVideos.Remove(video);
            OnPropertyChanged(nameof(TotalVideosCount));
        };
    }

    public AppSettings Settings { get; }

    public PlayerTriageViewModel Triage { get; }

    public DuplicatesViewModel Duplicates { get; }

    public int TotalVideosCount => _allScannedVideos.Count;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanRootFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateNewSubfolderCommand))]
    private string _rootFolder = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SelectRootFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanRootFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeDuplicatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReclusterDuplicatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelBackgroundOperationCommand))]
    private bool _isBackgroundOperationRunning;

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private int _selectedTabIndex;

    public bool IsTriageTabSelected => SelectedTabIndex == 0;

    public bool IsDuplicatesTabSelected => SelectedTabIndex == 1;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTriageTabSelected));
        OnPropertyChanged(nameof(IsDuplicatesTabSelected));

        // Pause playback when switching away from the Player tab.
        if (value != 0 && Triage.IsPlaying)
        {
            Triage.TogglePlayPauseCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void SelectTriageTab() => SelectedTabIndex = 0;

    [RelayCommand]
    private void SelectDuplicatesTab() => SelectedTabIndex = 1;

    /// <summary>
    /// Automatically scans the saved Root Folder on startup if it exists on disk.
    /// </summary>
    public async Task InitializeOnStartupAsync()
    {
        if (!string.IsNullOrWhiteSpace(Settings.RootFolder) && Directory.Exists(Settings.RootFolder))
        {
            await ScanRootFolderAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartOperation))]
    private async Task SelectRootFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.T("SelectRootDialogTitle"),
            InitialDirectory = Directory.Exists(RootFolder) ? RootFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        RootFolder = dialog.FolderName;
        Settings.RootFolder = dialog.FolderName;
        _iniSettingsService.Save(Settings);

        await ScanRootFolderAsync();
    }

    [RelayCommand(CanExecute = nameof(CanScanRoot))]
    private async Task ScanRootFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(RootFolder) || !Directory.Exists(RootFolder))
        {
            StatusText = Loc.T("StatusRootNotFound");
            return;
        }

        Settings.RootFolder = RootFolder;
        _iniSettingsService.Save(Settings);

        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
        CancellationToken ct = _activeOperationCts.Token;

        IsBackgroundOperationRunning = true;
        IsProgressIndeterminate = true;
        ProgressPercentage = 0;
        Duplicates.Clear();

        var progress = new Progress<ScanProgress>(p =>
        {
            if (p.Phase == ScanPhase.DiscoveringFiles)
            {
                IsProgressIndeterminate = true;
                StatusText = Loc.T("StatusDiscovering");
            }
            else if (p.Phase == ScanPhase.HashingAndProbing)
            {
                IsProgressIndeterminate = false;
                ProgressPercentage = p.Percentage;
                StatusText = Loc.F("StatusScanningFmt", p.ProcessedCount, p.TotalCount, p.CacheHits, p.CurrentFile);
            }
        });

        try
        {
            ScanResult scanResult = await _scannerService.ScanAsync(Settings, progress, ct);
            _allScannedVideos = scanResult.AllVideos.ToList();
            OnPropertyChanged(nameof(TotalVideosCount));
            AnalyzeDuplicatesCommand.NotifyCanExecuteChanged();
            ReclusterDuplicatesCommand.NotifyCanExecuteChanged();

            await Triage.LoadScanResultAsync(scanResult, Settings, clearUndoStack: true);

            string errSuffix = scanResult.ErrorCount > 0 ? Loc.F("StatusScanErrorsFmt", scanResult.ErrorCount) : string.Empty;
            StatusText = Loc.F("StatusScanCompleteFmt", scanResult.AllVideos.Count, scanResult.RootTriageQueue.Count, scanResult.CacheHits, errSuffix);
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.T("StatusScanCancelled");
        }
        catch (Exception ex)
        {
            StatusText = $"Errore scansione: {ex.Message}";
            MessageBox.Show(
                $"Si è verificato un errore durante la scansione:\n{ex.Message}",
                "Errore scansione",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsProgressIndeterminate = false;
            ProgressPercentage = 0;
            IsBackgroundOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAnalyzeDuplicates))]
    private async Task AnalyzeDuplicatesAsync()
    {
        SyncDeduplicationThresholdsToSettings();

        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
        CancellationToken ct = _activeOperationCts.Token;

        IsBackgroundOperationRunning = true;
        IsProgressIndeterminate = false;
        ProgressPercentage = 0;

        var progress = new Progress<ScanProgress>(p =>
        {
            if (p.Phase == ScanPhase.ExtractingFingerprints)
            {
                IsProgressIndeterminate = false;
                ProgressPercentage = p.Percentage;
                StatusText = Loc.F("StatusFingerprintingFmt", p.ProcessedCount, p.TotalCount, p.CacheHits, p.CurrentFile);
            }
            else if (p.Phase == ScanPhase.Clustering)
            {
                IsProgressIndeterminate = p.TotalCount <= 1;
                ProgressPercentage = p.Percentage;
                StatusText = p.TotalCount <= 1
                    ? Loc.T("StatusClustering")
                    : Loc.F("StatusThumbnailsFmt", p.ProcessedCount, p.TotalCount, p.CurrentFile);
            }
        });

        try
        {
            DeduplicationResult result = await _deduplicationService.AnalyzeAsync(_allScannedVideos, Settings, progress, ct);
            Duplicates.LoadResult(result);

            StatusText = Loc.F(
                "StatusDedupCompleteFmt",
                result.ExactGroups.Count,
                result.SimilarGroups.Count,
                result.FingerprintsFromCache,
                result.FingerprintsComputed,
                result.SkippedUniqueDuration,
                result.ThumbnailsGenerated);
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.T("StatusDedupCancelled");
        }
        catch (Exception ex)
        {
            StatusText = $"Errore analisi duplicati: {ex.Message}";
            MessageBox.Show(
                $"Errore durante l'analisi dei duplicati:\n{ex.Message}",
                "Errore deduplica",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsProgressIndeterminate = false;
            ProgressPercentage = 0;
            IsBackgroundOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAnalyzeDuplicates))]
    private async Task ReclusterDuplicatesAsync()
    {
        SyncDeduplicationThresholdsToSettings();

        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
        CancellationToken ct = _activeOperationCts.Token;

        IsBackgroundOperationRunning = true;
        IsProgressIndeterminate = true;
        StatusText = Loc.T("StatusReclustering");

        try
        {
            DeduplicationResult result = await _deduplicationService.ReclusterAsync(_allScannedVideos, Settings, cancellationToken: ct);
            Duplicates.LoadResult(result);
            StatusText = Loc.F("StatusReclusterDoneFmt", result.ExactGroups.Count, result.SimilarGroups.Count);
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.T("StatusDedupCancelled");
        }
        finally
        {
            IsProgressIndeterminate = false;
            IsBackgroundOperationRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsBackgroundOperationRunning))]
    private void CancelBackgroundOperation()
    {
        _activeOperationCts?.Cancel();
        StatusText = Loc.T("StatusCancelling");
    }

    [RelayCommand(CanExecute = nameof(CanCreateSubfolder))]
    private void CreateNewSubfolder(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return;
        }

        try
        {
            string createdPath = _fileOperations.CreateSubfolder(RootFolder, folderName);
            List<string> updatedSubfolders = VideoScannerService.GetFirstLevelSubfolders(RootFolder);
            Triage.RefreshSubfolders(updatedSubfolders, Settings);
            StatusText = Loc.F("StatusCreatedFolderFmt", Path.GetFileName(createdPath));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                Loc.T("NewFolderTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    public void SaveSettingsAndRefresh()
    {
        Loc.Instance.ApplyLanguage(Settings.Language);
        _iniSettingsService.Save(Settings);
        Duplicates.LoadSettings(Settings);

        if (!string.IsNullOrWhiteSpace(RootFolder) && Directory.Exists(RootFolder))
        {
            List<string> subfolders = VideoScannerService.GetFirstLevelSubfolders(RootFolder);
            Triage.RefreshSubfolders(subfolders, Settings);
        }

        StatusText = Loc.T("StatusSettingsSaved");
    }

    private void SyncDeduplicationThresholdsToSettings()
    {
        Settings.SimilarityThreshold = Math.Clamp(Duplicates.SimilarityThreshold, 0.0, 64.0);
        Settings.DurationTolerancePercent = Math.Clamp(Duplicates.DurationTolerancePercent, 0.0, 50.0);
        _iniSettingsService.Save(Settings);
    }

    private bool CanStartOperation() => !IsBackgroundOperationRunning;
    private bool CanScanRoot() => !IsBackgroundOperationRunning && !string.IsNullOrWhiteSpace(RootFolder);
    private bool CanAnalyzeDuplicates() => !IsBackgroundOperationRunning && _allScannedVideos.Count > 0;
    private bool CanCreateSubfolder() => !string.IsNullOrWhiteSpace(RootFolder) && Directory.Exists(RootFolder);
}
