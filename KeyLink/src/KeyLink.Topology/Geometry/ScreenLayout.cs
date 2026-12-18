namespace KeyLink.Topology;

public readonly record struct ScreenRect(string Id, double X, double Y, double Width, double Height);
public readonly record struct ScreenEntry(string ScreenId, double X, double Y);

public enum Edge { Left, Right, Up, Down }

public static class ScreenLayout
{
    public static ScreenEntry? FindNeighbor(
        ScreenRect origin, Edge edge, double offset, IEnumerable<ScreenRect> screens, double maxGap = 24)
    {
        bool horizontal = edge is Edge.Left or Edge.Right;
        bool forward = edge is Edge.Right or Edge.Down;

        return screens.Where(screen => screen.Id != origin.Id)
            .Select(screen =>
            {
                double crossStart = horizontal ? screen.Y : screen.X;
                double crossEnd = crossStart + (horizontal ? screen.Height : screen.Width);
                double originStart = horizontal ? origin.X : origin.Y;
                double originEnd = originStart + (horizontal ? origin.Width : origin.Height);
                double start = horizontal ? screen.X : screen.Y;
                double end = start + (horizontal ? screen.Width : screen.Height);
                double gap = forward ? start - originEnd : originStart - end;
                double originCrossStart = horizontal ? origin.Y : origin.X;
                double originCrossEnd = originCrossStart + (horizontal ? origin.Height : origin.Width);
                double overlapStart = Math.Max(crossStart, originCrossStart);
                double overlapEnd = Math.Min(crossEnd, originCrossEnd);
                return (screen, gap, overlap: overlapEnd - overlapStart, overlapStart, overlapEnd);
            })
            .Where(item => item.gap >= 0 && item.gap <= maxGap && item.overlap > 0
                && offset >= item.overlapStart && offset < item.overlapEnd)
            .OrderBy(item => item.gap)
            .ThenByDescending(item => item.overlap)
            .ThenBy(item => item.screen.Id, StringComparer.Ordinal)
            .Select(item => (ScreenEntry?)CreateEntry(item.screen, edge, offset))
            .FirstOrDefault();
    }

    private static ScreenEntry CreateEntry(ScreenRect screen, Edge edge, double offset) =>
        edge switch
        {
            Edge.Left => new(screen.Id, Math.BitDecrement(screen.X + screen.Width), offset),
            Edge.Right => new(screen.Id, screen.X, offset),
            Edge.Up => new(screen.Id, offset, Math.BitDecrement(screen.Y + screen.Height)),
            Edge.Down => new(screen.Id, offset, screen.Y),
            _ => throw new ArgumentOutOfRangeException(nameof(edge))
        };
}
