namespace VideoTriage.Models;

/// <summary>
/// Persistent application settings stored in settings.ini.
/// </summary>
public sealed class AppSettings
{
    public static readonly string[] DefaultSupportedExtensions =
    [
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv",
        ".flv", ".m4v", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp", ".ogv"
    ];

    public string RootFolder { get; set; } = string.Empty;

    /// <summary>
    /// UI language code ("auto", "it", "en", "fr", "de", "es", "pt").
    /// </summary>
    public string Language { get; set; } = "auto";

    /// <summary>
    /// Maximum average Hamming distance across sampled frames (64-bit pHash, 0..64) to consider two videos similar.
    /// </summary>
    public double SimilarityThreshold { get; set; } = 10.0;

    /// <summary>
    /// Allowed duration difference percentage (±%) when comparing candidate similar videos.
    /// </summary>
    public double DurationTolerancePercent { get; set; } = 3.0;

    /// <summary>
    /// Maximum concurrent background workers for hashing, metadata parsing, and LibVLC frame extraction.
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    /// <summary>
    /// Supported video file extensions (normalized to lowercase with leading dot).
    /// </summary>
    public HashSet<string> SupportedExtensions { get; set; } =
        new(DefaultSupportedExtensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional keyboard shortcut bindings (keys 1..9 mapped to first-level subfolder names).
    /// </summary>
    public Dictionary<int, string> FolderShortcuts { get; set; } = new();
}
