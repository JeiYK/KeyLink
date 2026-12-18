using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace KeyLink.Desktop;

public sealed class App : Application
{
    internal static string DataDirectory { get; } = Path.Combine(
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } localAppData
            ? localAppData
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeyLink");

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(Path.Combine(DataDirectory, "keylink.db"));
            desktop.MainWindow = window;
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) AddTrayIcon(desktop, window);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void AddTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window)
    {
        var open = new NativeMenuItem("打开 KeyLink");
        open.Click += (_, _) => window.RestoreFromTray();
        var screenshot = new NativeMenuItem("截图");
        screenshot.Click += (_, _) => window.QueueScreenshot();
        var exit = new NativeMenuItem("退出 KeyLink");
        exit.Click += (_, _) => desktop.TryShutdown();
        var tray = new TrayIcon
        {
            Icon = window.Icon,
            ToolTipText = "KeyLink",
            Menu = new NativeMenu { Items = { open, screenshot, new NativeMenuItemSeparator(), exit } },
            IsVisible = true
        };
        tray.Clicked += (_, _) => window.RestoreFromTray();
        TrayIcon.SetIcons(this, [tray]);

        window.Closing += (_, args) =>
        {
            if (args.CloseReason != WindowCloseReason.WindowClosing) return;
            args.Cancel = true;
            if (window.OwnedWindows.Count == 0) window.Hide();
        };
    }
}
