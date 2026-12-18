using System.Runtime.InteropServices;
using Avalonia.Platform;
using KeyLink.Topology;

namespace KeyLink.Desktop.Platform.Displays;

internal static class MacDisplays
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    public static ScreenBounds[] Screens()
    {
        var ids = new uint[16];
        if (CGGetActiveDisplayList((uint)ids.Length, ids, out uint count) != 0) return [];
        uint main = CGMainDisplayID();
        return ids.Take((int)count).OrderByDescending(id => id == main).Select(id =>
        {
            var box = CGDisplayBounds(id);
            return new ScreenBounds((int)box.Origin.X, (int)box.Origin.Y, (int)box.Size.X, (int)box.Size.Y);
        }).ToArray();
    }

    public static double BackingScale(Screen screen)
    {
        if (screen.TryGetPlatformHandle() is not { HandleDescriptor: "CGDirectDisplayID" } display) return 1;
        nint mode = CGDisplayCopyDisplayMode((uint)display.Handle);
        if (mode == 0) return 1;
        try
        {
            nuint width = CGDisplayModeGetWidth(mode);
            nuint pixels = CGDisplayModeGetPixelWidth(mode);
            return width > 0 && pixels > 0 ? (double)pixels / width : 1;
        }
        finally { CFRelease(mode); }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct CGPoint(double X, double Y);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct CGRect(CGPoint Origin, CGPoint Size);
    [DllImport(CoreGraphics)] private static extern int CGGetActiveDisplayList(uint max, [Out] uint[] displays, out uint count);
    [DllImport(CoreGraphics)] private static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] private static extern CGRect CGDisplayBounds(uint display);
    [DllImport(CoreGraphics)] private static extern nint CGDisplayCopyDisplayMode(uint display);
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayModeGetWidth(nint mode);
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayModeGetPixelWidth(nint mode);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);
}
