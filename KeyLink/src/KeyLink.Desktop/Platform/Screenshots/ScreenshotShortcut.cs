namespace KeyLink.Desktop.Platform.Screenshots;

internal enum ScreenshotShortcut { AltQ, AltShiftQ, ControlAltQ }

internal static class ScreenshotShortcuts
{
    public static string Label(this ScreenshotShortcut value, bool mac) => (value, mac) switch
    {
        (ScreenshotShortcut.AltShiftQ, true) => "Option + Shift + Q",
        (ScreenshotShortcut.ControlAltQ, true) => "Control + Option + Q",
        (_, true) => "Option + Q",
        (ScreenshotShortcut.AltShiftQ, false) => "Alt + Shift + Q",
        (ScreenshotShortcut.ControlAltQ, false) => "Ctrl + Alt + Q",
        _ => "Alt + Q"
    };
}

internal interface IScreenshotHotkey : IDisposable
{
    bool Register(ScreenshotShortcut shortcut);
}
