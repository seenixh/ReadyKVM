namespace ReadyKvm.Core.Geometry;

/// <summary>A point in physical screen pixels.</summary>
public readonly record struct ScreenPoint(int X, int Y)
{
    public override string ToString() => $"({X}, {Y})";
}

/// <summary>A rectangle in physical screen pixels. Right and Bottom are exclusive.</summary>
public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public ScreenPoint Center => new(Left + (Width / 2), Top + (Height / 2));

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public ScreenPoint Clamp(int x, int y) =>
        new(Math.Clamp(x, Left, Right - 1), Math.Clamp(y, Top, Bottom - 1));

    public static ScreenRect FromSize(int left, int top, int width, int height) =>
        new(left, top, left + width, top + height);

    public static ScreenRect Union(IEnumerable<ScreenRect> rects)
    {
        var any = false;
        int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
        foreach (var rect in rects)
        {
            any = true;
            l = Math.Min(l, rect.Left);
            t = Math.Min(t, rect.Top);
            r = Math.Max(r, rect.Right);
            b = Math.Max(b, rect.Bottom);
        }

        return any ? new ScreenRect(l, t, r, b) : default;
    }

    public override string ToString() => $"[{Left},{Top} {Width}x{Height}]";
}
