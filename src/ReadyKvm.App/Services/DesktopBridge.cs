using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;
using ReadyKvm.App.Overlays;
using ReadyKvm.Core.Engine;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Windows.Input;

namespace ReadyKvm.App.Services;

/// <summary>Implements the engine's UI needs with small WPF overlay windows. All calls marshal to the UI thread.</summary>
internal sealed class DesktopBridge : IUiBridge
{
    private const int HiderSize = 160;
    private const int CatcherSize = 160;

    private readonly Dispatcher _dispatcher;
    private readonly InputInjector _nudger = new();
    private OverlayWindow? _hider;
    private DropCatcherWindow? _catcher;

    public DesktopBridge(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public KvmEngine? Engine { get; set; }

    public Action<string, string, string?>? NotificationHandler { get; set; }

    /// <summary>Debug switch for the before/after check of the pointer-hiding fix.</summary>
    internal bool NudgeAfterShowingHider { get; set; } = true;

    public void ShowCursorHider(ScreenPoint at) => _dispatcher.BeginInvoke(() =>
    {
        _hider ??= new OverlayWindow { Title = "Ready KVM pointer", Cursor = Cursors.None };
        _hider.PlacePhysical(at.X - (HiderSize / 2), at.Y - (HiderSize / 2), HiderSize, HiderSize);
        NativeMethods.SetCursorPos(at.X, at.Y);

        // Windows only asks a window which pointer to show when the mouse moves over it, and the pointer was
        // already parked here before this window appeared. A one-pixel nudge (marked as ours, so it is never
        // forwarded) makes Windows ask, and the window answers "no pointer".
        if (NudgeAfterShowingHider)
        {
            _nudger.MoveRelative(1, 0);
            _nudger.MoveRelative(-1, 0);
        }
    });

    public void HideCursorHider() => _dispatcher.BeginInvoke(() => _hider?.Hide());

    public Task<IReadOnlyList<string>> CaptureDraggedFilesAsync(ScreenPoint at, TimeSpan timeout) =>
        _dispatcher.InvokeAsync(() => CaptureCoreAsync(at, timeout)).Task.Unwrap();

    public void ShowIncomingDrag(IncomingDrag drag) => _dispatcher.BeginInvoke(() =>
    {
        if (Engine is not null)
        {
            new DragGhostWindow(drag, Engine).Start();
        }
    });

    public void Notify(string title, string message, string? openPath = null) =>
        NotificationHandler?.Invoke(title, message, openPath);

    private async Task<IReadOnlyList<string>> CaptureCoreAsync(ScreenPoint at, TimeSpan timeout)
    {
        var catcher = _catcher ??= new DropCatcherWindow();
        catcher.Reset();
        catcher.PlacePhysical(at.X - (CatcherSize / 2), at.Y - (CatcherSize / 2), CatcherSize, CatcherSize);

        // Wiggle the pointer by a pixel so the drag loop of the source app notices the new window under it.
        var watch = Stopwatch.StartNew();
        var step = 0;
        while (watch.Elapsed < timeout && catcher.Files is null)
        {
            _nudger.MoveRelative(step++ % 2 == 0 ? 2 : -2, 0);
            await Task.Delay(35);
        }

        IReadOnlyList<string> files = catcher.Files ?? Array.Empty<string>();

        // Keep the catcher in place briefly so the button release (the "drop") lands on it and is refused.
        _ = HideLaterAsync(catcher, files.Count > 0 ? 600 : 80);
        return files;
    }

    private static async Task HideLaterAsync(OverlayWindow window, int milliseconds)
    {
        await Task.Delay(milliseconds);
        window.Hide();
    }
}
