using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using KeyLink.Topology;

namespace KeyLink.Desktop.Views.Controls;

internal sealed record ScreenGroup(Guid Id, string Name, ScreenBounds[] Screens, ScreenPoint Offset, bool Local, bool InputReady = true);

internal sealed class TopologyPreview(ScreenGroup[] groups, Action<Guid> select,
    Action<Guid, ScreenPoint> commit, Action cancel) : Panel
{
    private int _drag = -1;
    private Point _start, _origin;
    private ScreenPoint _position;
    private double _scale = 1;
    private bool _moved;
    public bool IsDragging => _drag >= 0;

    public void AddGroup(Control control, int index)
    {
        control.Cursor = new Cursor(StandardCursorType.SizeAll);
        control.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
            _drag = index;
            _start = e.GetPosition(this);
            _position = groups[index].Offset;
            _moved = false;
            control.ZIndex = 2;
            e.Pointer.Capture(control);
            e.Handled = true;
        };
        control.PointerMoved += (_, e) =>
        {
            if (_drag != index) return;
            UpdatePosition(e.GetPosition(this), index);
            InvalidateArrange();
            e.Handled = true;
        };
        control.PointerReleased += (_, e) =>
        {
            if (_drag != index || e.InitialPressMouseButton != MouseButton.Left) return;
            UpdatePosition(e.GetPosition(this), index);
            _drag = -1;
            control.ZIndex = 0;
            e.Pointer.Capture(null);
            InvalidateArrange();
            e.Handled = true;
            if (_moved)
            {
                var neighbors = groups.Where(group => group.Id != groups[index].Id)
                    .SelectMany(group => group.Screens.Select(screen => DeviceScreenLayout.Translate(screen, group.Offset))).ToArray();
                commit(groups[index].Id, DeviceScreenLayout.Snap(groups[index].Screens, neighbors, _position));
            }
            else select(groups[index].Id);
        };
        control.PointerCaptureLost += (_, _) =>
        {
            if (_drag != index) return;
            _drag = -1;
            control.ZIndex = 0;
            InvalidateArrange();
            cancel();
        };
        Children.Add(control);
    }

    private void UpdatePosition(Point pointer, int index)
    {
        var delta = pointer - _start;
        if (!_moved && Math.Abs(delta.X) + Math.Abs(delta.Y) < 4) return;
        _moved = true;
        _position = DeviceScreenLayout.Add(groups[index].Offset,
            new ScreenPoint((int)Math.Round(delta.X / _scale), (int)Math.Round(delta.Y / _scale)));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(240, 265);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (groups.Length == 0)
        {
            foreach (var child in Children) child.Arrange(new Rect(finalSize));
            return finalSize;
        }

        if (_drag < 0)
        {
            var bounds = DeviceScreenLayout.Bounds(groups.SelectMany(group =>
                group.Screens.Select(screen => DeviceScreenLayout.Translate(screen, group.Offset))));
            _scale = Math.Max(0.0001, Math.Min(finalSize.Width * .80 / bounds.Width, finalSize.Height * .70 / bounds.Height));
            _origin = new((finalSize.Width - bounds.Width * _scale) / 2 - bounds.X * _scale,
                (finalSize.Height - bounds.Height * _scale) / 2 - bounds.Y * _scale);
        }
        for (int index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            var r = DeviceScreenLayout.Translate(DeviceScreenLayout.Bounds(group.Screens), _drag == index ? _position : group.Offset);
            Children[index].Arrange(new Rect(_origin.X + r.X * _scale, _origin.Y + r.Y * _scale,
                r.Width * _scale, r.Height * _scale));
        }
        return finalSize;
    }
}

internal sealed class ScreenGroupTile(ScreenGroup group, bool selected, IBrush accent, IBrush border) : Control
{
    private static readonly IBrush Screen = SolidColorBrush.Parse("#10231D");
    private static readonly IBrush Resolution = SolidColorBrush.Parse("#B8CDC5");

    public override void Render(DrawingContext context)
    {
        var outer = DeviceScreenLayout.Bounds(group.Screens);
        double scale = Bounds.Width / outer.Width;
        var frame = new Pen(selected ? accent : border, selected ? 2 : 1);
        for (int i = 0; i < group.Screens.Length; i++)
        {
            var screen = group.Screens[i];
            var rect = new Rect((screen.X - outer.X) * scale + 2, (screen.Y - outer.Y) * scale + 2,
                Math.Max(1, screen.Width * scale - 4), Math.Max(1, screen.Height * scale - 4));
            context.DrawRectangle(Screen, frame, rect, 5, 5);
            if (rect.Width > 18)
                DrawText(context, group.Name, rect, 11, Brushes.White, 3);
            if (rect.Width > 35)
                DrawText(context, i == 0 ? "主屏" : $"扩展屏 {i}", rect, 10, Resolution, 17);
            if (rect.Width >= 66)
                DrawText(context, $"{screen.Width} × {screen.Height}", rect, 9, Resolution, 29);
        }
    }

    private static void DrawText(DrawingContext context, string label, Rect clip, double size, IBrush brush, int top)
    {
        if (clip.Height < top + size) return;
        using var clipped = context.PushClip(clip);
        context.DrawText(new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, size, brush), new Point(clip.X + 5, clip.Y + top));
    }
}

internal sealed class TopologyGrid(IBrush background, IBrush dots) : Control
{
    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(background, null, new Rect(Bounds.Size));
        for (double x = 9; x < Bounds.Width; x += 18)
        for (double y = 9; y < Bounds.Height; y += 18)
            context.DrawEllipse(dots, null, new Point(x, y), 0.8, 0.8);
    }
}
