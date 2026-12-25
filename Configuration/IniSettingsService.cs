using System.Globalization;
using System.Text;
using VideoTriage.Models;

namespace VideoTriage.Configuration;

/// <summary>
/// Lightweight, dependency-free INI reader and writer for persisting application settings.
/// </summary>
public sealed class IniSettingsService
{
    private readonly string _iniFilePath;

    public IniSettingsService(string? iniFilePath = null)
    {
        _iniFilePath = string.IsNullOrWhiteSpace(iniFilePath)
            ? Path.Combine(AppContext.BaseDirectory, "settings.ini")
            : iniFilePath;
    }

    public string IniFilePath => _iniFilePath;

    public AppSettings Load()
    {
        var settings = new AppSettings();
        if (!File.Exists(_iniFilePath))
        {
            return settings;
        }

        string currentSection = string.Empty;
        foreach (string rawLine in File.ReadAllLines(_iniFilePath, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line[1..^1].Trim();
                continue;
            }

            int eqIndex = line.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            string key = line[..eqIndex].Trim();
            string value = line[(eqIndex + 1)..].Trim();

            ApplySetting(settings, currentSection, key, value);
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(_iniFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var sb = new StringBuilder();
        sb.AppendLine("; VideoTriage configuration file");
        sb.AppendLine("[General]");
        sb.AppendLine($"RootFolder={settings.RootFolder}");
        sb.AppendLine($"Language={settings.Language}");
        sb.AppendLine($"MaxDegreeOfParallelism={settings.MaxDegreeOfParallelism}");
        sb.AppendLine($"SupportedExtensions={string.Join(',', settings.SupportedExtensions.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))}");
        sb.AppendLine();

        sb.AppendLine("[Deduplication]");
        sb.AppendLine($"SimilarityThreshold={settings.SimilarityThreshold.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"DurationTolerancePercent={settings.DurationTolerancePercent.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine();

        sb.AppendLine("[Shortcuts]");
        foreach (var pair in settings.FolderShortcuts.OrderBy(p => p.Key))
        {
            if (pair.Key is >= 1 and <= 9 && !string.IsNullOrWhiteSpace(pair.Value))
            {
                sb.AppendLine($"{pair.Key}={pair.Value}");
            }
        }

        // Write atomically via temporary file to prevent corruption if interrupted.
        string tempPath = _iniFilePath + ".tmp";
        File.WriteAllText(tempPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, _iniFilePath, overwrite: true);
    }

    private static void ApplySetting(AppSettings settings, string section, string key, string value)
    {
        if (section.Equals("General", StringComparison.OrdinalIgnoreCase))
        {
            if (key.Equals("RootFolder", StringComparison.OrdinalIgnoreCase))
            {
                settings.RootFolder = value;
            }
            else if (key.Equals("Language", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                settings.Language = value.Trim().ToLowerInvariant();
            }
            else if (key.Equals("MaxDegreeOfParallelism", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dop))
            {
                settings.MaxDegreeOfParallelism = Math.Clamp(dop, 1, 16);
            }
            else if (key.Equals("SupportedExtensions", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(value))
            {
                var parsed = value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(ext => ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (parsed.Count > 0)
                {
                    settings.SupportedExtensions = parsed;
                }
            }
        }
        else if (section.Equals("Deduplication", StringComparison.OrdinalIgnoreCase))
        {
            if (key.Equals("SimilarityThreshold", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold))
            {
                settings.SimilarityThreshold = Math.Clamp(threshold, 0.0, 64.0);
            }
            else if (key.Equals("DurationTolerancePercent", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double tolerance))
            {
                settings.DurationTolerancePercent = Math.Clamp(tolerance, 0.0, 50.0);
            }
        }
        else if (section.Equals("Shortcuts", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot) &&
                slot is >= 1 and <= 9 &&
                !string.IsNullOrWhiteSpace(value))
            {
                settings.FolderShortcuts[slot] = value;
            }
        }
    }
}
