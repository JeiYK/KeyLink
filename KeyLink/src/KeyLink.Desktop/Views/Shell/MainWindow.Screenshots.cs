using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using KeyLink.Desktop.Platform.Clipboard;
using KeyLink.Desktop.Platform.Screenshots;
using KeyLink.Desktop.Views.Screenshots;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private ScreenshotShortcut _screenshotShortcut = ScreenshotShortcut.AltQ;
    private IScreenshotHotkey? _screenshotHotkey;
    private ScreenshotWindow? _screenshotWindow;
    private CancellationTokenSource? _screenshotCapture;
    private bool _screenshotShortcutRegistered;
    private static bool ScreenshotSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private void InitializeScreenshotHotkey()
    {
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle)
            _screenshotHotkey = new WindowsScreenshotHotkey(handle.Handle, QueueScreenshot);
        else if (OperatingSystem.IsMacOS())
            _screenshotHotkey = new MacScreenshotHotkey(QueueScreenshot);
        _screenshotShortcutRegistered = _screenshotHotkey?.Register(_screenshotShortcut) == true;
        if (ScreenshotSupported && !_screenshotShortcutRegistered)
            ShowMessage("截图快捷键不可用。可在设置中更换，或从托盘开始截图。");
    }

    private void SelectScreenshotShortcut(ScreenshotShortcut shortcut, Avalonia.Controls.ComboBox selection)
    {
        if (shortcut == _screenshotShortcut && _screenshotShortcutRegistered) return;
        if (_screenshotHotkey?.Register(shortcut) != true)
        {
            selection.SelectedIndex = (int)_screenshotShortcut;
            ShowMessage("此截图快捷键不可用，请尝试其他组合。");
            return;
        }
        _screenshotShortcutRegistered = true;
        _screenshotShortcut = shortcut;
        ShowMessage(TrySavePreferences(_discoverySubnets)
            ? $"截图快捷键已设为 {shortcut.Label(OperatingSystem.IsMacOS())}"
            : "截图快捷键已切换，暂时无法保存到本机设置。");
    }

    internal void QueueScreenshot() => Dispatcher.UIThread.Post(async () => await StartScreenshotAsync(),
        DispatcherPriority.Background);

    private bool StartScreenshotFromRemoteControl(IReadOnlySet<int> keys)
    {
        if (!_screenshotShortcutRegistered || _closing || _screenshotCapture is not null || !keys.Any(key => key is 226 or 230)
            || keys.Any(key => key is 227 or 231)) return false;
        bool shift = keys.Any(key => key is 225 or 229);
        bool control = keys.Any(key => key is 224 or 228);
        if (shift != (_screenshotShortcut == ScreenshotShortcut.AltShiftQ)
            || control != (_screenshotShortcut == ScreenshotShortcut.ControlAltQ)) return false;
        QueueScreenshot();
        return true;
    }

    private async Task StartScreenshotAsync()
    {
        if (_closing || !ScreenshotSupported || _screenshotCapture is not null || Clipboard is not { } clipboard) return;
        using var cancellation = new CancellationTokenSource();
        _screenshotCapture = cancellation;
        _input?.SetScreenshotActive(true);
        try
        {
            var screen = OperatingSystem.IsMacOS() ? MacScreenCapture.ScreenAtCursor(Screens)
                : WindowsScreenCapture.Cursor() is { } position ? Screens.ScreenFromPoint(position) ?? Screens.Primary : Screens.Primary;
            if (screen is null) throw new IOException("没有可截图的屏幕。");
            using Bitmap capture = OperatingSystem.IsMacOS() ? await MacScreenCapture.CaptureAsync(screen, cancellation.Token)
                : WindowsScreenCapture.Capture(screen.Bounds);
            cancellation.Token.ThrowIfCancellationRequested();
            var window = new ScreenshotWindow(screen, capture, _theme, bitmap => CopyScreenshotAsync(clipboard, bitmap));
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            _screenshotWindow = window;
            window.Show();
            await closed.Task;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException)
        {
            if (!_closing)
            {
                RestoreFromTray();
                ShowMessage(error is UnauthorizedAccessException ? error.Message : "无法截取当前屏幕，请重试。");
                AddDiagnostic("screenshot.capture_failed", "截图", "无法截取当前屏幕。", warning: true);
            }
        }
        finally
        {
            _screenshotWindow = null;
            _screenshotCapture = null;
            if (!_closing) _input?.SetScreenshotActive(false);
        }
    }

    private async Task CopyScreenshotAsync(IClipboard clipboard, RenderTargetBitmap bitmap)
    {
        await SystemClipboardPort.SetScreenshotAsync(clipboard, bitmap);
        _clipboardSync?.NotifySystemChange();
        if (IsVisible) ShowMessage("截图已复制到剪贴板。");
    }

    private void CancelScreenshot()
    {
        _screenshotCapture?.Cancel();
        _screenshotWindow?.Close();
    }

    private void StopScreenshots()
    {
        _screenshotHotkey?.Dispose();
        _screenshotHotkey = null;
        CancelScreenshot();
    }
}
