using System.Runtime.InteropServices;

namespace KeyLink.Desktop.Platform.Clipboard;

internal sealed class WindowsClipboardListener : IDisposable
{
    private readonly IntPtr _window;
    private readonly SubclassProc _callback;
    private readonly Action _changed;
    private bool _listening;

    public WindowsClipboardListener(IntPtr window, Action changed)
    {
        _window = window;
        _changed = changed;
        _callback = WindowProcedure;
        if (window == IntPtr.Zero || !SetWindowSubclass(window, _callback, 1, 0)) return;
        _listening = AddClipboardFormatListener(window);
        if (!_listening) RemoveWindowSubclass(window, _callback, 1);
    }

    private IntPtr WindowProcedure(IntPtr window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == 0x031D) _changed();
        if (message == 0x0082) Dispose();
        return DefSubclassProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (!_listening) return;
        _listening = false;
        RemoveClipboardFormatListener(_window);
        RemoveWindowSubclass(_window, _callback, 1);
    }

    private delegate IntPtr SubclassProc(IntPtr window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("user32")] private static extern bool AddClipboardFormatListener(IntPtr window);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(IntPtr window);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(IntPtr window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern IntPtr DefSubclassProc(IntPtr window, uint message, nuint wParam, nint lParam);
}
