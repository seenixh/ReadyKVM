namespace ReadyKvm.Core.Layout;

/// <summary>Where a PC being dragged in a layout grid is drawn, and the place it would land on.</summary>
/// <param name="OffsetX">How far right of its own place to draw it.</param>
/// <param name="OffsetY">How far below its own place to draw it.</param>
/// <param name="Row">The row it lands in (its own when it stays).</param>
/// <param name="Column">The column it lands in (its own when it stays).</param>
public readonly record struct LayoutDragPosition(double OffsetX, double OffsetY, int Row, int Column);

/// <summary>
/// Dragging a PC in the Devices layout (the Windows and Linux windows both use this). A PC moves along its own row or
/// its own column, whichever way the pointer has moved further, never diagonally and never past the grid's ends. It
/// lands on the place it's more than halfway over.
/// </summary>
public static class LayoutDrag
{
    /// <summary>Where to draw a PC from (row, column) when the pointer has moved (dx, dy) since it was pressed.</summary>
    public static LayoutDragPosition Follow(double dx, double dy, int row, int column, int rows, int columns, double cellWidth, double cellHeight)
    {
        rows = Math.Max(rows, 1);
        columns = Math.Max(columns, 1);
        row = Math.Clamp(row, 0, rows - 1);
        column = Math.Clamp(column, 0, columns - 1);

        // Along the row unless there is only one column, or the pointer went further up or down (with rows to go to).
        var alongRow = rows == 1 || (columns > 1 && Math.Abs(dx) >= Math.Abs(dy));
        if (alongRow)
        {
            var x = Math.Clamp(dx, -column * cellWidth, (columns - 1 - column) * cellWidth);
            return new LayoutDragPosition(x, 0, row, Step(column, x, cellWidth, columns));
        }

        var y = Math.Clamp(dy, -row * cellHeight, (rows - 1 - row) * cellHeight);
        return new LayoutDragPosition(0, y, Step(row, y, cellHeight, rows), column);
    }

    private static int Step(int from, double offset, double size, int count) =>
        size <= 0 ? from : Math.Clamp(from + (int)Math.Round(offset / size, MidpointRounding.AwayFromZero), 0, count - 1);
}
