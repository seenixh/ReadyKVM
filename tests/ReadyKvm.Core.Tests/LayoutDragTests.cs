using ReadyKvm.Core.Layout;

namespace ReadyKvm.Core.Tests;

/// <summary>Dragging a PC in the Devices layout: along its row or its column only, never off the grid.</summary>
public class LayoutDragTests
{
    private const double W = 100; // a place's width
    private const double H = 80;  // and height

    [Fact]
    public void In_one_row_a_PC_moves_only_sideways_and_stays_in_the_row()
    {
        // 1 row x 4 columns, the PC in column 1.
        Assert.Equal(new LayoutDragPosition(60, 0, 0, 2), LayoutDrag.Follow(60, 0, 0, 1, 1, 4, W, H)); // over halfway: lands right
        Assert.Equal(new LayoutDragPosition(40, 0, 0, 1), LayoutDrag.Follow(40, 0, 0, 1, 1, 4, W, H)); // under halfway: stays
        Assert.Equal(new LayoutDragPosition(30, 0, 0, 1), LayoutDrag.Follow(30, 300, 0, 1, 1, 4, W, H)); // up and down: ignored
        Assert.Equal(new LayoutDragPosition(200, 0, 0, 3), LayoutDrag.Follow(900, 0, 0, 1, 1, 4, W, H)); // stops at the last place
        Assert.Equal(new LayoutDragPosition(-100, 0, 0, 0), LayoutDrag.Follow(-900, 0, 0, 1, 1, 4, W, H)); // and the first
    }

    [Fact]
    public void In_a_grid_a_PC_moves_along_its_row_or_its_column_whichever_way_the_pointer_went_further()
    {
        // 3 rows x 3 columns, the PC in the middle.
        Assert.Equal(new LayoutDragPosition(100, 0, 1, 2), LayoutDrag.Follow(100, 30, 1, 1, 3, 3, W, H)); // mostly right
        Assert.Equal(new LayoutDragPosition(0, 80, 2, 1), LayoutDrag.Follow(30, 80, 1, 1, 3, 3, W, H)); // mostly down
        Assert.Equal(new LayoutDragPosition(0, -80, 0, 1), LayoutDrag.Follow(-60, -300, 1, 1, 3, 3, W, H)); // up, held at the top
        Assert.Equal(new LayoutDragPosition(100, 0, 1, 2), LayoutDrag.Follow(250, 250, 1, 1, 3, 3, W, H)); // diagonal: along the row
    }

    [Fact]
    public void In_one_column_a_PC_moves_only_up_and_down()
    {
        Assert.Equal(new LayoutDragPosition(0, 50, 1, 0), LayoutDrag.Follow(500, 50, 0, 0, 2, 1, W, H));
        Assert.Equal(new LayoutDragPosition(0, 0, 0, 0), LayoutDrag.Follow(500, -50, 0, 0, 2, 1, W, H)); // already at the top
    }

    [Fact]
    public void A_single_place_or_an_unknown_size_keeps_the_PC_where_it_is()
    {
        Assert.Equal(new LayoutDragPosition(0, 0, 0, 0), LayoutDrag.Follow(300, 300, 0, 0, 1, 1, W, H));
        Assert.Equal(new LayoutDragPosition(0, 0, 0, 1), LayoutDrag.Follow(300, 0, 0, 1, 1, 3, 0, 0)); // not laid out yet
    }
}
