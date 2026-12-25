namespace VideoTriage.Models;

/// <summary>
/// Records a physical move operation performed during Triage so it can be undone in the current session.
/// </summary>
public sealed record TriageMoveRecord
{
    public required VideoFileInfo Video { get; init; }

    public required string OriginalPath { get; init; }

    public required string MovedPath { get; init; }

    public required string DestinationFolderName { get; init; }

    public DateTime MovedAtUtc { get; init; } = DateTime.UtcNow;
}
