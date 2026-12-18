using System.Runtime.InteropServices;

namespace KeyLink.Desktop.Platform.Screenshots;

internal sealed class WindowsScreenshotHotkey : IScreenshotHotkey
{
    private const int HotkeyId = 0x4B51;
    private const nuint SubclassId = 2;
    private readonly nint _window;
    private readonly SubclassProc _procedure;
    private readonly Action _activate;
    private bool _subclassed, _registered;
    private uint _modifiers;

    public WindowsScreenshotHotkey(nint window, Action activate)
    {
        _window = window;
        _activate = activate;
        _procedure = Receive;
        _subclassed = SetWindowSubclass(_window, _procedure, SubclassId, 0);
    }

    public bool Register(ScreenshotShortcut shortcut)
    {
        if (!_subclassed) return false;
        const uint alt = 1, control = 2, shift = 4, noRepeat = 0x4000;
        uint next = (shortcut switch
        {
            ScreenshotShortcut.AltShiftQ => alt | shift,
            ScreenshotShortcut.ControlAltQ => alt | control,
            _ => alt
        }) | noRepeat;
        if (_registered && next == _modifiers) return true;
        if (_registered) UnregisterHotKey(_window, HotkeyId);
        if (RegisterHotKey(_window, HotkeyId, next, 'Q'))
        {
            _modifiers = next;
            return _registered = true;
        }
        _registered = _modifiers != 0 && RegisterHotKey(_window, HotkeyId, _modifiers, 'Q');
        return false;
    }

    private nint Receive(nint window, uint message, nuint parameter, nint detail, nuint id, nuint data)
    {
        if (message == 0x0312 && parameter == HotkeyId)
        {
            _activate();
            return 0;
        }
        if (message == 0x0082) Dispose();
        return DefSubclassProc(window, message, parameter, detail);
    }

    public void Dispose()
    {
        if (!_subclassed) return;
        _subclassed = false;
        if (_registered) UnregisterHotKey(_window, HotkeyId);
        _registered = false;
        RemoveWindowSubclass(_window, _procedure, SubclassId);
    }

    private delegate nint SubclassProc(nint window, uint message, nuint parameter, nint detail, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint window, SubclassProc proc, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint window, uint msg, nuint parameter, nint detail);
    [DllImport("user32")] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32")] private static extern bool UnregisterHotKey(nint window, int id);
}
