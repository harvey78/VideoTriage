namespace VideoTriage.Models;

/// <summary>
/// Represents a scanned video file with cached hash, technical metadata, perceptual hashes, and optional thumbnail.
/// </summary>
public sealed class VideoFileInfo
{
    public required string FullPath { get; set; }

    public string FileName => Path.GetFileName(FullPath);

    public string DirectoryPath => Path.GetDirectoryName(FullPath) ?? string.Empty;

    /// <summary>
    /// True when the file resides directly inside the selected Root Folder (eligible for the Triage queue).
    /// </summary>
    public bool IsInRootFolder { get; set; }

    public long FileSizeBytes { get; set; }

    public DateTime LastWriteTimeUtc { get; set; }

    /// <summary>
    /// Fast partial SHA-256 hash computed over file length + first 1 MB + last 1 MB.
    /// </summary>
    public string? PartialHash { get; set; }

    public VideoMetadata? Metadata { get; set; }

    /// <summary>
    /// Perceptual hashes (64-bit dHash) computed on sampled frames (populated in deduplication module).
    /// </summary>
    public ulong[]? FrameHashes { get; set; }

    /// <summary>
    /// Cached static JPEG thumbnail (frame at 50% duration) for duplicate comparison UI.
    /// </summary>
    public byte[]? ThumbnailJpeg { get; set; }

    /// <summary>
    /// Non-null if ffprobe or hashing failed for this file.
    /// </summary>
    public string? ProbeError { get; set; }
}
