using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoTriage.Converters;
using VideoTriage.FileOperations;
using VideoTriage.Localization;
using VideoTriage.Models;
using VideoTriage.Persistence;
using VideoTriage.Services;

namespace VideoTriage.ViewModels;

/// <summary>
/// ViewModel for the Player & Rapid Triage tab:
/// manages the oldest-first root-only video queue, LibVLC playback controls,
/// dynamic first-level subfolder buttons (keys 1..9), safe file-lock release, and session Undo.
/// </summary>
public sealed partial class PlayerTriageViewModel : ObservableObject
{
    private readonly VlcPlayerController _playerController;
    private readonly SafeFileOperationService _fileOperations;
    private readonly IVideoCacheRepository _cacheRepository;
    private readonly TriageUndoStack _undoStack;

    public PlayerTriageViewModel(
        VlcPlayerController playerController,
        SafeFileOperationService fileOperations,
        IVideoCacheRepository cacheRepository,
        TriageUndoStack undoStack)
    {
        _playerController = playerController;
        _fileOperations = fileOperations;
        _cacheRepository = cacheRepository;
        _undoStack = undoStack;

        _playerController.TimeChanged += OnPlayerTimeChanged;
        _playerController.LengthChanged += OnPlayerLengthChanged;
        _playerController.PlaybackStateChanged += OnPlayerStateChanged;
        _playerController.PlaybackError += OnPlayerError;

        Loc.Instance.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PlayPauseButtonLabel));
            OnPropertyChanged(nameof(MuteButtonLabel));
            OnPropertyChanged(nameof(CurrentVideoDisplayName));
            OnPropertyChanged(nameof(QueueCounterText));
            OnPropertyChanged(nameof(CurrentVideoMetadataSummary));
            RefreshUndoState();
        };
        RefreshUndoState();
    }

    public VlcPlayerController PlayerController => _playerController;

    public ObservableCollection<VideoFileInfo> Queue { get; } = [];

    public ObservableCollection<SubfolderButtonItem> SubfolderButtons { get; } = [];

    public IReadOnlyList<float> AvailablePlaybackRates { get; } = [1.0f, 2.0f, 3.0f, 4.0f, 5.0f];

    public event Action<string>? StatusMessagePublished;
    public event Action<VideoFileInfo>? VideoDeletedExternally;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayPauseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SeekBackwardCommand))]
    [NotifyCanExecuteChangedFor(nameof(SeekForwardCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCurrentToRecycleBinCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextVideoCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousVideoCommand))]
    private VideoFileInfo? _currentVideo;

    [ObservableProperty]
    private int _currentIndex = -1;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private int _volume = 80;

    [ObservableProperty]
    private float _playbackRate = 1.0f;

    [ObservableProperty]
    private long _currentTimeMs;

    [ObservableProperty]
    private long _totalDurationMs;

    [ObservableProperty]
    private bool _isFileOperationInProgress;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UndoLastMoveCommand))]
    private bool _canUndo;

    [ObservableProperty]
    private string _undoTooltip = "Nessuno spostamento da annullare";

    public bool IsUserSeeking { get; set; }

    public bool HasCurrentVideo => CurrentVideo is not null;

    public bool IsQueueEmpty => Queue.Count == 0;

    public string PlayPauseButtonLabel => IsPlaying ? Loc.T("BtnPause") : Loc.T("BtnPlay");

    public string MuteButtonLabel => IsMuted ? Loc.T("BtnMute") : Loc.T("BtnAudio");

    public string CurrentVideoDisplayName => CurrentVideo?.FileName ?? Loc.T("NoVideoSelected");

    public string CurrentTimeDisplay => VideoDurationConverter.FormatSeconds(CurrentTimeMs / 1000.0);

    public string TotalDurationDisplay => VideoDurationConverter.FormatSeconds(TotalDurationMs / 1000.0);

    public string QueueCounterText => CurrentVideo is null || Queue.Count == 0
        ? Loc.T("NoVideoInQueue")
        : Loc.F("QueueCounterFmt", CurrentIndex + 1, Queue.Count);

    public string CurrentVideoMetadataSummary
    {
        get
        {
            if (CurrentVideo is null)
            {
                return string.Empty;
            }

            string dateText = CurrentVideo.LastWriteTimeUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            string sizeText = FileSizeConverter.FormatBytes(CurrentVideo.FileSizeBytes);
            string dateLabel = Loc.T("DateLabel");
            if (CurrentVideo.Metadata is { } meta)
            {
                string codec = string.IsNullOrWhiteSpace(meta.VideoCodec) ? "N/D" : meta.VideoCodec.ToUpperInvariant();
                return $"{meta.ResolutionLabel}  •  {codec}  •  {sizeText}  •  {dateLabel}: {dateText}";
            }

            return $"{sizeText}  •  {dateLabel}: {dateText}";
        }
    }

    partial void OnCurrentVideoChanged(VideoFileInfo? value)
    {
        OnPropertyChanged(nameof(HasCurrentVideo));
        OnPropertyChanged(nameof(CurrentVideoDisplayName));
        OnPropertyChanged(nameof(QueueCounterText));
        OnPropertyChanged(nameof(CurrentVideoMetadataSummary));
        MoveToSubfolderCommand.NotifyCanExecuteChanged();
    }

    partial void OnCurrentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(QueueCounterText));
        NextVideoCommand.NotifyCanExecuteChanged();
        PreviousVideoCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsPlayingChanged(bool value) =>
        OnPropertyChanged(nameof(PlayPauseButtonLabel));

    partial void OnIsMutedChanged(bool value)
    {
        _playerController.SetMute(value);
        OnPropertyChanged(nameof(MuteButtonLabel));
    }

    partial void OnVolumeChanged(int value) =>
        _playerController.SetVolume(value);

    partial void OnPlaybackRateChanged(float value) =>
        _playerController.SetRate(value);

    partial void OnCurrentTimeMsChanged(long value) =>
        OnPropertyChanged(nameof(CurrentTimeDisplay));

    partial void OnTotalDurationMsChanged(long value) =>
        OnPropertyChanged(nameof(TotalDurationDisplay));

    partial void OnIsFileOperationInProgressChanged(bool value)
    {
        MoveToSubfolderCommand.NotifyCanExecuteChanged();
        UndoLastMoveCommand.NotifyCanExecuteChanged();
        DeleteCurrentToRecycleBinCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Populates the Triage queue strictly with root-level videos ordered oldest-first (LastWriteTimeUtc)
    /// and starts playing the oldest file automatically.
    /// </summary>
    public async Task LoadScanResultAsync(ScanResult scanResult, AppSettings settings, bool clearUndoStack = true)
    {
        await _playerController.StopAndReleaseAsync();

        if (clearUndoStack)
        {
            _undoStack.Clear();
            RefreshUndoState();
        }

        Queue.Clear();
        foreach (VideoFileInfo video in scanResult.RootTriageQueue)
        {
            Queue.Add(video);
        }

        RefreshSubfolders(scanResult.FirstLevelSubfolders, settings);
        OnPropertyChanged(nameof(IsQueueEmpty));

        if (Queue.Count > 0)
        {
            await LoadVideoAtIndexAsync(0);
        }
        else
        {
            CurrentIndex = -1;
            CurrentVideo = null;
            CurrentTimeMs = 0;
            TotalDurationMs = 0;
        }
    }

    /// <summary>
    /// Rebuilds the dynamic first-level subfolder button list and applies keyboard shortcuts 1..9.
    /// </summary>
    public void RefreshSubfolders(IReadOnlyList<string> subfolderPaths, AppSettings settings)
    {
        SubfolderButtons.Clear();

        // Map explicit user-configured shortcuts first.
        var assignedByFolder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usedKeys = new HashSet<int>();

        foreach (var (slot, folderName) in settings.FolderShortcuts.OrderBy(kv => kv.Key))
        {
            if (slot is >= 1 and <= 9 &&
                !string.IsNullOrWhiteSpace(folderName) &&
                !usedKeys.Contains(slot) &&
                !assignedByFolder.ContainsKey(folderName))
            {
                assignedByFolder[folderName] = slot;
                usedKeys.Add(slot);
            }
        }

        // Auto-assign remaining free keys 1..9 to subfolders without explicit shortcuts.
        int nextAutoKey = 1;
        foreach (string folderPath in subfolderPaths)
        {
            string name = Path.GetFileName(folderPath);
            int? key = null;

            if (assignedByFolder.TryGetValue(name, out int configuredKey))
            {
                key = configuredKey;
            }
            else
            {
                while (nextAutoKey <= 9 && usedKeys.Contains(nextAutoKey))
                {
                    nextAutoKey++;
                }

                if (nextAutoKey <= 9)
                {
                    key = nextAutoKey;
                    usedKeys.Add(nextAutoKey);
                    nextAutoKey++;
                }
            }

            SubfolderButtons.Add(new SubfolderButtonItem
            {
                FolderName = name,
                FullPath = folderPath,
                ShortcutKey = key
            });
        }
    }

    public async Task LoadVideoAtIndexAsync(int index)
    {
        if (index < 0 || index >= Queue.Count)
        {
            await _playerController.StopAndReleaseAsync();
            CurrentIndex = -1;
            CurrentVideo = null;
            CurrentTimeMs = 0;
            TotalDurationMs = 0;
            OnPropertyChanged(nameof(IsQueueEmpty));
            return;
        }

        VideoFileInfo target = Queue[index];
        CurrentIndex = index;
        CurrentVideo = target;
        CurrentTimeMs = 0;
        TotalDurationMs = target.Metadata is { DurationSeconds: > 0 } meta
            ? (long)(meta.DurationSeconds * 1000.0)
            : 0;
        OnPropertyChanged(nameof(IsQueueEmpty));

        await _playerController.LoadAndPlayAsync(target.FullPath, Volume, IsMuted, PlaybackRate);
    }

    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private void TogglePlayPause() => _playerController.TogglePlayPause();

    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private void SeekBackward() => _playerController.SeekRelative(-5000);

    [RelayCommand(CanExecute = nameof(CanControlPlayer))]
    private void SeekForward() => _playerController.SeekRelative(5000);

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    public void CommitSeek(long targetMs)
    {
        CurrentTimeMs = targetMs;
        _playerController.SeekTo(targetMs);
    }

    public void SeekByFraction(double fraction)
    {
        if (CurrentVideo is null)
        {
            return;
        }

        long newTime = _playerController.SeekByFraction(fraction, TotalDurationMs);
        CurrentTimeMs = newTime;
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextVideoAsync()
    {
        if (CurrentIndex + 1 < Queue.Count)
        {
            await LoadVideoAtIndexAsync(CurrentIndex + 1);
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private async Task PreviousVideoAsync()
    {
        if (CurrentIndex - 1 >= 0)
        {
            await LoadVideoAtIndexAsync(CurrentIndex - 1);
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveCurrentVideo))]
    private async Task MoveToSubfolderAsync(SubfolderButtonItem? targetFolder)
    {
        if (targetFolder is null || CurrentVideo is null || IsFileOperationInProgress)
        {
            return;
        }

        IsFileOperationInProgress = true;
        VideoFileInfo videoToMove = CurrentVideo;
        string originalPath = videoToMove.FullPath;

        try
        {
            // 1. Release file handle from LibVLC before physical move on Windows.
            await _playerController.StopAndReleaseAsync();

            // 2. Move physically with collision protection.
            string destinationPath = await _fileOperations
                .MoveToDirectoryAsync(originalPath, targetFolder.FullPath);

            // 3. Update SQLite cache path so metadata/pHash/thumbnail stay warm.
            await _cacheRepository.UpdatePathAsync(originalPath, destinationPath);

            videoToMove.FullPath = destinationPath;
            videoToMove.IsInRootFolder = false;

            // 4. Push to session Undo stack.
            _undoStack.Push(new TriageMoveRecord
            {
                Video = videoToMove,
                OriginalPath = originalPath,
                MovedPath = destinationPath,
                DestinationFolderName = targetFolder.FolderName
            });
            RefreshUndoState();

            // 5. Remove from root triage queue and auto-load the next oldest video.
            int removedIndex = Queue.IndexOf(videoToMove);
            if (removedIndex >= 0)
            {
                Queue.RemoveAt(removedIndex);
            }

            OnPropertyChanged(nameof(IsQueueEmpty));
            PublishStatus(Loc.F("StatusMovedFmt", Path.GetFileName(originalPath), targetFolder.FolderName));

            if (Queue.Count > 0)
            {
                // Always load the oldest remaining video (index 0, or current index if user skipped ahead).
                int nextIdx = Math.Clamp(removedIndex, 0, Queue.Count - 1);
                await LoadVideoAtIndexAsync(nextIdx);
            }
            else
            {
                CurrentIndex = -1;
                CurrentVideo = null;
                CurrentTimeMs = 0;
                TotalDurationMs = 0;
                PublishStatus(Loc.T("StatusTriageDone"));
            }
        }
        catch (Exception ex)
        {
            PublishStatus($"Errore spostamento: {ex.Message}");
            MessageBox.Show(
                $"Impossibile spostare il file:\n{ex.Message}",
                "Errore spostamento",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            // Reload current video if move failed and file is still at original path.
            if (File.Exists(originalPath) && Queue.Contains(videoToMove))
            {
                await _playerController.LoadAndPlayAsync(originalPath, Volume, IsMuted, PlaybackRate);
            }
        }
        finally
        {
            IsFileOperationInProgress = false;
        }
    }

    public async Task TriggerShortcutAsync(int shortcutKey)
    {
        if (IsFileOperationInProgress || CurrentVideo is null)
        {
            return;
        }

        SubfolderButtonItem? button = SubfolderButtons.FirstOrDefault(b => b.ShortcutKey == shortcutKey);
        if (button is not null)
        {
            await MoveToSubfolderAsync(button);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUndoMove))]
    private async Task UndoLastMoveAsync()
    {
        if (IsFileOperationInProgress || !_undoStack.TryPop(out TriageMoveRecord? record) || record is null)
        {
            RefreshUndoState();
            return;
        }

        IsFileOperationInProgress = true;
        try
        {
            await _playerController.StopAndReleaseAsync();

            if (!File.Exists(record.MovedPath))
            {
                PublishStatus(Loc.F("StatusUndoMissingFmt", record.DestinationFolderName));
                RefreshUndoState();
                return;
            }

            string restoredPath = await _fileOperations
                .MoveToUniquePathAsync(record.MovedPath, record.OriginalPath);

            await _cacheRepository.UpdatePathAsync(record.MovedPath, restoredPath);

            record.Video.FullPath = restoredPath;
            record.Video.IsInRootFolder = true;

            // Re-insert into queue keeping chronological LastWriteTimeUtc ascending order.
            int insertIndex = FindChronologicalInsertIndex(record.Video);
            Queue.Insert(insertIndex, record.Video);
            OnPropertyChanged(nameof(IsQueueEmpty));

            RefreshUndoState();
            PublishStatus(Loc.F("StatusUndoDoneFmt", record.Video.FileName));

            await LoadVideoAtIndexAsync(insertIndex);
        }
        catch (Exception ex)
        {
            // Push back onto stack if physical restore failed so user can retry.
            _undoStack.Push(record);
            RefreshUndoState();
            PublishStatus($"Errore annullamento: {ex.Message}");
            MessageBox.Show(
                $"Impossibile annullare l'ultimo spostamento:\n{ex.Message}",
                "Errore Annulla",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsFileOperationInProgress = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveCurrentVideo))]
    private async Task DeleteCurrentToRecycleBinAsync()
    {
        if (CurrentVideo is null || IsFileOperationInProgress)
        {
            return;
        }

        VideoFileInfo video = CurrentVideo;
        IsFileOperationInProgress = true;

        try
        {
            await _playerController.StopAndReleaseAsync();
            await _fileOperations.SendToRecycleBinAsync(video.FullPath);
            await _cacheRepository.RemoveAsync(video.FullPath);

            int removedIndex = Queue.IndexOf(video);
            if (removedIndex >= 0)
            {
                Queue.RemoveAt(removedIndex);
            }

            OnPropertyChanged(nameof(IsQueueEmpty));
            VideoDeletedExternally?.Invoke(video);
            PublishStatus(Loc.F("StatusRecycledFmt", video.FileName));

            if (Queue.Count > 0)
            {
                int nextIdx = Math.Clamp(removedIndex, 0, Queue.Count - 1);
                await LoadVideoAtIndexAsync(nextIdx);
            }
            else
            {
                CurrentIndex = -1;
                CurrentVideo = null;
                CurrentTimeMs = 0;
                TotalDurationMs = 0;
            }
        }
        catch (Exception ex)
        {
            PublishStatus($"Errore invio al Cestino: {ex.Message}");
            MessageBox.Show(
                $"Impossibile spostare nel Cestino:\n{ex.Message}",
                "Errore eliminazione",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsFileOperationInProgress = false;
        }
    }

    /// <summary>
    /// Called before deleting a video from the Duplicates view: releases the player lock if currently playing
    /// and removes the video from the Triage queue if present.
    /// </summary>
    public async Task ReleaseIfLoadedAsync(string filePath)
    {
        if (_playerController.IsFileCurrentlyLoaded(filePath))
        {
            await _playerController.StopAndReleaseAsync();
        }
    }

    /// <summary>
    /// Updates the Triage queue after a video has been recycled from the Duplicates tab.
    /// </summary>
    public async Task HandleExternalVideoDeletedAsync(VideoFileInfo deletedVideo)
    {
        int idx = Queue.IndexOf(deletedVideo);
        if (idx < 0)
        {
            return;
        }

        bool wasCurrent = ReferenceEquals(CurrentVideo, deletedVideo);
        Queue.RemoveAt(idx);
        OnPropertyChanged(nameof(IsQueueEmpty));

        if (wasCurrent)
        {
            if (Queue.Count > 0)
            {
                await LoadVideoAtIndexAsync(Math.Clamp(idx, 0, Queue.Count - 1));
            }
            else
            {
                CurrentIndex = -1;
                CurrentVideo = null;
                CurrentTimeMs = 0;
                TotalDurationMs = 0;
            }
        }
        else if (idx < CurrentIndex)
        {
            CurrentIndex--;
        }
    }

    private int FindChronologicalInsertIndex(VideoFileInfo video)
    {
        for (int i = 0; i < Queue.Count; i++)
        {
            int cmp = video.LastWriteTimeUtc.CompareTo(Queue[i].LastWriteTimeUtc);
            if (cmp < 0 || (cmp == 0 && string.Compare(video.FileName, Queue[i].FileName, StringComparison.OrdinalIgnoreCase) < 0))
            {
                return i;
            }
        }

        return Queue.Count;
    }

    private void RefreshUndoState()
    {
        CanUndo = _undoStack.CanUndo;
        TriageMoveRecord? top = _undoStack.PeekOrDefault();
        UndoTooltip = top is null
            ? Loc.T("UndoNoneTooltip")
            : Loc.F("UndoTooltipFmt", Path.GetFileName(top.OriginalPath), top.DestinationFolderName);
    }

    private bool CanControlPlayer() => CurrentVideo is not null;
    private bool CanMoveCurrentVideo() => CurrentVideo is not null && !IsFileOperationInProgress;
    private bool CanUndoMove() => CanUndo && !IsFileOperationInProgress;
    private bool CanGoNext() => CurrentVideo is not null && CurrentIndex + 1 < Queue.Count;
    private bool CanGoPrevious() => CurrentVideo is not null && CurrentIndex > 0;

    private void OnPlayerTimeChanged(object? sender, long timeMs)
    {
        if (IsUserSeeking)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!IsUserSeeking)
            {
                CurrentTimeMs = Math.Max(0, timeMs);
            }
        });
    }

    private void OnPlayerLengthChanged(object? sender, long lengthMs)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (lengthMs > 0)
            {
                TotalDurationMs = lengthMs;
            }
        });
    }

    private void OnPlayerStateChanged(object? sender, bool playing)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsPlaying = playing;
        });
    }

    private void OnPlayerError(object? sender, string failedPath)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            string name = string.IsNullOrWhiteSpace(failedPath) ? string.Empty : Path.GetFileName(failedPath);
            PublishStatus(Loc.F("StatusPlaybackErrorFmt", name));
        });
    }

    private void PublishStatus(string message) => StatusMessagePublished?.Invoke(message);
}
