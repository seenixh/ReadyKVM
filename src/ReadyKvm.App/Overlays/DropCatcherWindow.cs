using System.Windows;

namespace ReadyKvm.App.Overlays;

/// <summary>
/// Invisible drop target placed under the pointer when it leaves this PC with the left button held.
/// If files are being dragged, the drag-over event reveals their paths. The drop itself is refused, so the
/// source app sees a cancelled drag and nothing is moved locally.
/// </summary>
public sealed class DropCatcherWindow : OverlayWindow
{
    public DropCatcherWindow()
    {
        Title = "Ready KVM drop catcher";
        AllowDrop = true;
        DragEnter += OnDrag;
        DragOver += OnDrag;
        Drop += OnDrop;
    }

    public string[]? Files { get; private set; }

    public void Reset() => Files = null;

    private void OnDrag(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            Files ??= files;
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }
}
