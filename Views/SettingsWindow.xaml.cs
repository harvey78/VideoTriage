using System.Globalization;
using System.Windows;
using VideoTriage.Localization;
using VideoTriage.Models;
using VideoTriage.Scanning;

namespace VideoTriage.Views;

public partial class SettingsWindow : Window
{
    private readonly string _autoOption;
    private readonly AppSettings _settings;
    private readonly List<ShortcutSlotItem> _shortcutSlots = [];

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _autoOption = Loc.T("ShortcutAuto");

        LanguageComboBox.ItemsSource = Loc.SupportedLanguages;
        LanguageComboBox.SelectedValue = string.IsNullOrWhiteSpace(settings.Language) ? "auto" : settings.Language;

        SimilarityThresholdBox.Text = settings.SimilarityThreshold.ToString("0.##", CultureInfo.InvariantCulture);
        DurationToleranceBox.Text = settings.DurationTolerancePercent.ToString("0.##", CultureInfo.InvariantCulture);
        ParallelismBox.Text = settings.MaxDegreeOfParallelism.ToString(CultureInfo.InvariantCulture);

        List<string> folderNames = VideoScannerService
            .GetFirstLevelSubfolders(settings.RootFolder)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();

        foreach (string savedFolder in settings.FolderShortcuts.Values)
        {
            if (!folderNames.Contains(savedFolder, StringComparer.OrdinalIgnoreCase))
            {
                folderNames.Add(savedFolder);
            }
        }

        List<string> options = [_autoOption, .. folderNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];

        for (int key = 1; key <= 9; key++)
        {
            string selected = settings.FolderShortcuts.TryGetValue(key, out string? saved) && !string.IsNullOrWhiteSpace(saved)
                ? saved
                : _autoOption;

            _shortcutSlots.Add(new ShortcutSlotItem
            {
                Key = key,
                KeyLabel = Loc.F("ShortcutKeyFmt", key),
                AvailableFolders = options,
                SelectedFolder = selected
            });
        }

        ShortcutsItemsControl.ItemsSource = _shortcutSlots;
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (LanguageComboBox.SelectedValue is string langCode && !string.IsNullOrWhiteSpace(langCode))
        {
            _settings.Language = langCode;
        }

        if (double.TryParse(SimilarityThresholdBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold))
        {
            _settings.SimilarityThreshold = Math.Clamp(threshold, 0.0, 64.0);
        }

        if (double.TryParse(DurationToleranceBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double tolerance))
        {
            _settings.DurationTolerancePercent = Math.Clamp(tolerance, 0.0, 50.0);
        }

        if (int.TryParse(ParallelismBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dop))
        {
            _settings.MaxDegreeOfParallelism = Math.Clamp(dop, 1, 16);
        }

        _settings.FolderShortcuts.Clear();
        foreach (ShortcutSlotItem slot in _shortcutSlots)
        {
            if (!string.IsNullOrWhiteSpace(slot.SelectedFolder) &&
                !slot.SelectedFolder.Equals(_autoOption, StringComparison.Ordinal))
            {
                _settings.FolderShortcuts[slot.Key] = slot.SelectedFolder;
            }
        }

        DialogResult = true;
        Close();
    }

    private sealed class ShortcutSlotItem
    {
        public int Key { get; init; }
        public required string KeyLabel { get; init; }
        public required List<string> AvailableFolders { get; init; }
        public required string SelectedFolder { get; set; }
    }
}
