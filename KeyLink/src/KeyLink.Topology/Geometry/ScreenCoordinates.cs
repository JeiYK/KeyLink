namespace KeyLink.Topology;

internal enum ScreenSide { Left, Right, Top, Bottom }

internal readonly record struct ScreenPoint(int X, int Y);

internal readonly record struct ScreenBounds(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    // Preserve inclusive edges for crossing and adjacency checks.
    public bool Contains(ScreenPoint point) =>
        point.X >= X && point.X <= Right && point.Y >= Y && point.Y <= Bottom;
}
