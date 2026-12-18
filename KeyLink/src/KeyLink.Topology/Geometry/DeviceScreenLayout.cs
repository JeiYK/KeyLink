namespace KeyLink.Topology;

internal static class DeviceScreenLayout
{
    public const int EdgeSize = 2;
    public const int Corner = 6;
    public const int EntryInset = 2;
    public const int MaxGap = 24;
    public static readonly ScreenSide[] Sides = Enum.GetValues<ScreenSide>();

    public static ScreenBounds Bounds(IEnumerable<ScreenBounds> screens)
    {
        var all = screens.ToArray();
        return all.Length == 0 ? default : new ScreenBounds(all.Min(r => r.X), all.Min(r => r.Y),
            all.Max(r => r.Right) - all.Min(r => r.X), all.Max(r => r.Bottom) - all.Min(r => r.Y));
    }

    public static ScreenPoint Adjacent(ScreenBounds local, ScreenBounds remote, ScreenSide side) => side switch
    {
        ScreenSide.Left => new(local.X - remote.Width - remote.X, local.Y - remote.Y),
        ScreenSide.Right => new(local.Right - remote.X, local.Y - remote.Y),
        ScreenSide.Top => new(local.X - remote.X, local.Y - remote.Height - remote.Y),
        _ => new(local.X - remote.X, local.Bottom - remote.Y)
    };

    public static ScreenBounds Translate(ScreenBounds r, ScreenPoint p) => new(r.X + p.X, r.Y + p.Y, r.Width, r.Height);
    public static ScreenPoint Add(ScreenPoint a, ScreenPoint b) => new(a.X + b.X, a.Y + b.Y);
    public static ScreenPoint Subtract(ScreenPoint a, ScreenPoint b) => new(a.X - b.X, a.Y - b.Y);
    public static bool Vertical(ScreenSide side) => side is ScreenSide.Left or ScreenSide.Right;
    public static ScreenSide Opposite(ScreenSide side) => (ScreenSide)((int)side ^ 1);
    public static int Along(ScreenPoint point, ScreenSide side) => Vertical(side) ? point.Y : point.X;
    public static int Start(ScreenBounds r, ScreenSide side) => Vertical(side) ? r.Y : r.X;
    public static int End(ScreenBounds r, ScreenSide side) => Vertical(side) ? r.Bottom : r.Right;
    public static int Edge(ScreenBounds r, ScreenSide side) => side switch
    {
        ScreenSide.Left => r.X, ScreenSide.Right => r.Right, ScreenSide.Top => r.Y, _ => r.Bottom
    };
    public static int Gap(ScreenBounds source, ScreenBounds target, ScreenSide side)
    {
        int delta = Edge(target, Opposite(side)) - Edge(source, side);
        return side is ScreenSide.Left or ScreenSide.Top ? -delta : delta;
    }

    public static bool OnEdge(ScreenBounds r, ScreenPoint p, ScreenSide side)
    {
        int edge = Edge(r, side) - (side is ScreenSide.Right or ScreenSide.Bottom ? 1 : 0);
        int across = Vertical(side) ? p.X : p.Y;
        int along = Along(p, side);
        return r.Contains(p) && Math.Abs(across - edge) <= EdgeSize && along >= Start(r, side) + Corner && along < End(r, side) - Corner;
    }

    public static ScreenPoint OnScreen(ScreenBounds r, ScreenSide side, int along, int inset)
    {
        along = Math.Clamp(along, Start(r, side) + Corner, End(r, side) - Corner - 1);
        return side switch
        {
            ScreenSide.Left => new(r.X + inset, along), ScreenSide.Right => new(r.Right - 1 - inset, along),
            ScreenSide.Top => new(along, r.Y + inset), _ => new(along, r.Bottom - 1 - inset)
        };
    }

    public static bool Covered(IEnumerable<ScreenBounds> screens, ScreenBounds source, ScreenSide side, int along)
    {
        int edge = Edge(source, side) - (side is ScreenSide.Left or ScreenSide.Top ? 1 : 0);
        var next = Vertical(side) ? new ScreenPoint(edge, along) : new ScreenPoint(along, edge);
        return screens.Any(screen => screen != source && screen.Contains(next));
    }

    public static int MapAlong(ScreenBounds source, ScreenBounds target, ScreenSide side, int along)
    {
        int sourceStart = Start(source, side), targetStart = Start(target, side);
        int sourceLength = End(source, side) - sourceStart - 1;
        int targetLength = End(target, side) - targetStart - 1;
        double fraction = Math.Clamp((double)(along - sourceStart) / sourceLength, 0, 1);
        return targetStart + (int)Math.Round(fraction * targetLength);
    }

    public static bool TryGetContact(ScreenBounds source, ScreenBounds target, ScreenSide side, int along, out int contact)
    {
        contact = 0;
        int gap = Gap(source, target, side);
        int start = Math.Max(Start(source, side), Start(target, side)) + Corner;
        int end = Math.Min(End(source, side), End(target, side)) - Corner - 1;
        if (gap is < 0 or > MaxGap || start > end) return false;
        contact = Math.Clamp(along, start, end);
        return true;
    }

    public static ScreenPoint Snap(ScreenBounds[] moving, ScreenBounds[] neighbors, ScreenPoint offset)
    {
        ScreenPoint best = offset;
        long closest = long.MaxValue;
        var translated = moving.Select(screen => Translate(screen, offset)).ToArray();
        foreach (var screen in translated)
        foreach (var neighbor in neighbors)
        foreach (var side in Sides)
        {
            int across = Edge(neighbor, Opposite(side)) - Edge(screen, side);
            long acrossSquared = (long)across * across;
            if (acrossSquared >= closest) continue;
            bool vertical = Vertical(side);
            int shorter = Math.Min(End(screen, side) - Start(screen, side), End(neighbor, side) - Start(neighbor, side));
            int overlap = Math.Clamp(shorter / 4, 2 * Corner + 1, 48);
            int low = Start(neighbor, side) + overlap - End(screen, side);
            int high = End(neighbor, side) - overlap - Start(screen, side);
            int preferred = Math.Clamp(0, low, high);
            var travel = vertical ? new ScreenPoint(across, 0) : new ScreenPoint(0, across);
            var blocked = new List<(int Start, int End)>();
            foreach (var item in translated)
            foreach (var other in neighbors)
            {
                var placed = Translate(item, travel);
                var crossSide = vertical ? ScreenSide.Top : ScreenSide.Left;
                if (Start(placed, crossSide) >= End(other, crossSide) || End(placed, crossSide) <= Start(other, crossSide)) continue;
                int first = Start(other, side) - End(placed, side) + 1;
                int last = End(other, side) - Start(placed, side) - 1;
                if (first <= high && last >= low) blocked.Add((first, last));
            }

            Check(preferred);
            if (closest == acrossSquared + (long)preferred * preferred) continue;
            // If another screen blocks this position, the nearest valid position is at the end of a blocked interval.
            foreach (var interval in blocked)
            {
                Check(interval.Start - 1);
                Check(interval.End + 1);
            }

            void Check(int along)
            {
                if (along < low || along > high) return;
                long distance = acrossSquared + (long)along * along;
                if (distance >= closest || blocked.Any(interval => along >= interval.Start && along <= interval.End)) return;
                closest = distance;
                best = Add(offset, vertical ? new ScreenPoint(across, along) : new ScreenPoint(along, across));
            }
        }
        return best;
    }
}
