using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Engine;

public enum IncomingDragState
{
    /// <summary>Files are being copied from the source PC.</summary>
    Transferring,

    /// <summary>Files are here and the button is still held: the UI should start a local drag.</summary>
    Ready,

    /// <summary>A local OLE drag with the received files is in progress.</summary>
    Dragging,

    /// <summary>The drag ended (dropped or cancelled).</summary>
    Finished,

    /// <summary>The button was released before the files arrived; they were saved to the received-files folder.</summary>
    Saved,

    Failed,
}

/// <summary>Files dragged from another PC onto this one.</summary>
public sealed class IncomingDrag
{
    private readonly object _gate = new();
    private int _saveClaimed;

    public IncomingDrag(Guid dragId, Guid sourceId, string sourceName, FileManifest files, bool isLocalTarget, string stagingDirectory)
    {
        DragId = dragId;
        SourceId = sourceId;
        SourceName = sourceName;
        Files = files;
        IsLocalTarget = isLocalTarget;
        StagingDirectory = stagingDirectory;
    }

    public Guid DragId { get; }

    public Guid SourceId { get; }

    public string SourceName { get; }

    public FileManifest Files { get; }

    /// <summary>True when this PC owns the physical mouse (the drag came back to the controlling PC).</summary>
    public bool IsLocalTarget { get; }

    public string StagingDirectory { get; }

    public double Progress { get; private set; }

    public IncomingDragState State { get; private set; } = IncomingDragState.Transferring;

    public bool ButtonReleased { get; private set; }

    public IReadOnlyList<string> Paths { get; private set; } = Array.Empty<string>();

    public string? Error { get; private set; }

    public bool IsDone => State is IncomingDragState.Finished or IncomingDragState.Saved or IncomingDragState.Failed;

    public event Action<IncomingDrag>? Changed;

    internal void SetProgress(double value)
    {
        Progress = value;
        Changed?.Invoke(this);
    }

    internal void SetReady(IReadOnlyList<string> paths) => Transition(IncomingDragState.Ready, () => Paths = paths);

    internal bool TryStartDragging()
    {
        lock (_gate)
        {
            if (ButtonReleased || State != IncomingDragState.Ready)
            {
                return false;
            }

            State = IncomingDragState.Dragging;
        }

        Changed?.Invoke(this);
        return true;
    }

    /// <summary>Marks the button as released. Returns the state at the moment of release.</summary>
    internal IncomingDragState MarkReleased()
    {
        IncomingDragState state;
        lock (_gate)
        {
            ButtonReleased = true;
            state = State;
        }

        Changed?.Invoke(this);
        return state;
    }

    /// <summary>Ensures received files are saved only once when release and arrival race.</summary>
    internal bool TryClaimSave() => Interlocked.Exchange(ref _saveClaimed, 1) == 0;

    internal void SetFinished() =>Transition(IncomingDragState.Finished, null);

    internal void SetSaved(IReadOnlyList<string> paths) => Transition(IncomingDragState.Saved, () => Paths = paths);

    internal void SetFailed(string error) => Transition(IncomingDragState.Failed, () => Error = error);

    private void Transition(IncomingDragState state, Action? apply)
    {
        lock (_gate)
        {
            if (IsDone)
            {
                return;
            }

            apply?.Invoke();
            State = state;
        }

        Changed?.Invoke(this);
    }
}
