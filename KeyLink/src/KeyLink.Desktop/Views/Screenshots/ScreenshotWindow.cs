using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using KeyLink.Desktop.Views.Themes;

namespace KeyLink.Desktop.Views.Screenshots;

internal sealed class ScreenshotWindow : Window
{
    private readonly ClientTheme _theme;
    private readonly ScreenshotCanvas _canvas;
    private readonly Canvas _overlay = new();
    private readonly Border _toolbar, _sizeTag;
    private readonly TextBlock _size = new() { Foreground = Brushes.White, FontSize = 12 };
    private readonly TextBlock _status;
    private readonly Button _undo, _finish, _cancel;
    private readonly Dictionary<ScreenshotTool, Button> _tools = [];
    private TextBox? _editor;
    private Point _textOrigin;
    private IBrush _textColor = Brushes.Red;
    private bool _saving, _closed;

    public ScreenshotWindow(Screen screen, Bitmap desktop, ClientTheme theme, Func<RenderTargetBitmap, Task> copy)
    {
        _theme = theme;
        Title = "KeyLink 截图";
        SystemDecorations = SystemDecorations.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        CanResize = false;
        Background = Brushes.Black;
        Position = screen.Bounds.Position;
        Width = screen.Bounds.Width / screen.Scaling;
        Height = screen.Bounds.Height / screen.Scaling;

        _canvas = new ScreenshotCanvas(desktop) { SelectionBrush = theme.Accent, Cursor = new Cursor(StandardCursorType.Cross) };
        _canvas.CommitText = CommitText;
        _canvas.TextRequested += BeginText;
        _sizeTag = new Border
        {
            Background = theme.Ink, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 3),
            Child = _size, IsHitTestVisible = false
        };

        var toolRow = new WrapPanel { ItemSpacing = 3, LineSpacing = 3 };
        AddTool(ScreenshotTool.Rectangle, "矩形");
        AddTool(ScreenshotTool.Line, "画线");
        AddTool(ScreenshotTool.Text, "文字");
        var colors = new[] { ("红色", Brushes.Red), ("黄色", Brushes.Gold), ("绿色", Brushes.ForestGreen),
            ("蓝色", Brushes.DodgerBlue), ("白色", Brushes.White), ("黑色", Brushes.Black) };
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (name, color) in colors)
        {
            var swatch = new Border { Width = 12, Height = 12, Background = color, CornerRadius = new CornerRadius(6),
                BorderBrush = theme.Line, BorderThickness = new Thickness(1) };
            var button = ActionButton(name, () => { });
            button.Content = swatch;
            button.Padding = new Thickness(3, 6);
            button.Click += (_, _) =>
            {
                CommitText();
                _canvas.Ink = color;
                MarkColor();
            };
            ToolTip.SetTip(button, name);
            palette.Children.Add(button);
        }
        toolRow.Children.Add(palette);

        _undo = ActionButton("撤销", () => { CommitText(); _canvas.Undo(); });
        _cancel = ActionButton("取消", Close);
        _finish = ActionButton("完成", () => { });
        _finish.Background = theme.Accent;
        _finish.Foreground = Brushes.White;
        _finish.Resources["ButtonBackgroundPointerOver"] = theme.AccentHover;
        _finish.Resources["ButtonBackgroundPressed"] = theme.AccentPressed;
        _finish.Resources["ButtonForegroundPointerOver"] = Brushes.White;
        _finish.Resources["ButtonForegroundPressed"] = Brushes.White;
        _finish.Click += async (_, _) => await FinishAsync(copy);
        toolRow.Children.AddRange([_undo, _cancel, _finish]);
        _status = new TextBlock { Foreground = theme.Danger, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var controls = new StackPanel { Spacing = 4, Children = { toolRow, _status } };
        _toolbar = new Border
        {
            Background = Brushes.White, BorderBrush = theme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(5), Child = controls
        };

        _overlay.Children.AddRange([_sizeTag, _toolbar]);
        Content = new Grid { Children = { _canvas, _overlay } };
        _canvas.Changed += Refresh;
        _canvas.SizeChanged += (_, _) => Refresh();
        AddHandler(KeyDownEvent, CancelWithEscape, RoutingStrategies.Tunnel);
        Closed += (_, _) => _closed = true;
        Closing += (_, args) =>
        {
            if (_saving && args.CloseReason == WindowCloseReason.WindowClosing) args.Cancel = true;
        };
        MarkColor();
        Refresh();

        void AddTool(ScreenshotTool tool, string title)
        {
            var button = ActionButton(title, () =>
            {
                CommitText();
                _canvas.Tool = tool;
                Refresh();
            });
            _tools.Add(tool, button);
            toolRow.Children.Add(button);
        }

        void MarkColor()
        {
            for (int i = 0; i < colors.Length; i++)
                ((Button)palette.Children[i]).Background = ReferenceEquals(_canvas.Ink, colors[i].Item2) ? theme.AccentSoft : Brushes.Transparent;
        }
    }

    private Button ActionButton(string title, Action run)
    {
        var button = new Button
        {
            Content = title, FontSize = 12, CornerRadius = new CornerRadius(5), Background = Brushes.Transparent,
            Foreground = _theme.Ink, Padding = new Thickness(7, 5)
        };
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => run();
        return button;
    }

    private void Refresh()
    {
        _sizeTag.IsVisible = _canvas.HasSelection;
        _toolbar.IsVisible = _canvas.HasSelection && !_canvas.Dragging;
        _undo.IsEnabled = !_saving && (_canvas.CanUndo || _editor is not null);
        _finish.IsEnabled = _cancel.IsEnabled = !_saving;
        foreach (var (tool, button) in _tools)
            button.Background = _canvas.Tool == tool ? _theme.AccentSoft : Brushes.Transparent;
        if (!_canvas.HasSelection) return;

        double width = _canvas.Bounds.Width, height = _canvas.Bounds.Height;
        if (width <= 0 || height <= 0) return;
        const double gap = 5;
        var area = _canvas.SelectionOnCanvas;
        _size.Text = $"{_canvas.Selection.Width} × {_canvas.Selection.Height} px";
        _sizeTag.Measure(new Size(width, height));
        Canvas.SetLeft(_sizeTag, Math.Clamp(area.Left, 0, Math.Max(0, width - _sizeTag.DesiredSize.Width)));
        Canvas.SetTop(_sizeTag, area.Top >= _sizeTag.DesiredSize.Height + gap
            ? area.Top - _sizeTag.DesiredSize.Height - gap : area.Top + gap);
        if (!_toolbar.IsVisible) return;
        _toolbar.MaxWidth = Math.Max(1, width - 2 * gap);
        _toolbar.Measure(new Size(_toolbar.MaxWidth, height));
        var size = _toolbar.DesiredSize;
        Canvas.SetLeft(_toolbar, Math.Clamp(area.Right - size.Width, 0, Math.Max(0, width - size.Width)));
        double top = area.Bottom + gap + size.Height <= height ? area.Bottom + gap : area.Top - size.Height - gap;
        if (top < 0) top = area.Bottom - size.Height - gap;
        Canvas.SetTop(_toolbar, Math.Clamp(top, 0, Math.Max(0, height - size.Height)));
    }

    private void BeginText(Point position)
    {
        if (_saving) return;
        CommitText();
        var area = _canvas.SelectionOnCanvas;
        if (area.Width < 8 || area.Height < 8) return;
        _textOrigin = new Point(Math.Min(position.X, area.Right - Math.Min(area.Width, 64)),
            Math.Min(position.Y, area.Bottom - Math.Min(area.Height, 32)));
        _textColor = _canvas.Ink;
        _editor = new TextBox
        {
            Watermark = "输入文字，按 Enter 确认", Width = Math.Min(228, area.Right - _textOrigin.X),
            MinWidth = 0, MinHeight = 28, FontSize = 16, MaxLength = 256, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(4), Background = Brushes.White, BorderBrush = _theme.Accent
        };
        Canvas.SetLeft(_editor, _textOrigin.X);
        Canvas.SetTop(_editor, _textOrigin.Y);
        // Keep the toolbar in front when the selection fills the display.
        _overlay.Children.Insert(1, _editor);
        _editor.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitText();
            e.Handled = true;
        };
        _editor.Focus();
        Refresh();
    }

    private void CommitText()
    {
        if (_editor is not { } editor) return;
        _editor = null;
        _overlay.Children.Remove(editor);
        _canvas.AddText(_textOrigin, editor.Text ?? string.Empty, _textColor);
        Refresh();
    }

    private void CancelWithEscape(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (!_saving) Close();
        e.Handled = true;
    }

    private async Task FinishAsync(Func<RenderTargetBitmap, Task> copy)
    {
        if (_saving || !_canvas.HasSelection) return;
        CommitText();
        _saving = true;
        _canvas.IsHitTestVisible = false;
        _status.IsVisible = false;
        Refresh();
        try
        {
            await copy(_canvas.Export());
            _saving = false;
            if (!_closed) Close();
        }
        catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
        {
            _saving = false;
            if (_closed) return;
            _canvas.IsHitTestVisible = true;
            _status.Text = "无法复制到剪贴板，请重试。";
            _status.IsVisible = true;
            Refresh();
        }
    }
}
