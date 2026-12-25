using VideoTriage.Models;

namespace VideoTriage.FileOperations;

/// <summary>
/// In-memory session stack storing Triage move operations for Undo support.
/// </summary>
public sealed class TriageUndoStack
{
    private readonly Stack<TriageMoveRecord> _records = new();

    public int Count => _records.Count;

    public bool CanUndo => _records.Count > 0;

    public void Push(TriageMoveRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _records.Push(record);
    }

    public bool TryPop(out TriageMoveRecord? record) => _records.TryPop(out record);

    public TriageMoveRecord? PeekOrDefault() => _records.Count > 0 ? _records.Peek() : null;

    public void Clear() => _records.Clear();
}
