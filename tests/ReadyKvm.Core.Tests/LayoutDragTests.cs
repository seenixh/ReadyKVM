using ReadyKvm.Core.Layout;

namespace ReadyKvm.Core.Tests;

/// <summary>Dragging a PC in the Devices layout: in any direction, but never off the grid.</summary>
public class LayoutDragTests
{
    private const double W = 100; // a place's width
    private const double H = 80;  // and height

    [Fact]
    public void A_PC_follows_the_pointer_in_any_direction_and_lands_on_the_place_it_is_more_than_halfway_over()
    {
        // 3 rows x 3 columns, the PC in the middle.
        Assert.Equal(new LayoutDragPosition(60, 0, 1, 2), LayoutDrag.Follow(60, 0, 1, 1, 3, 3, W, H)); // over halfway right
        Assert.Equal(new LayoutDragPosition(40, 30, 1, 1), LayoutDrag.Follow(40, 30, 1, 1, 3, 3, W, H)); // under halfway: stays
        Assert.Equal(new LayoutDragPosition(100, 80, 2, 2), LayoutDrag.Follow(100, 80, 1, 1, 3, 3, W, H)); // diagonally down right
        Assert.Equal(new LayoutDragPosition(-70, -50, 0, 0), LayoutDrag.Follow(-70, -50, 1, 1, 3, 3, W, H)); // diagonally up left
        Assert.Equal(new LayoutDragPosition(30, 80, 2, 1), LayoutDrag.Follow(30, 80, 1, 1, 3, 3, W, H)); // straight down
    }

    [Fact]
    public void A_PC_stops_at_the_edges_of_the_grid()
    {
        // 2 rows x 4 columns, the PC in the top row's second place.
        Assert.Equal(new LayoutDragPosition(200, 80, 1, 3), LayoutDrag.Follow(900, 900, 0, 1, 2, 4, W, H));
        Assert.Equal(new LayoutDragPosition(-100, 0, 0, 0), LayoutDrag.Follow(-900, -900, 0, 1, 2, 4, W, H));

        // In one row it can only go sideways; in one column only up and down.
        Assert.Equal(new LayoutDragPosition(30, 0, 0, 1), LayoutDrag.Follow(30, 300, 0, 1, 1, 4, W, H));
        Assert.Equal(new LayoutDragPosition(0, 50, 1, 0), LayoutDrag.Follow(500, 50, 0, 0, 2, 1, W, H));
    }

    [Fact]
    public void A_single_place_or_an_unknown_size_keeps_the_PC_where_it_is()
    {
        Assert.Equal(new LayoutDragPosition(0, 0, 0, 0), LayoutDrag.Follow(300, 300, 0, 0, 1, 1, W, H));
        Assert.Equal(new LayoutDragPosition(0, 0, 0, 1), LayoutDrag.Follow(300, 0, 0, 1, 1, 3, 0, 0)); // not laid out yet
    }
}
