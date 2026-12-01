using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Core.Tests;

public class GeometryTests
{
    private static readonly ScreenRect Main = new(0, 0, 1920, 1080);
    private static readonly ScreenRect RightOfMain = new(1920, 0, 3840, 1080);
    private static readonly ScreenRect[] Single = [Main];
    private static readonly ScreenRect[] Dual = [Main, RightOfMain];

    [Fact]
    public void Move_inside_desktop_has_no_exit()
    {
        var r = CursorGeometry.Move(Single, new ScreenPoint(100, 100), 50, -20);
        Assert.Equal(new ScreenPoint(150, 80), r.Position);
        Assert.Null(r.Exit);
    }

    [Theory]
    [InlineData(1919, 500, 5, 0, Edge.Right)]
    [InlineData(0, 500, -5, 0, Edge.Left)]
    [InlineData(800, 0, 0, -5, Edge.Top)]
    [InlineData(800, 1079, 0, 5, Edge.Bottom)]
    public void Move_past_outer_edge_reports_exit_and_clamps(int x, int y, int dx, int dy, Edge expected)
    {
        var r = CursorGeometry.Move(Single, new ScreenPoint(x, y), dx, dy);
        Assert.Equal(expected, r.Exit);
        Assert.True(Main.Contains(r.Position.X, r.Position.Y));
    }

    [Fact]
    public void Move_between_side_by_side_monitors_is_not_an_exit()
    {
        var r = CursorGeometry.Move(Dual, new ScreenPoint(1915, 500), 20, 0);
        Assert.Null(r.Exit);
        Assert.Equal(new ScreenPoint(1935, 500), r.Position);
    }

    [Fact]
    public void Diagonal_move_across_seam_slides_onto_next_monitor()
    {
        // Second monitor is shorter: moving right-down near the bottom lands on the clamped row.
        ScreenRect[] monitors = [Main, new ScreenRect(1920, 0, 3840, 900)];
        var r = CursorGeometry.Move(monitors, new ScreenPoint(1910, 850), 30, 100);
        Assert.Null(r.Exit);
        Assert.True(monitors[0].Contains(r.Position.X, r.Position.Y) || monitors[1].Contains(r.Position.X, r.Position.Y));
    }

    [Fact]
    public void Left_edge_of_right_monitor_is_not_outer()
    {
        Assert.False(CursorGeometry.IsOuterEdge(Dual, RightOfMain, Edge.Left));
        Assert.True(CursorGeometry.IsOuterEdge(Dual, RightOfMain, Edge.Right));
        Assert.False(CursorGeometry.IsOuterEdge(Dual, Main, Edge.Right));
    }

    // Windows reports the *unclamped* target position to the mouse hook (verified: pushing up at y=0
    // reported y=-59). Every push past an edge must therefore count, not only moves landing on the last pixel.
    [Theory]
    [InlineData(1919, 37)]  // already on the edge pixel, pushed further out
    [InlineData(1910, 45)]  // a fast move that overshoots the edge from inside
    [InlineData(1918, 1)]   // a 1-pixel nudge
    public void Pushing_past_the_edge_from_any_nearby_position_is_an_exit(int fromX, int dx)
    {
        var r = CursorGeometry.Move(Single, new ScreenPoint(fromX, 500), dx, 0);
        Assert.Equal(fromX + dx >= 1920 ? (Edge?)Edge.Right : null, r.Exit);
        Assert.Equal(Math.Min(fromX + dx, 1919), r.Position.X);
    }

    [Fact]
    public void Sliding_along_the_edge_or_moving_away_is_not_an_exit()
    {
        Assert.Null(CursorGeometry.Move(Single, new ScreenPoint(1919, 500), 0, 20).Exit);
        Assert.Null(CursorGeometry.Move(Single, new ScreenPoint(1919, 500), -9, 0).Exit);
    }

    [Fact]
    public void Corner_guard_only_applies_near_corners()
    {
        Assert.True(CursorGeometry.IsNearCorner(Single, new ScreenPoint(1919, 5), Edge.Right, 24));
        Assert.False(CursorGeometry.IsNearCorner(Single, new ScreenPoint(1919, 500), Edge.Right, 24));
        Assert.False(CursorGeometry.IsNearCorner(Single, new ScreenPoint(1919, 5), Edge.Right, 0));
    }

    [Fact]
    public void Events_from_before_a_pointer_warp_are_recognised_as_implausible()
    {
        // Pointer parked at the centre, but an event computed back at the right edge arrives late.
        Assert.True(CursorGeometry.IsImplausibleDelta(Single, Main.Center, 1919 - 960, 3));
        Assert.False(CursorGeometry.IsImplausibleDelta(Single, Main.Center, 180, -90)); // a fast real flick
    }

    [Fact]
    public void Entry_guard_distance_is_measured_from_the_entry_edge()
    {
        Assert.Equal(3, CursorGeometry.DistanceFromEdge(Main, new ScreenPoint(3, 10), Edge.Left));
        Assert.Equal(0, CursorGeometry.DistanceFromEdge(Main, new ScreenPoint(1919, 10), Edge.Right));
        Assert.Equal(Edge.Left, CursorGeometry.Opposite(Edge.Right));
        Assert.Equal(Edge.Top, CursorGeometry.Opposite(Edge.Bottom));
    }

    [Fact]
    public void Entry_point_keeps_relative_height()
    {
        ScreenRect[] target = [new ScreenRect(0, 0, 2560, 1440)];
        var entry = CursorGeometry.MapEntry(Edge.Right, Main, new ScreenPoint(1919, 540), target);
        Assert.Equal(CursorGeometry.EntryInset, entry.X);
        Assert.InRange(entry.Y, 715, 725); // middle of the taller screen
    }

    [Fact]
    public void Entry_from_left_lands_on_rightmost_monitor()
    {
        var entry = CursorGeometry.MapEntry(Edge.Left, Main, new ScreenPoint(0, 100), Dual);
        Assert.Equal(3840 - 1 - CursorGeometry.EntryInset, entry.X);
        Assert.True(RightOfMain.Contains(entry.X, entry.Y));
    }

    [Fact]
    public void Entry_from_top_lands_on_bottom_edge()
    {
        var entry = CursorGeometry.MapEntry(Edge.Top, Main, new ScreenPoint(960, 0), Single);
        Assert.Equal(1080 - 1 - CursorGeometry.EntryInset, entry.Y);
        Assert.InRange(entry.X, 955, 965);
    }
}
