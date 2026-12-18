using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    internal Task<bool> ConfirmAsync(string title, string prompt, string detail, string confirmLabel, string icon, double width)
    {
        var dialog = new ClientDialog(this, title, width);
        var actions = Horizontal(8, Action("取消", "close", () => dialog.Close(false)),
            Action(confirmLabel, icon, () => dialog.Close(true), primary: true));
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var body = Vertical(14,
            Horizontal(9, Tile(icon, 34, WarningSurface, WarningInk), Text(prompt, 21, _theme.Ink, FontWeight.Bold)),
            Text(detail, 12, _theme.Muted, wrap: true), actions);
        body.Margin = new Thickness(22);
        dialog.Body = body;
        return dialog.ShowDialog<bool>(this);
    }

    private sealed class ClientDialog : Window
    {
        private const double DialogCornerRadius = 12;
        private static readonly Uri WindowControls = new("avares://KeyLink/Views/Themes/WindowControls.axaml");
        private readonly ScrollViewer _body = Scroll(new Panel());

        protected override Type StyleKeyOverride => typeof(Window);

        internal Control Body
        {
            set => _body.Content = value;
        }

        internal ClientDialog(MainWindow owner, string title, double width)
        {
            Title = $"KeyLink · {title}";
            Width = width;
            MaxHeight = 635;
            SizeToContent = SizeToContent.Height;
            SystemDecorations = SystemDecorations.None;
            CanResize = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            TransparencyBackgroundFallback = Brushes.White;
            Background = Brushes.Transparent;
            FontFamily = owner.FontFamily;
            RequestedThemeVariant = owner.RequestedThemeVariant;
            Icon = owner.Icon;
            Styles.Add(new StyleInclude(WindowControls) { Source = WindowControls });
            owner.ApplyWindowControlColors(this);

            var close = new Button { Height = 42 };
            close.Classes.Add("window-control");
            close.Classes.Add("close");
            AutomationProperties.SetName(close, "关闭弹窗");
            AutomationProperties.SetAutomationId(close, "DialogClose");
            ToolTip.SetTip(close, "关闭");
            close.Click += (_, _) => Close();

            var caption = Text(title, 13, owner._theme.Ink, FontWeight.SemiBold, margin: new Thickness(16, 0, 0, 0));
            var header = new Border
            {
                Background = owner._theme.Header, BorderBrush = owner._theme.Line, BorderThickness = new Thickness(0, 0, 0, 1),
                Child = Pair(caption, close)
            };
            header.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
                    || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
                e.Handled = true;
                BeginMoveDrag(e);
            };
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                Close();
            };

            var layout = Rows("Auto,*", header, _body);
            layout.RowSpacing = 0;
            var frame = Frame(layout, Brushes.White, owner._theme.Line, new Thickness(0), radius: DialogCornerRadius);
            var clip = new RectangleGeometry(default, DialogCornerRadius, DialogCornerRadius);
            frame.Clip = clip;
            frame.SizeChanged += (_, e) => clip.Rect = new Rect(e.NewSize);
            Content = frame;
        }
    }
}
