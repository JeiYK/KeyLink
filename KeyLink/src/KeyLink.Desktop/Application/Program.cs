using Avalonia;
using Avalonia.Threading;
using KeyLink.Desktop.Platform.Application;

namespace KeyLink.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var instance = new SingleInstance(App.DataDirectory);
        if (!instance.TryAcquire()) return 0;

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, desktop =>
        {
            desktop.Startup += (_, _) =>
            {
                var dispatcher = Dispatcher.UIThread;
                instance.Listen(() => dispatcher.Post(() => (desktop.MainWindow as MainWindow)?.RestoreFromTray()));
            };
        });
    }

    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect();
}
