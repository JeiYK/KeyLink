using Avalonia.Controls;
using KeyLink.Topology;

namespace KeyLink.Desktop.Platform.Displays;

internal static class DesktopDisplays
{
    public static ScreenBounds[] Read(Screens? screens)
    {
        if (OperatingSystem.IsMacOS()) return MacDisplays.Screens();
        return screens?.All.OrderByDescending(screen => screen.IsPrimary).Select(screen =>
        {
            var bounds = screen.Bounds;
            return new ScreenBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }).ToArray() ?? [];
    }
}
