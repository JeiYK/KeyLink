using System.Runtime.InteropServices;

namespace KeyLink.Desktop.Platform.Screenshots;

internal sealed class MacScreenshotHotkey : IScreenshotHotkey
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const uint Keyboard = 0x6B657962, HotkeyPressed = 5;
    private const uint DirectObject = 0x2D2D2D2D, HotkeyIdType = 0x686B6964;
    private static readonly HotkeyId Id = new(0x4B4C4E4B, 1);
    private readonly EventHandlerProc _handler;
    private readonly Action _activate;
    private nint _eventHandler, _hotkey;
    private uint _modifiers;

    public MacScreenshotHotkey(Action activate)
    {
        _activate = activate;
        _handler = Receive;
        var kind = new EventType(Keyboard, HotkeyPressed);
        InstallEventHandler(GetApplicationEventTarget(), _handler, 1, ref kind, 0, out _eventHandler);
    }

    public bool Register(ScreenshotShortcut shortcut)
    {
        if (_eventHandler == 0) return false;
        const uint option = 1 << 11, control = 1 << 12, shift = 1 << 9;
        uint next = shortcut switch
        {
            ScreenshotShortcut.AltShiftQ => option | shift,
            ScreenshotShortcut.ControlAltQ => option | control,
            _ => option
        };
        if (_hotkey != 0 && next == _modifiers) return true;
        if (_hotkey != 0) UnregisterEventHotKey(_hotkey);
        _hotkey = 0;
        if (TryRegister(next))
        {
            _modifiers = next;
            return true;
        }
        if (_modifiers != 0) TryRegister(_modifiers);
        return false;
    }

    private bool TryRegister(uint modifiers) => RegisterEventHotKey(12, modifiers, Id, GetApplicationEventTarget(), 0, out _hotkey) == 0;

    private int Receive(nint call, nint eventRef, nint context)
    {
        if (GetEventParameter(eventRef, DirectObject, HotkeyIdType, 0, 8, 0, out var id) != 0 || id != Id) return -9874;
        _activate();
        return 0;
    }

    public void Dispose()
    {
        if (_hotkey != 0) UnregisterEventHotKey(_hotkey);
        if (_eventHandler != 0) RemoveEventHandler(_eventHandler);
        _hotkey = _eventHandler = 0;
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct EventType(uint Class, uint Kind);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct HotkeyId(uint Signature, uint Id);
    private delegate int EventHandlerProc(nint call, nint eventRef, nint context);
    [DllImport(Carbon)] private static extern nint GetApplicationEventTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(nint target, EventHandlerProc callback, uint count, ref EventType kind, nint context, out nint handler);
    [DllImport(Carbon)] private static extern int RemoveEventHandler(nint handler);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint key, uint modifiers, HotkeyId id, nint target, uint options, out nint hotkey);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(nint hotkey);
    [DllImport(Carbon)] private static extern int GetEventParameter(nint eventRef, uint name, uint type, nint actualType, uint size, nint actualSize, out HotkeyId value);
}
