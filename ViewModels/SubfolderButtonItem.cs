using CommunityToolkit.Mvvm.ComponentModel;

namespace VideoTriage.ViewModels;

/// <summary>
/// Represents a dynamically generated triage destination button mapped to a first-level subfolder.
/// </summary>
public sealed partial class SubfolderButtonItem : ObservableObject
{
    public required string FolderName { get; init; }

    public required string FullPath { get; init; }

    [ObservableProperty]
    private int? _shortcutKey;

    public string ShortcutBadge => ShortcutKey.HasValue ? $"[{ShortcutKey.Value}]" : string.Empty;

    public bool HasShortcut => ShortcutKey.HasValue;

    partial void OnShortcutKeyChanged(int? value)
    {
        OnPropertyChanged(nameof(ShortcutBadge));
        OnPropertyChanged(nameof(HasShortcut));
    }
}
