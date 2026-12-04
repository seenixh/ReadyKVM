namespace ReadyKvm.Core.Layout;

/// <summary>Where a PC being dragged in a layout grid is drawn, and the place it would land on.</summary>
/// <param name="OffsetX">How far right of its own place to draw it.</param>
/// <param name="OffsetY">How far below its own place to draw it.</param>
/// <param name="Row">The row it lands in (its own when it stays).</param>
/// <param name="Column">The column it lands in (its own when it stays).</param>
public readonly record struct LayoutDragPosition(double OffsetX, double OffsetY, int Row, int Column);

/// <summary>
/// Dragging a PC in the Devices layout (the Windows and Linux windows both use this). A PC follows the pointer in any
/// direction but stays inside the grid, so it never covers the controls around it. It lands on the place it's more
/// than halfway over.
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

        var x = Math.Clamp(dx, -column * Math.Max(cellWidth, 0), (columns - 1 - column) * Math.Max(cellWidth, 0));
        var y = Math.Clamp(dy, -row * Math.Max(cellHeight, 0), (rows - 1 - row) * Math.Max(cellHeight, 0));
        return new LayoutDragPosition(x, y, Step(row, y, cellHeight, rows), Step(column, x, cellWidth, columns));
    }

    private static int Step(int from, double offset, double size, int count) =>
        size <= 0 ? from : Math.Clamp(from + (int)Math.Round(offset / size, MidpointRounding.AwayFromZero), 0, count - 1);
}
