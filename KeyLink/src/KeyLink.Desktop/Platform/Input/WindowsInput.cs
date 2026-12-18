using System.Runtime.InteropServices;
using KeyLink.Topology;
using KeyLink.Desktop.Collaboration.Input;

namespace KeyLink.Desktop.Platform.Input;

internal sealed class WindowsInput : INativeInput
{
    private const uint InjectedMouse = 1;
    private const uint InjectedKey = 0x10;
    private static readonly nuint Marker = 0x4B4C5932;
    private readonly HookProc _keyboard;
    private readonly HookProc _mouse;
    private IntPtr _keyboardHook, _mouseHook;
    private bool _desktopAvailable;
    private long _lastDesktopCheck;
    private Func<PhysicalInput, bool>? _capture;

    internal WindowsInput()
    {
        _keyboard = HandleKey;
        _mouse = HandleMouse;
    }

    public bool Available
    {
        get
        {
            if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero) return false;
            long now = Environment.TickCount64;
            if (now - _lastDesktopCheck > 200)
            {
                _lastDesktopCheck = now;
                _desktopAvailable = IsDefaultDesktop();
            }
            return _desktopAvailable;
        }
    }

    public ScreenPoint Cursor => GetPhysicalCursorPos(out var point) ? new(point.X, point.Y) : default;

    public bool Enable(Func<PhysicalInput, bool> capture)
    {
        if (_keyboardHook != IntPtr.Zero) return true;
        _capture = capture;
        var module = GetModuleHandleW(null);
        _keyboardHook = SetWindowsHookExW(13, _keyboard, module, 0);
        _mouseHook = SetWindowsHookExW(14, _mouse, module, 0);
        if (_keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero) return true;
        Dispose();
        return false;
    }

    private IntPtr HandleKey(int code, nuint message, IntPtr pointer)
    {
        if (code >= 0 && _capture is { } capture)
        {
            var key = Marshal.PtrToStructure<KeyboardHook>(pointer);
            if ((key.Flags & InjectedKey) == 0 && key.Extra != Marker)
            {
                int scan = (int)key.Scan | ((key.Flags & 1) != 0 ? 0xe000 : 0);
                int hid = HidKeys.FromWindows.GetValueOrDefault(scan);
                if (key.VirtualKey == 0x13 || key.VirtualKey == 0x2c) hid = 0;
                if (capture(new((key.Flags & 0x80) != 0 ? InputKind.KeyUp : InputKind.KeyDown, hid, 0, 0)))
                    return new IntPtr(1);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, pointer);
    }

    private IntPtr HandleMouse(int code, nuint message, IntPtr pointer)
    {
        if (code >= 0 && _capture is { } capture)
        {
            var e = Marshal.PtrToStructure<MouseHook>(pointer);
            if ((e.Flags & InjectedMouse) == 0 && e.Extra != Marker)
            {
                var input = (int)message switch
                {
                    0x200 => Movement(e.Point),
                    0x201 => new(InputKind.ButtonDown, 1, e.Point.X, e.Point.Y),
                    0x202 => new(InputKind.ButtonUp, 1, e.Point.X, e.Point.Y),
                    0x204 => new(InputKind.ButtonDown, 2, e.Point.X, e.Point.Y),
                    0x205 => new(InputKind.ButtonUp, 2, e.Point.X, e.Point.Y),
                    0x207 => new(InputKind.ButtonDown, 3, e.Point.X, e.Point.Y),
                    0x208 => new(InputKind.ButtonUp, 3, e.Point.X, e.Point.Y),
                    0x20A => new(InputKind.Wheel, (short)(e.Data >> 16), e.Point.X, e.Point.Y),
                    0x20E => new(InputKind.HorizontalWheel, (short)(e.Data >> 16), e.Point.X, e.Point.Y),
                    0x20B => new(InputKind.ButtonDown, (int)(e.Data >> 16) + 3, e.Point.X, e.Point.Y),
                    0x20C => new(InputKind.ButtonUp, (int)(e.Data >> 16) + 3, e.Point.X, e.Point.Y),
                    _ => (PhysicalInput?)null
                };
                if (input is { } physical && capture(physical)) return new IntPtr(1);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, pointer);
    }

    private PhysicalInput Movement(Point point)
    {
        var previous = Cursor;
        return new(InputKind.Move, 0, point.X, point.Y, point.X - previous.X, point.Y - previous.Y);
    }

    public bool Move(ScreenPoint point)
    {
        int left = GetSystemMetrics(76), top = GetSystemMetrics(77);
        int width = GetSystemMetrics(78), height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0) return false;
        int x = (int)(((long)(point.X - left) * 65536 + width / 2) / width);
        int y = (int)(((long)(point.Y - top) * 65536 + height / 2) / height);
        const uint absoluteVirtualDesktopMoveWithoutCoalescing = 0xE001;
        return SendMouse(absoluteVirtualDesktopMoveWithoutCoalescing, 0, Math.Clamp(x, 0, 65535), Math.Clamp(y, 0, 65535));
    }

    public bool SupportsKey(int usage) => HidKeys.ToWindows.ContainsKey(usage);

    public bool Key(int usage, bool down)
    {
        if (!HidKeys.ToWindows.TryGetValue(usage, out int scan)) return false;
        var value = new NativeInput
        {
            Type = 1,
            Value = new InputUnion
            {
                Key = new KeyData { Scan = (ushort)(scan & 0xff), Flags = 8u | (scan > 0xff ? 1u : 0u) | (down ? 0u : 2u), Extra = Marker }
            }
        };
        return SendInput(1, ref value, Marshal.SizeOf<NativeInput>()) == 1;
    }

    public bool Button(int button, bool down) => button switch
    {
        >= 1 and <= 3 => SendMouse((down ? 2u : 4u) << ((button - 1) * 2), 0),
        4 or 5 => SendMouse(down ? 0x80u : 0x100u, button - 3),
        _ => false
    };
    public bool Wheel(int amount, bool horizontal) => SendMouse(horizontal ? 0x1000u : 0x800u, amount);

    private static bool SendMouse(uint flags, int amount, int x = 0, int y = 0)
    {
        var value = new NativeInput
        {
            Value = new InputUnion { Mouse = new MouseData { X = x, Y = y, Data = amount, Flags = flags, Extra = Marker } }
        };
        return SendInput(1, ref value, Marshal.SizeOf<NativeInput>()) == 1;
    }

    private static bool IsDefaultDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new char[48];
            return GetUserObjectInformationW(desktop, 2, name, name.Length * 2, out int length)
                && length == 16 && name.AsSpan(0, 7).SequenceEqual("Default");
        }
        finally { CloseDesktop(desktop); }
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = _mouseHook = IntPtr.Zero;
        _capture = null;
    }

    [StructLayout(LayoutKind.Sequential)] internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardHook { public uint VirtualKey, Scan, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseHook { public Point Point; public uint Data, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseData { public int X, Y, Data; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyData { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public MouseData Mouse;
        [FieldOffset(0)] public KeyData Key;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputUnion Value; }
    private delegate IntPtr HookProc(int code, nuint message, IntPtr pointer);
    [DllImport("user32")] private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, nuint message, IntPtr pointer);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? module);
    [DllImport("user32")] private static extern uint SendInput(uint count, ref NativeInput input, int size);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern bool GetPhysicalCursorPos(out Point point);
    [DllImport("user32")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformationW(
        IntPtr handle, int index, [Out] char[] name, int size, out int length);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
}
