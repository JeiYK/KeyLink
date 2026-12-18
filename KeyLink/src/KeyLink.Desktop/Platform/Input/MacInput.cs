using System.Runtime.InteropServices;
using KeyLink.Topology;
using KeyLink.Desktop.Collaboration.Input;

namespace KeyLink.Desktop.Platform.Input;

internal sealed class MacInput : INativeInput
{
    private const string Quartz = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const long Marker = 0x4B4C5932;
    private const ulong CapsLockFlag = 0x10000;
    private static readonly Lazy<nint> CommonRunLoopModes = new(() =>
        Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(Foundation), "kCFRunLoopCommonModes")));
    private readonly TapCallback _callback;
    private readonly HashSet<int> _physicalModifiers = [];
    private readonly HashSet<int> _postedModifiers = [];
    private readonly HashSet<int> _buttons = [];
    private bool _capsLockOn;
    private IntPtr _tap, _source, _loop;
    private Func<PhysicalInput, bool>? _capture;

    public MacInput() => _callback = OnEvent;

    internal enum Readiness { Ready, Accessibility, InputMonitoring, Permissions, SecureInput, EventTap }

    public Readiness? Status { get; private set; }

    public bool Available
    {
        get
        {
            Status = CheckReadiness();
            return Status == Readiness.Ready;
        }
    }

    private Readiness CheckReadiness()
    {
        if (CheckPermissions() is { } missing) return missing;
        if (IsSecureEventInputEnabled()) return Readiness.SecureInput;
        if (_tap != IntPtr.Zero && !CGEventTapIsEnabled(_tap))
        {
            CGEventTapEnable(_tap, true);
            if (!CGEventTapIsEnabled(_tap)) RemoveTap();
        }
        if (_tap == IntPtr.Zero && _capture is not null) Install();
        return _tap != IntPtr.Zero && CGEventTapIsEnabled(_tap) ? Readiness.Ready : Readiness.EventTap;
    }

    internal static Readiness? CheckPermissions()
    {
        bool listen = CGPreflightListenEventAccess(), post = CGPreflightPostEventAccess();
        if (!listen && !post) return Readiness.Permissions;
        if (!listen) return Readiness.InputMonitoring;
        if (!post) return Readiness.Accessibility;
        return null;
    }

    internal static Uri AccessibilitySettings { get; } = new("x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility");
    internal static Uri InputMonitoringSettings { get; } = new("x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent");

    public static void RequestInputMonitoring()
    {
        if (!CGPreflightListenEventAccess()) CGRequestListenEventAccess();
    }

    public static void RequestAccessibility()
    {
        if (!CGPreflightPostEventAccess()) CGRequestPostEventAccess();
    }

    internal static string ReadinessText(Readiness? readiness) => readiness switch
    {
        Readiness.Ready => "可用",
        Readiness.Accessibility => "请允许「辅助功能」",
        Readiness.InputMonitoring => "请允许「输入监控」",
        Readiness.Permissions => "请允许「辅助功能」和「输入监控」",
        Readiness.SecureInput => "系统正在保护键盘输入，请退出密码输入界面",
        Readiness.EventTap => "系统键鼠监听未启动，请退出并重新打开 KeyLink",
        _ => "正在检查"
    };

    public ScreenPoint Cursor
    {
        get
        {
            var e = CGEventCreate(IntPtr.Zero);
            if (e == IntPtr.Zero) return default;
            try
            {
                var point = CGEventGetLocation(e);
                return new((int)point.X, (int)point.Y);
            }
            finally { CFRelease(e); }
        }
    }

    public bool Enable(Func<PhysicalInput, bool> capture)
    {
        _capture = capture;
        return Available;
    }

    private void Install()
    {
        int[] types = [1, 2, 3, 4, 5, 6, 7, 10, 11, 12, 22, 25, 26, 27];
        ulong mask = types.Aggregate(0UL, (current, type) => current | (1UL << type));
        _tap = CGEventTapCreate(1, 0, 0, mask, _callback, IntPtr.Zero);
        if (_tap == IntPtr.Zero) return;
        _source = CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
        _loop = CFRunLoopGetMain();
        if (_source == IntPtr.Zero)
        {
            RemoveTap();
            return;
        }
        CFRunLoopAddSource(_loop, _source, CommonRunLoopModes.Value);
        _capsLockOn = (CGEventSourceFlagsState(0) & CapsLockFlag) != 0;
        CGEventTapEnable(_tap, true);
    }

    private IntPtr OnEvent(IntPtr proxy, uint type, IntPtr e, IntPtr context)
    {
        if (type is 0xfffffffe or 0xffffffff)
        {
            CGEventTapEnable(_tap, true);
            return e;
        }
        if (_capture is not { } capture || CGEventGetIntegerValueField(e, 42) == Marker) return e;
        var point = CGEventGetLocation(e);
        int x = (int)point.X, y = (int)point.Y;
        int hid = HidKeys.FromMac.GetValueOrDefault((int)CGEventGetIntegerValueField(e, 9));
        int button = (int)CGEventGetIntegerValueField(e, 3) + 1;
        PhysicalInput input;
        switch (type)
        {
            case 5: case 6: case 7: case 27:
                input = new(InputKind.Move, 0, x, y, (int)CGEventGetIntegerValueField(e, 4), (int)CGEventGetIntegerValueField(e, 5));
                break;
            case 10: case 11:
                input = new(type == 10 ? InputKind.KeyDown : InputKind.KeyUp, hid, x, y);
                break;
            case 12:
                return CaptureModifier(capture, hid, CGEventGetFlags(e), x, y) ? IntPtr.Zero : e;
            case 1: case 3: case 25:
                input = new(InputKind.ButtonDown, type == 1 ? 1 : type == 3 ? 2 : button, x, y); break;
            case 2: case 4: case 26:
                input = new(InputKind.ButtonUp, type == 2 ? 1 : type == 4 ? 2 : button, x, y); break;
            case 22:
                int vertical = (int)Math.Clamp(CGEventGetIntegerValueField(e, 11), -20, 20);
                int horizontal = (int)Math.Clamp(CGEventGetIntegerValueField(e, 12), -20, 20);
                bool block = vertical != 0 && capture(new(InputKind.Wheel, vertical * 120, x, y));
                if (horizontal != 0) block |= capture(new(InputKind.HorizontalWheel, horizontal * 120, x, y));
                return block ? IntPtr.Zero : e;
            default: return e;
        }
        return capture(input) ? IntPtr.Zero : e;
    }

    internal bool CaptureModifier(Func<PhysicalInput, bool> capture, int hid, ulong flags, int x, int y)
    {
        if (hid == 57)
        {
            // Quartz reports the toggle state. Keeping this key pressed until the next toggle
            // would block incoming sessions while Caps Lock is on.
            bool on = (flags & CapsLockFlag) != 0;
            if (on == _capsLockOn) return false;
            _capsLockOn = on;
            bool blocked = capture(new(InputKind.KeyDown, hid, x, y));
            return capture(new(InputKind.KeyUp, hid, x, y)) || blocked;
        }

        ulong specific = hid switch
        {
            224 => 0x01, 225 => 0x02, 226 => 0x20, 227 => 0x08,
            228 => 0x2000, 229 => 0x04, 230 => 0x40, 231 => 0x10, _ => 0
        };
        bool down = (flags & specific) != 0 || (flags & 0x207f) == 0
            && (flags & ModifierFlag(hid)) != 0 && !_physicalModifiers.Contains(hid);
        if (down) _physicalModifiers.Add(hid);
        else _physicalModifiers.Remove(hid);
        return capture(new(down ? InputKind.KeyDown : InputKind.KeyUp, hid, x, y));
    }

    private static ulong ModifierFlag(int key) => key switch
    {
        224 or 228 => 0x40000, 225 or 229 => 0x20000,
        226 or 230 => 0x80000, 227 or 231 => 0x100000, _ => 0
    };

    public bool SupportsKey(int usage) => HidKeys.ToMac.ContainsKey(usage);

    public bool Key(int usage, bool down)
    {
        if (!HidKeys.ToMac.TryGetValue(usage, out int key)) return false;
        if (ModifierFlag(usage) != 0)
        {
            if (down) _postedModifiers.Add(usage);
            else _postedModifiers.Remove(usage);
        }
        var e = CGEventCreateKeyboardEvent(IntPtr.Zero, (ushort)key, down);
        if (e != IntPtr.Zero && ModifierFlag(usage) != 0) CGEventSetType(e, 12);
        return Post(e);
    }

    public bool Move(ScreenPoint point)
    {
        int button = _buttons.FirstOrDefault();
        uint type = button switch { 0 => 5, 1 => 6, 2 => 7, _ => 27 };
        return Post(CGEventCreateMouseEvent(IntPtr.Zero, type, new CGPoint(point.X, point.Y), (uint)Math.Max(button - 1, 0)));
    }

    public bool Button(int button, bool down)
    {
        if (button is < 1 or > 5) return false;
        uint type = button switch { 1 => 1, 2 => 3, _ => 25 };
        var position = Cursor;
        bool result = Post(CGEventCreateMouseEvent(IntPtr.Zero, down ? type : type + 1,
            new CGPoint(position.X, position.Y), (uint)(button - 1)));
        if (result)
        {
            if (down) _buttons.Add(button);
            else _buttons.Remove(button);
        }
        return result;
    }

    public bool Wheel(int amount, bool horizontal)
    {
        int steps = Math.Sign(amount) * Math.Max(1, Math.Abs(amount) / 120);
        return Post(CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, horizontal ? 2u : 1u,
            horizontal ? 0 : steps, horizontal ? steps : 0, 0));
    }

    private bool Post(IntPtr e)
    {
        if (e == IntPtr.Zero) return false;
        try
        {
            if (!CGPreflightPostEventAccess() || IsSecureEventInputEnabled()) return false;
            CGEventSetIntegerValueField(e, 42, Marker);
            CGEventSetFlags(e, _postedModifiers.Aggregate(0UL, (value, key) => value | ModifierFlag(key)));
            CGEventPost(0, e);
            return true;
        }
        finally { CFRelease(e); }
    }

    public void Dispose()
    {
        _capture = null;
        RemoveTap();
    }

    private void RemoveTap()
    {
        if (_tap != IntPtr.Zero) CGEventTapEnable(_tap, false);
        if (_source != IntPtr.Zero) CFRunLoopRemoveSource(_loop, _source, CommonRunLoopModes.Value);
        if (_source != IntPtr.Zero) CFRelease(_source);
        if (_tap != IntPtr.Zero) CFRelease(_tap);
        _source = _tap = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct CGPoint(double X, double Y);
    private delegate IntPtr TapCallback(IntPtr proxy, uint type, IntPtr e, IntPtr context);
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightListenEventAccess();
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightPostEventAccess();
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestListenEventAccess();
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestPostEventAccess();
    [DllImport(Carbon)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool IsSecureEventInputEnabled();
    [DllImport(Quartz)] private static extern IntPtr CGEventTapCreate(uint location, uint placement, uint options, ulong mask, TapCallback callback, IntPtr context);
    [DllImport(Quartz)] private static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGEventTapIsEnabled(IntPtr tap);
    [DllImport(Quartz)] private static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport(Quartz)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort code, [MarshalAs(UnmanagedType.I1)] bool down);
    [DllImport(Quartz)] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, CGPoint point, uint button);
    [DllImport(Quartz)] private static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint count, int a, int b, int c);
    [DllImport(Quartz)] private static extern CGPoint CGEventGetLocation(IntPtr e);
    [DllImport(Quartz)] private static extern long CGEventGetIntegerValueField(IntPtr e, uint field);
    [DllImport(Quartz)] private static extern void CGEventSetIntegerValueField(IntPtr e, uint field, long value);
    [DllImport(Quartz)] private static extern ulong CGEventGetFlags(IntPtr e);
    [DllImport(Quartz)] private static extern ulong CGEventSourceFlagsState(int state);
    [DllImport(Quartz)] private static extern void CGEventSetFlags(IntPtr e, ulong flags);
    [DllImport(Quartz)] private static extern void CGEventSetType(IntPtr e, uint type);
    [DllImport(Quartz)] private static extern void CGEventPost(uint tap, IntPtr e);
    [DllImport(Foundation)] private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);
    [DllImport(Foundation)] private static extern IntPtr CFRunLoopGetMain();
    [DllImport(Foundation)] private static extern void CFRunLoopAddSource(IntPtr loop, IntPtr source, IntPtr mode);
    [DllImport(Foundation)] private static extern void CFRunLoopRemoveSource(IntPtr loop, IntPtr source, IntPtr mode);
    [DllImport(Foundation)] private static extern void CFRelease(IntPtr value);
}
