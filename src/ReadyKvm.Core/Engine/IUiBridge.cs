using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Core.Engine;

/// <summary>Desktop UI services the engine needs. Implemented by the WPF app; every method must be thread-safe.</summary>
public interface IUiBridge
{
    /// <summary>Hides the local pointer (it is parked here while another PC is being controlled).</summary>
    void ShowCursorHider(ScreenPoint at);

    void HideCursorHider();

    /// <summary>
    /// Places an invisible drop target under the pointer to find out whether files are being dragged.
    /// Returns the dragged file paths, or an empty list if no file drag is in progress.
    /// </summary>
    Task<IReadOnlyList<string>> CaptureDraggedFilesAsync(ScreenPoint at, TimeSpan timeout);

    /// <summary>Shows progress for files being dragged onto this PC and starts the local drag once they arrive.</summary>
    void ShowIncomingDrag(IncomingDrag drag);

    void Notify(string title, string message, string? openPath = null);
}
