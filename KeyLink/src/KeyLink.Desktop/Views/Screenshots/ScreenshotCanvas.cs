using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace KeyLink.Desktop.Views.Screenshots;

internal enum ScreenshotTool { Rectangle, Line, Text }

internal sealed class ScreenshotCanvas(Bitmap desktop) : Control
{
    private sealed record Mark(ScreenshotTool Tool, IBrush Color, List<Point> Points, FormattedText? Text = null);

    private static readonly IBrush Shade = new SolidColorBrush(Color.FromArgb(126, 0, 0, 0));
    private readonly List<Mark> _marks = [];
    private Point _start;
    private IPointer? _pointer;
    private Mark? _pending;
    private bool _selecting;

    public PixelRect Selection { get; private set; }
    public bool Dragging => _pointer is not null;
    public bool HasSelection => Selection.Width > 0 && Selection.Height > 0;
    public bool CanUndo => _marks.Count > 0;
    public ScreenshotTool Tool { get; set; }
    public IBrush Ink { get; set; } = Brushes.Red;
    public IBrush SelectionBrush { get; set; } = Brushes.DodgerBlue;
    public event Action? Changed;
    public event Action<Point>? TextRequested;
    public Action? CommitText { get; set; }

    private PixelSize ImageSize => desktop.PixelSize;
    private double ScaleX => Bounds.Width / ImageSize.Width;
    private double ScaleY => Bounds.Height / ImageSize.Height;

    internal static PixelRect SelectPixels(Point a, Point b, PixelSize size)
    {
        int left = Coordinate(Math.Min(a.X, b.X), size.Width);
        int top = Coordinate(Math.Min(a.Y, b.Y), size.Height);
        int right = Coordinate(Math.Max(a.X, b.X), size.Width);
        int bottom = Coordinate(Math.Max(a.Y, b.Y), size.Height);
        return new PixelRect(left, top, right - left, bottom - top);

        static int Coordinate(double value, int maximum) => (int)Math.Round(Math.Clamp(value, 0, maximum));
    }

    public Rect SelectionOnCanvas => new(Selection.X * ScaleX, Selection.Y * ScaleY,
        Selection.Width * ScaleX, Selection.Height * ScaleY);

    private Point ToPixels(Point point) => new(point.X / ScaleX, point.Y / ScaleY);
    private Point ClampToSelection(Point point) => new(
        Math.Clamp(point.X, Selection.X, Selection.Right), Math.Clamp(point.Y, Selection.Y, Selection.Bottom));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Dragging || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var position = e.GetPosition(this);
        if (HasSelection && SelectionOnCanvas.Contains(position) && Tool == ScreenshotTool.Text)
        {
            TextRequested?.Invoke(position);
            e.Handled = true;
            return;
        }

        CommitText?.Invoke();
        _selecting = !HasSelection || !SelectionOnCanvas.Contains(position);
        _start = ToPixels(position);
        if (_selecting)
        {
            _marks.Clear();
            Selection = SelectPixels(_start, _start, ImageSize);
        }
        else _pending = new Mark(Tool, Ink, [ClampToSelection(_start)]);
        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
        Refresh();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pointer != e.Pointer) return;
        UpdateDrag(ToPixels(e.GetPosition(this)));
        if (_selecting) Refresh();
        else InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left) return;
        UpdateDrag(ToPixels(e.GetPosition(this)));
        if (_pending is { Points.Count: > 1 } mark) _marks.Add(mark);
        _pending = null;
        _pointer = null;
        _selecting = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        Refresh();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_pointer != e.Pointer) return;
        _pointer = null;
        _pending = null;
        _selecting = false;
        Refresh();
    }

    private void UpdateDrag(Point point)
    {
        if (_selecting) Selection = SelectPixels(_start, point, ImageSize);
        else if (_pending is { } mark)
        {
            var next = ClampToSelection(point);
            if (mark.Points[^1] == next) return;
            if (mark.Tool == ScreenshotTool.Rectangle && mark.Points.Count == 2) mark.Points[1] = next;
            else mark.Points.Add(next);
        }
    }

    public void AddText(Point position, string text, IBrush color)
    {
        if (!HasSelection || string.IsNullOrWhiteSpace(text)) return;
        var caption = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, Math.Max(ScaleX, ScaleY) > 0 ? 18 / ScaleY : 18, color);
        _marks.Add(new Mark(ScreenshotTool.Text, color, [ClampToSelection(ToPixels(position))], caption));
        Refresh();
    }

    public void Undo()
    {
        if (_marks.Count == 0) return;
        _marks.RemoveAt(_marks.Count - 1);
        Refresh();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.DrawImage(desktop, new Rect(desktop.Size), bounds);
        if (!HasSelection)
        {
            context.FillRectangle(Shade, bounds);
            return;
        }

        var area = SelectionOnCanvas;
        context.FillRectangle(Shade, new Rect(0, 0, bounds.Width, area.Top));
        context.FillRectangle(Shade, new Rect(0, area.Bottom, bounds.Width, bounds.Height - area.Bottom));
        context.FillRectangle(Shade, new Rect(0, area.Top, area.Left, area.Height));
        context.FillRectangle(Shade, new Rect(area.Right, area.Top, bounds.Width - area.Right, area.Height));
        using (context.PushClip(area))
        using (context.PushTransform(Matrix.CreateScale(ScaleX, ScaleY)))
            DrawMarks(context, includePending: true);
        context.DrawRectangle(null, new Pen(SelectionBrush, 1.5), area);
    }

    public RenderTargetBitmap Export()
    {
        if (!HasSelection) throw new InvalidOperationException("请先框选截图范围。");
        var output = new RenderTargetBitmap(Selection.Size, new Vector(96, 96));
        try
        {
            using var context = output.CreateDrawingContext();
            double x = desktop.Size.Width / ImageSize.Width, y = desktop.Size.Height / ImageSize.Height;
            context.DrawImage(desktop, new Rect(Selection.X * x, Selection.Y * y, Selection.Width * x, Selection.Height * y),
                new Rect(0, 0, Selection.Width, Selection.Height));
            using (context.PushTransform(Matrix.CreateTranslation(-Selection.X, -Selection.Y)))
                DrawMarks(context, includePending: false);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void DrawMarks(DrawingContext context, bool includePending)
    {
        foreach (var mark in _marks) Draw(mark);
        if (includePending && _pending is { } pending) Draw(pending);

        void Draw(Mark mark)
        {
            if (mark.Text is { } text)
            {
                context.DrawText(text, mark.Points[0]);
                return;
            }
            var pen = new Pen(mark.Color, 3 / ScaleY, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            if (mark.Tool == ScreenshotTool.Rectangle && mark.Points.Count == 2)
                context.DrawRectangle(null, pen, new Rect(mark.Points[0], mark.Points[1]).Normalize());
            else
                for (int i = 1; i < mark.Points.Count; i++) context.DrawLine(pen, mark.Points[i - 1], mark.Points[i]);
        }
    }

    private void Refresh()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }
}
