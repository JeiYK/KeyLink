using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KeyLink.Desktop.Views.Controls;

public sealed class BrandMark : Control
{
    private static readonly IBrush DarkGreen = SolidColorBrush.Parse("#14332C");
    private static readonly IBrush Green = SolidColorBrush.Parse("#2F6B57");
    private static readonly IBrush Gold = SolidColorBrush.Parse("#E3A552");
    private static readonly Pen Outline = new(SolidColorBrush.Parse("#70F7F4EC"), 2.5);
    private static readonly Geometry Pointer = Geometry.Parse(
        "M50.5 28.5 L50.5 51.5 L56.6 45.7 L61.4 56.3 L65.6 54.3 L60.8 44 L69 44 Z");

    public override void Render(DrawingContext context)
    {
        // Use the design mark's proportions and leave room for the front tile outline.
        double scale = Math.Min(Bounds.Width / 86, Bounds.Height / 72);
        using var transform = context.PushTransform(Matrix.CreateScale(scale, scale));
        context.DrawRectangle(DarkGreen, null, new Rect(1, 1, 50, 50), 14, 14);
        context.DrawRectangle(Green, Outline, new Rect(35, 20, 50, 50), 14, 14);
        context.DrawGeometry(Gold, null, Pointer);
    }
}
