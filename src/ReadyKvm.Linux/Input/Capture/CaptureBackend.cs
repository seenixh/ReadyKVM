using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>How one kind of desktop (Wayland, X11) lets Ready KVM see and take this PC's mouse and keyboard.</summary>
internal interface ICaptureBackend : IDisposable
{
    /// <summary>For messages: "Wayland", "X11" or "GNOME".</summary>
    string Name { get; }

    /// <summary>Why this PC's mouse and keyboard can't be used for other PCs, or null while they can.</summary>
    string? Problem { get; }

    /// <summary>Starts watching (on its own thread). Takes effect at once; problems show up in <see cref="Problem"/>.</summary>
    void Start();

    /// <summary>Stops watching and gives back anything it holds.</summary>
    void Stop();

    /// <summary>Takes the mouse and keyboard (the pointer went to another PC).</summary>
    void RequestHold();

    /// <summary>Gives them back, then calls <see cref="CaptureCore.FinishRelease"/> and puts the pointer there.</summary>
    void RequestRelease();

    /// <summary>Moves the real pointer while it's on this PC.</summary>
    void MovePointer(ScreenPoint point);

    /// <summary>Which edges lead to other PCs, or the screens, may have changed.</summary>
    void Refresh();
}

/// <summary>What a capture backend is told about the engine and settings.</summary>
internal sealed class CaptureContext
{
    /// <summary>The edges of this PC's screen that lead to another PC now.</summary>
    public Func<IReadOnlyList<Edge>> LinkedEdges { get; set; } = () => [];

    /// <summary>The "use this PC's mouse and keyboard to control other PCs" setting.</summary>
    public Func<bool> Enabled { get; set; } = () => true;

    /// <summary>The engine's "don't switch in the corners" setting.</summary>
    public Func<bool> BlockCorners { get; set; } = () => true;

    /// <summary>How far from a corner that setting reaches.</summary>
    public Func<int> CornerPixels { get; set; } = () => EdgeStrips.CornerMargin;

    /// <summary>This PC's monitors, in the coordinates other PCs use for it.</summary>
    public Func<IReadOnlyList<ScreenRect>> Monitors { get; set; } = () => [];

    /// <summary>Moves the pointer with Ready KVM's virtual mouse (it reaches the desktop as real input).</summary>
    public Action<ScreenPoint> InjectMove { get; set; } = _ => { };

    /// <summary>The mouse and keyboard couldn't be taken, or the desktop took them back.</summary>
    public Action HoldLost { get; set; } = () => { };
}

/// <summary>
/// Where the thin strips that watch the screen edges go (Wayland), and how a spot on one maps to the coordinates
/// other PCs use for this PC. The desktop places them in its own "logical" coordinates (scaled screens are
/// smaller there), which can differ from the monitor layout Ready KVM reports.
/// </summary>
internal static class EdgeStrips
{
    /// <summary>The corner left free at each end of a strip when switching in corners is blocked (as the engine does), unless the user chose another size.</summary>
    public const int CornerMargin = 24;

    /// <summary>
    /// True when nothing lies beyond <paramref name="edge"/> of <paramref name="output"/>: no other screen touches it.
    /// </summary>
    public static bool IsOuter(IReadOnlyList<ScreenRect> outputs, ScreenRect output, Edge edge) =>
        !outputs.Any(other => other != output && edge switch
        {
            Edge.Left => other.Right == output.Left && Overlaps(other.Top, other.Bottom, output.Top, output.Bottom),
            Edge.Right => other.Left == output.Right && Overlaps(other.Top, other.Bottom, output.Top, output.Bottom),
            Edge.Top => other.Bottom == output.Top && Overlaps(other.Left, other.Right, output.Left, output.Right),
            _ => other.Top == output.Bottom && Overlaps(other.Left, other.Right, output.Left, output.Right),
        });

    /// <summary>The margin at each end of a strip along an edge <paramref name="length"/> long.</summary>
    public static int Margin(int length, bool blockCorners, int corner = CornerMargin) => blockCorners ? Math.Min(corner, length / 4) : 0;

    /// <summary>
    /// The spot on this PC's screen (in Ready KVM's coordinates, exactly on the edge) for a spot on a strip:
    /// <paramref name="along"/> is how far along the strip, from its start (after the margin).
    /// </summary>
    public static ScreenPoint ToScreen(
        IReadOnlyList<ScreenRect> outputs,
        ScreenRect output,
        Edge edge,
        double along,
        int margin,
        IReadOnlyList<ScreenRect> monitors)
    {
        // The spot in the desktop's coordinates.
        double lx, ly;
        switch (edge)
        {
            case Edge.Top:
                (lx, ly) = (output.Left + margin + along, output.Top);
                break;
            case Edge.Bottom:
                (lx, ly) = (output.Left + margin + along, output.Bottom - 1);
                break;
            case Edge.Left:
                (lx, ly) = (output.Left, output.Top + margin + along);
                break;
            default:
                (lx, ly) = (output.Right - 1, output.Top + margin + along);
                break;
        }

        if (monitors.Count == 0)
        {
            return new ScreenPoint((int)lx, (int)ly);
        }

        // Screens are matched in order (left to right, then top to bottom); if the counts differ, the whole
        // desktop is scaled onto all the monitors instead.
        ScreenRect from, to;
        var sortedOutputs = outputs.OrderBy(o => o.Left).ThenBy(o => o.Top).ToList();
        var sortedMonitors = monitors.OrderBy(m => m.Left).ThenBy(m => m.Top).ToList();
        if (sortedOutputs.Count == sortedMonitors.Count && sortedOutputs.IndexOf(output) is var index and >= 0)
        {
            (from, to) = (output, sortedMonitors[index]);
        }
        else
        {
            (from, to) = (ScreenRect.Union(outputs.Count > 0 ? outputs : [output]), ScreenRect.Union(monitors));
        }

        var x = to.Left + (int)Math.Floor((lx - from.Left) * to.Width / Math.Max(1, from.Width));
        var y = to.Top + (int)Math.Floor((ly - from.Top) * to.Height / Math.Max(1, from.Height));
        var found = CursorGeometry.FindMonitor(monitors, x, y);
        var m = monitors[found >= 0 ? found : CursorGeometry.NearestMonitor(monitors, x, y)];
        var point = m.Clamp(x, y);

        // Exactly on the edge, as the pointer is.
        return edge switch
        {
            Edge.Top => point with { Y = m.Top },
            Edge.Bottom => point with { Y = m.Bottom - 1 },
            Edge.Left => point with { X = m.Left },
            _ => point with { X = m.Right - 1 },
        };
    }

    /// <summary>
    /// The other way: a spot in Ready KVM's coordinates, in the desktop's (inside one of <paramref name="outputs"/>),
    /// matched up as <see cref="ToScreen"/> does.
    /// </summary>
    public static (double X, double Y) ToDesktop(IReadOnlyList<ScreenRect> outputs, ScreenPoint point, IReadOnlyList<ScreenRect> monitors)
    {
        if (outputs.Count == 0)
        {
            return (point.X, point.Y);
        }

        double x = point.X, y = point.Y;
        if (monitors.Count > 0)
        {
            ScreenRect from, to;
            var sortedOutputs = outputs.OrderBy(o => o.Left).ThenBy(o => o.Top).ToList();
            var sortedMonitors = monitors.OrderBy(m => m.Left).ThenBy(m => m.Top).ToList();
            var found = CursorGeometry.FindMonitor(sortedMonitors, point.X, point.Y);
            var index = found >= 0 ? found : CursorGeometry.NearestMonitor(sortedMonitors, point.X, point.Y);
            if (sortedOutputs.Count == sortedMonitors.Count)
            {
                (to, from) = (sortedOutputs[index], sortedMonitors[index]);
            }
            else
            {
                (to, from) = (ScreenRect.Union(outputs), ScreenRect.Union(monitors));
            }

            x = to.Left + ((point.X - from.Left) * (double)to.Width / Math.Max(1, from.Width));
            y = to.Top + ((point.Y - from.Top) * (double)to.Height / Math.Max(1, from.Height));
        }

        // On a screen: the nearest one if it's between them.
        var inside = outputs.FirstOrDefault(o => x >= o.Left && x < o.Right && y >= o.Top && y < o.Bottom);
        if (inside == default)
        {
            inside = outputs.MinBy(o => Distance(o, x, y));
        }

        return (Math.Clamp(x, inside.Left, inside.Right - 1), Math.Clamp(y, inside.Top, inside.Bottom - 1));
    }

    private static double Distance(ScreenRect r, double x, double y)
    {
        var dx = Math.Max(Math.Max(r.Left - x, 0), x - (r.Right - 1));
        var dy = Math.Max(Math.Max(r.Top - y, 0), y - (r.Bottom - 1));
        return (dx * dx) + (dy * dy);
    }

    private static bool Overlaps(int a1, int a2, int b1, int b2) => a1 < b2 && b1 < a2;
}
