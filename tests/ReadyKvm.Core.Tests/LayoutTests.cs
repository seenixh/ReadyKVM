using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Layout;

namespace ReadyKvm.Core.Tests;

public class LayoutTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    [Fact]
    public void AddToFirstFree_fills_then_grows()
    {
        var layout = new MachineLayout(1, 2);
        Assert.True(layout.AddToFirstFree(A));
        Assert.True(layout.AddToFirstFree(B));
        Assert.True(layout.AddToFirstFree(C));
        Assert.Equal(3, layout.Columns);
        Assert.Equal([A, B, C], layout.Machines);
        Assert.False(layout.AddToFirstFree(A));
    }

    [Fact]
    public void Neighbor_skips_empty_cells_and_unavailable_machines()
    {
        var layout = new MachineLayout(1, 4);
        layout.Place(A, 0, 0);
        layout.Place(B, 0, 2);
        layout.Place(C, 0, 3);

        Assert.Equal(B, layout.Neighbor(A, Edge.Right));
        Assert.Equal(C, layout.Neighbor(A, Edge.Right, id => id != B));
        Assert.Null(layout.Neighbor(A, Edge.Left));
        Assert.Null(layout.Neighbor(A, Edge.Top));
    }

    [Fact]
    public void Wrap_around_goes_to_the_other_side()
    {
        var layout = new MachineLayout(1, 3) { WrapAround = true };
        layout.Place(A, 0, 0);
        layout.Place(B, 0, 1);
        layout.Place(C, 0, 2);
        Assert.Equal(C, layout.Neighbor(A, Edge.Left));
        Assert.Equal(A, layout.Neighbor(C, Edge.Right));
    }

    [Fact]
    public void Wrap_around_with_single_machine_finds_nothing()
    {
        var layout = new MachineLayout(1, 3) { WrapAround = true };
        layout.Place(A, 0, 1);
        Assert.Null(layout.Neighbor(A, Edge.Right));
    }

    [Fact]
    public void Two_by_two_grid_vertical_neighbors()
    {
        var layout = new MachineLayout(2, 2);
        layout.Place(A, 0, 0);
        layout.Place(B, 1, 0);
        Assert.Equal(B, layout.Neighbor(A, Edge.Bottom));
        Assert.Equal(A, layout.Neighbor(B, Edge.Top));
    }

    [Fact]
    public void Place_on_occupied_cell_swaps()
    {
        var layout = new MachineLayout(1, 2);
        layout.Place(A, 0, 0);
        layout.Place(B, 0, 1);
        layout.Place(A, 0, 1);
        Assert.Equal(B, layout[0, 0]);
        Assert.Equal(A, layout[0, 1]);
    }

    [Fact]
    public void Shrinking_keeps_machines_that_still_fit_elsewhere()
    {
        var layout = new MachineLayout(1, 4);
        layout.Place(A, 0, 0);
        layout.Place(B, 0, 3);
        layout.Resize(1, 2);
        Assert.Contains(A, layout.Machines);
        Assert.Contains(B, layout.Machines);
    }

    [Fact]
    public void State_round_trip_and_duplicates_removed()
    {
        var state = new LayoutState { Rows = 1, Columns = 3, Cells = [A, A, B], WrapAround = true, Version = 42 };
        var layout = MachineLayout.FromState(state);
        Assert.Equal([A, B], layout.Machines);
        var back = layout.ToState();
        Assert.Equal(42, back.Version);
        Assert.True(back.WrapAround);
        Assert.Equal(3, back.Cells.Count);
    }
}
