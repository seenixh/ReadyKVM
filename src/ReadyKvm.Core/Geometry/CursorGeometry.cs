namespace ReadyKvm.Core.Geometry;

public enum Edge : byte
{
    Left,
    Right,
    Top,
    Bottom,
}

/// <summary>Result of moving a virtual cursor across a machine's monitors.</summary>
public readonly record struct MoveResult(ScreenPoint Position, Edge? Exit);

/// <summary>
/// Pure geometry helpers for moving a cursor across a set of monitors and for deciding
/// when (and where) it should hop to a neighbouring machine.
/// </summary>
public static class CursorGeometry
{
    /// <summary>How far inside the destination screen the cursor lands after a hop.</summary>
    public const int EntryInset = 3;

    public static int FindMonitor(IReadOnlyList<ScreenRect> monitors, int x, int y)
    {
        for (var i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].Contains(x, y))
            {
                return i;
            }
        }

        return -1;
    }

    public static int NearestMonitor(IReadOnlyList<ScreenRect> monitors, int x, int y)
    {
        var best = 0;
        var bestDistance = long.MaxValue;
        for (var i = 0; i < monitors.Count; i++)
        {
            var p = monitors[i].Clamp(x, y);
            long dx = p.X - x, dy = p.Y - y;
            var d = (dx * dx) + (dy * dy);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }

        return best;
    }

    /// <summary>True when no other monitor lies beyond the given edge of <paramref name="monitor"/>.</summary>
    public static bool IsOuterEdge(IReadOnlyList<ScreenRect> monitors, ScreenRect monitor, Edge edge)
    {
        foreach (var other in monitors)
        {
            if (other == monitor)
            {
                continue;
            }

            var beyond = edge switch
            {
                Edge.Left => other.Right <= monitor.Left && Overlaps(other.Top, other.Bottom, monitor.Top, monitor.Bottom),
                Edge.Right => other.Left >= monitor.Right && Overlaps(other.Top, other.Bottom, monitor.Top, monitor.Bottom),
                Edge.Top => other.Bottom <= monitor.Top && Overlaps(other.Left, other.Right, monitor.Left, monitor.Right),
                _ => other.Top >= monitor.Bottom && Overlaps(other.Left, other.Right, monitor.Left, monitor.Right),
            };
            if (beyond)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Moves a virtual cursor (used for the remote machine being controlled) by a delta.
    /// When the move pushes through an outer edge of the desktop, <see cref="MoveResult.Exit"/> is set
    /// and the position is clamped onto that edge.
    /// </summary>
    public static MoveResult Move(IReadOnlyList<ScreenRect> monitors, ScreenPoint from, int dx, int dy)
    {
        if (monitors.Count == 0)
        {
            return new MoveResult(from, null);
        }

        int tx = from.X + dx, ty = from.Y + dy;
        if (FindMonitor(monitors, tx, ty) >= 0)
        {
            return new MoveResult(new ScreenPoint(tx, ty), null);
        }

        var index = FindMonitor(monitors, from.X, from.Y);
        if (index < 0)
        {
            index = NearestMonitor(monitors, from.X, from.Y);
        }

        var m = monitors[index];
        var clamped = m.Clamp(tx, ty);

        var overflowX = tx < m.Left ? m.Left - tx : tx >= m.Right ? tx - (m.Right - 1) : 0;
        var overflowY = ty < m.Top ? m.Top - ty : ty >= m.Bottom ? ty - (m.Bottom - 1) : 0;

        // Sliding onto an adjacent monitor along one axis (diagonal moves across a seam).
        if (overflowX > 0 && FindMonitor(monitors, tx, clamped.Y) >= 0)
        {
            return new MoveResult(new ScreenPoint(tx, clamped.Y), null);
        }

        if (overflowY > 0 && FindMonitor(monitors, clamped.X, ty) >= 0)
        {
            return new MoveResult(new ScreenPoint(clamped.X, ty), null);
        }

        Edge? horizontal = overflowX > 0 ? (tx < m.Left ? Edge.Left : Edge.Right) : null;
        Edge? vertical = overflowY > 0 ? (ty < m.Top ? Edge.Top : Edge.Bottom) : null;

        // Prefer the axis the cursor pushed hardest against.
        var first = overflowX >= overflowY ? horizontal : vertical;
        var second = overflowX >= overflowY ? vertical : horizontal;

        if (first is Edge e1 && IsOuterEdge(monitors, m, e1))
        {
            return new MoveResult(clamped, e1);
        }

        if (second is Edge e2 && IsOuterEdge(monitors, m, e2))
        {
            return new MoveResult(clamped, e2);
        }

        return new MoveResult(clamped, null);
    }

    public static Edge Opposite(Edge edge) => edge switch
    {
        Edge.Left => Edge.Right,
        Edge.Right => Edge.Left,
        Edge.Top => Edge.Bottom,
        _ => Edge.Top,
    };

    /// <summary>How many pixels <paramref name="point"/> is inside <paramref name="bounds"/>, measured from one edge.</summary>
    public static int DistanceFromEdge(ScreenRect bounds, ScreenPoint point, Edge edge) => edge switch
    {
        Edge.Left => point.X - bounds.Left,
        Edge.Right => bounds.Right - 1 - point.X,
        Edge.Top => point.Y - bounds.Top,
        _ => bounds.Bottom - 1 - point.Y,
    };

    /// <summary>True when a point on <paramref name="edge"/> is within <paramref name="guard"/> pixels of that monitor's corner.</summary>
    public static bool IsNearCorner(IReadOnlyList<ScreenRect> monitors, ScreenPoint point, Edge edge, int guard)
    {
        if (guard <= 0 || monitors.Count == 0)
        {
            return false;
        }

        var index = FindMonitor(monitors, point.X, point.Y);
        var m = monitors[index >= 0 ? index : NearestMonitor(monitors, point.X, point.Y)];
        return edge is Edge.Left or Edge.Right
            ? point.Y - m.Top < guard || m.Bottom - 1 - point.Y < guard
            : point.X - m.Left < guard || m.Right - 1 - point.X < guard;
    }

    /// <summary>
    /// True for a move that is too large to be real: a mouse event computed before the pointer was warped
    /// (parked) but delivered after it. Real single-event movement never spans half a screen.
    /// </summary>
    public static bool IsImplausibleDelta(IReadOnlyList<ScreenRect> monitors, ScreenPoint from, int dx, int dy)
    {
        if (monitors.Count == 0)
        {
            return false;
        }

        var index = FindMonitor(monitors, from.X, from.Y);
        var m = monitors[index >= 0 ? index : NearestMonitor(monitors, from.X, from.Y)];
        return Math.Abs(dx) >= (m.Width / 2) - 10 || Math.Abs(dy) >= (m.Height / 2) - 10;
    }

    /// <summary>
    /// Maps the point where the cursor left one machine onto the matching entry point of the next machine,
    /// keeping the relative position along the shared edge.
    /// </summary>
    public static ScreenPoint MapEntry(Edge exit, ScreenRect fromBounds, ScreenPoint exitPoint, IReadOnlyList<ScreenRect> toMonitors)
    {
        if (toMonitors.Count == 0)
        {
            return default;
        }

        var to = ScreenRect.Union(toMonitors);
        if (exit is Edge.Left or Edge.Right)
        {
            var fraction = fromBounds.Height <= 0 ? 0.5 : (exitPoint.Y - fromBounds.Top) / (double)fromBounds.Height;
            var y = to.Top + (int)Math.Round(Math.Clamp(fraction, 0, 1) * (to.Height - 1));

            // Leaving through the right edge means entering the next machine through its left edge.
            var enteringLeft = exit == Edge.Right;
            var monitor = PickEdgeMonitor(toMonitors, enteringLeft ? Edge.Left : Edge.Right, y, vertical: true);
            y = Math.Clamp(y, monitor.Top, monitor.Bottom - 1);
            var x = enteringLeft ? monitor.Left + EntryInset : monitor.Right - 1 - EntryInset;
            return new ScreenPoint(x, y);
        }
        else
        {
            var fraction = fromBounds.Width <= 0 ? 0.5 : (exitPoint.X - fromBounds.Left) / (double)fromBounds.Width;
            var x = to.Left + (int)Math.Round(Math.Clamp(fraction, 0, 1) * (to.Width - 1));

            var enteringTop = exit == Edge.Bottom;
            var monitor = PickEdgeMonitor(toMonitors, enteringTop ? Edge.Top : Edge.Bottom, x, vertical: false);
            x = Math.Clamp(x, monitor.Left, monitor.Right - 1);
            var y = enteringTop ? monitor.Top + EntryInset : monitor.Bottom - 1 - EntryInset;
            return new ScreenPoint(x, y);
        }
    }

    /// <summary>Finds the monitor that forms the given outer edge at the given coordinate along that edge.</summary>
    private static ScreenRect PickEdgeMonitor(IReadOnlyList<ScreenRect> monitors, Edge side, int along, bool vertical)
    {
        ScreenRect? best = null;
        foreach (var m in monitors)
        {
            var covers = vertical ? along >= m.Top && along < m.Bottom : along >= m.Left && along < m.Right;
            if (!covers)
            {
                continue;
            }

            if (best is null || IsBetter(m, best.Value, side))
            {
                best = m;
            }
        }

        if (best is not null)
        {
            return best.Value;
        }

        // Nothing covers that coordinate: fall back to the outermost monitor on that side.
        var fallback = monitors[0];
        foreach (var m in monitors)
        {
            if (IsBetter(m, fallback, side))
            {
                fallback = m;
            }
        }

        return fallback;
    }

    private static bool IsBetter(ScreenRect candidate, ScreenRect current, Edge side) => side switch
    {
        Edge.Left => candidate.Left < current.Left,
        Edge.Right => candidate.Right > current.Right,
        Edge.Top => candidate.Top < current.Top,
        _ => candidate.Bottom > current.Bottom,
    };

    private static bool Overlaps(int a1, int a2, int b1, int b2) => a1 < b2 && b1 < a2;
}
