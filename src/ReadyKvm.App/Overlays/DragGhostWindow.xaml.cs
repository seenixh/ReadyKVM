using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Engine;
using ReadyKvm.Windows.Input;

namespace ReadyKvm.App.Overlays;

/// <summary>
/// Follows the pointer while files dragged from another PC are copied over. Once they have arrived it starts
/// a real Windows drag with the received files, so they can be dropped into Explorer, the desktop or any app.
/// </summary>
public partial class DragGhostWindow : OverlayWindow
{
    private readonly IncomingDrag _drag;
    private readonly KvmEngine _engine;
    private readonly DispatcherTimer _follow;
    private bool _dragStarted;
    private bool _firstQuery;
    private bool _closing;

    public DragGhostWindow(IncomingDrag drag, KvmEngine engine)
    {
        InitializeComponent();
        _drag = drag;
        _engine = engine;
        _follow = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render, (_, _) => FollowPointer(), Dispatcher);
        Glyph.Text = drag.Files.TopLevelNames.Count == 1 && drag.Files.FileCount == 1 ? "" : "";
        drag.Changed += _ => Dispatcher.BeginInvoke(Update);
    }

    public void Start()
    {
        Show();
        ClickThrough = true;
        FollowPointer();
        _follow.Start();
        Update();
    }

    private void FollowPointer()
    {
        var p = DisplayInfo.GetCursorPosition();
        MovePhysical(p.X + 8, p.Y + 12);
    }

    private void Update()
    {
        if (_closing)
        {
            return;
        }

        var files = _drag.Files;
        TitleText.Text = files.Describe();
        Progress.Value = _drag.Progress;

        switch (_drag.State)
        {
            case IncomingDragState.Transferring:
                DetailText.Text = $"From {_drag.SourceName} · {_drag.Progress:P0} of {FormatSize(files.TotalBytes)}";
                break;
            case IncomingDragState.Ready:
                DetailText.Text = $"From {_drag.SourceName} · ready to drop";
                if (!_dragStarted)
                {
                    _dragStarted = true;
                    Dispatcher.BeginInvoke(BeginOleDragAsync);
                }

                break;
            case IncomingDragState.Dragging:
                DetailText.Text = "Release to drop here";
                Progress.Visibility = Visibility.Collapsed;
                break;
            case IncomingDragState.Saved:
                DetailText.Text = "Saved to your received files folder";
                Progress.Visibility = Visibility.Collapsed;
                CloseAfter(TimeSpan.FromSeconds(2));
                break;
            case IncomingDragState.Failed:
                DetailText.Text = _drag.Error ?? "Transfer failed";
                Progress.Visibility = Visibility.Collapsed;
                CloseAfter(TimeSpan.FromSeconds(3));
                break;
            case IncomingDragState.Finished:
                CloseAfter(TimeSpan.Zero);
                break;
        }
    }

    private async void BeginOleDragAsync()
    {
        var started = false;
        try
        {
            // Put the ghost under the pointer so the button press lands on it rather than on another window.
            _follow.Stop();
            ClickThrough = false;
            var p = DisplayInfo.GetCursorPosition();
            MovePhysical(p.X - 30, p.Y - 30);
            await Task.Delay(40);

            if (!_engine.BeginIncomingOleDrag(_drag))
            {
                // The button was already released: the engine saves the files instead.
                ClickThrough = true;
                FollowPointer();
                _follow.Start();
                return;
            }

            started = true;
            await Task.Delay(70);

            var paths = new StringCollection();
            paths.AddRange(_drag.Paths.ToArray());
            var data = new DataObject();
            data.SetFileDropList(paths);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1))); // DROPEFFECT_COPY

            _firstQuery = true;
            QueryContinueDrag += OnQueryContinueDrag;
            DragDrop.DoDragDrop(this, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Log.Error("Starting the drop failed", ex);
        }
        finally
        {
            QueryContinueDrag -= OnQueryContinueDrag;
            if (started)
            {
                _engine.CompleteIncomingDrag(_drag);
                CloseAfter(TimeSpan.Zero);
            }
        }
    }

    private void OnQueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (!_firstQuery)
        {
            return;
        }

        // The drag is live: get out of the way so the window under the pointer becomes the drop target.
        _firstQuery = false;
        ClickThrough = true;
        FollowPointer();
        _follow.Start();
    }

    private async void CloseAfter(TimeSpan delay)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }

        _follow.Stop();
        Close();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };
}
