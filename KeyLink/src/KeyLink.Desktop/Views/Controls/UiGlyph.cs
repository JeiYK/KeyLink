using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KeyLink.Desktop.Views.Controls;

internal sealed class UiGlyph(string name, IBrush ink, double size) : Control
{
    private static readonly Dictionary<string, Geometry> Icons = new Dictionary<string, string>
    {
        ["overview"] = "M5 3H8.5Q10.5 3 10.5 5V8.5Q10.5 10.5 8.5 10.5H5Q3 10.5 3 8.5V5Q3 3 5 3Z M15.5 3H19Q21 3 21 5V8.5Q21 10.5 19 10.5H15.5Q13.5 10.5 13.5 8.5V5Q13.5 3 15.5 3Z M5 13.5H8.5Q10.5 13.5 10.5 15.5V19Q10.5 21 8.5 21H5Q3 21 3 19V15.5Q3 13.5 5 13.5Z M15.5 13.5H19Q21 13.5 21 15.5V19Q21 21 19 21H15.5Q13.5 21 13.5 19V15.5Q13.5 13.5 15.5 13.5Z",
        ["devices"] = "M5 4H19Q21.5 4 21.5 6.5V14.5Q21.5 17 19 17H5Q2.5 17 2.5 14.5V6.5Q2.5 4 5 4Z M8 21H16 M12 17V21",
        ["clipboard"] = "M9 4H7.5Q5 4 5 6.5V18.5Q5 21 7.5 21H16.5Q19 21 19 18.5V6.5Q19 4 16.5 4H15 M9 4.5V3.5A1.5 1.5 0 0 1 10.5 2H13.5A1.5 1.5 0 0 1 15 3.5V4.5 M8.5 10H15.5 M8.5 14H13.5",
        ["transfer"] = "M7 4V18 M3.5 7.5L7 4 10.5 7.5 M17 20V6 M13.5 16.5L17 20 20.5 16.5",
        ["security"] = "M12 3L19 6V11.5C19 15.8 16.2 19.3 12 21C7.8 19.3 5 15.8 5 11.5V6Z M9 12L11.2 14.2 15.5 10",
        ["diagnostics"] = "M3 12H7L9 6 13 18 15.5 12H21",
        ["settings"] = "M4 7H13 M18.5 7H20 M4 17H5.5 M11 17H20 M13 7A2.75 2.75 0 1 0 18.5 7A2.75 2.75 0 1 0 13 7 M5.5 17A2.75 2.75 0 1 0 11 17A2.75 2.75 0 1 0 5.5 17",
        ["group"] = "M6 8A3 3 0 1 0 12 8A3 3 0 1 0 6 8 M2.8 19.5A6.2 6.2 0 0 1 15.2 19.5 M14.6 9A2.4 2.4 0 1 0 19.4 9A2.4 2.4 0 1 0 14.6 9 M16 14.2A5 5 0 0 1 21.2 19.5",
        ["radar"] = "M10.2 12A1.8 1.8 0 1 0 13.8 12A1.8 1.8 0 1 0 10.2 12 M8 8A5.6 5.6 0 0 0 8 16 M16 8A5.6 5.6 0 0 1 16 16 M5 5A9.8 9.8 0 0 0 5 19 M19 5A9.8 9.8 0 0 1 19 19",
        ["refresh"] = "M20 11A8 8 0 0 0 5.4 6.8L4 8 M4 4V8H8 M4 13A8 8 0 0 0 18.6 17.2L20 16 M20 20V16H16",
        ["check"] = "M4.5 12.5L9.5 17.5 19.5 6.5",
        ["close"] = "M6 6L18 18 M18 6L6 18",
        ["keyboard"] = "M5 6H19Q21.5 6 21.5 8.5V15.5Q21.5 18 19 18H5Q2.5 18 2.5 15.5V8.5Q2.5 6 5 6Z M6.5 10H7 M10 10H10.5 M13.5 10H14 M17 10H17.5 M7.5 14H16.5",
        ["key"] = "M4 15A4 4 0 1 0 12 15A4 4 0 1 0 4 15 M11 12L19 4 M15.5 7.5L18.5 10.5 M18 5L20 7",
        ["link"] = "M10 14A4 4 0 0 0 15.7 14L18.7 11A4 4 0 0 0 13 5.3L11.8 6.5 M14 10A4 4 0 0 0 8.3 10L5.3 13A4 4 0 0 0 11 18.7L12.2 17.5",
        ["mouse"] = "M12 2.5A5 5 0 0 1 17 7.5V16.5A5 5 0 0 1 7 16.5V7.5A5 5 0 0 1 12 2.5Z M12 6V10",
        ["send"] = "M21 3.5L10.5 14 M21 3.5L14.5 20.5 10.5 13 3 9Z",
        ["folder"] = "M3 7.5Q3 5.5 5 5.5H9L11 7.7H19Q21 7.7 21 9.7V17Q21 19 19 19H5Q3 19 3 17Z",
        ["clock"] = "M3 12A9 9 0 1 0 21 12A9 9 0 1 0 3 12 M12 7V12L15.2 14",
        ["info"] = "M3 12A9 9 0 1 0 21 12A9 9 0 1 0 3 12 M12 11V17 M12 7.5V8",
        ["download"] = "M12 3.5V14.5 M7.5 10.5L12 15 16.5 10.5 M4 19.5H20",
        ["trash"] = "M4 6H20 M9 6V3.5H15V6 M6 6L7 20H17L18 6 M10 10V16 M14 10V16",
        ["copy"] = "M11 8.5H17Q19.5 8.5 19.5 11V17Q19.5 19.5 17 19.5H11Q8.5 19.5 8.5 17V11Q8.5 8.5 11 8.5Z M15.5 8.5V6Q15.5 4 13.5 4H6Q4 4 4 6V13.5Q4 15.5 6 15.5H8.5",
        ["image"] = "M5.5 4H18.5Q21 4 21 6.5V17.5Q21 20 18.5 20H5.5Q3 20 3 17.5V6.5Q3 4 5.5 4Z M7 9A1.5 1.5 0 1 0 10 9A1.5 1.5 0 1 0 7 9 M3.5 17L8.5 12 12.5 16 15.5 13 20.5 18",
        ["file"] = "M5 4H13L19 10V20H5Z M13 4V10H19 M8 14H16 M8 17H13",
        ["windows"] = "M3 5L10 4V11H3Z M12 4L21 2.5V11H12Z M3 13H10V20L3 19Z M12 13H21V21.5L12 20Z",
        ["mac"] = "M9 19H15 M12 16V19 M5 5H19Q21 5 21 7V14Q21 16 19 16H5Q3 16 3 14V7Q3 5 5 5Z M10 9L12 11 14 9"
    }.ToDictionary(item => item.Key, item => Geometry.Parse(item.Value), StringComparer.Ordinal);

    protected override Size MeasureOverride(Size availableSize) => new(size, size);

    public override void Render(DrawingContext context)
    {
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24));
        if (name == "windows")
        {
            context.DrawGeometry(ink, null, Icons[name]);
        }
        else
        {
            context.DrawGeometry(null, new Pen(ink, 1.65, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Icons[name]);
        }
    }
}
