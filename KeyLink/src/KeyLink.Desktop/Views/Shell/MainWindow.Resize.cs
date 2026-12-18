using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using KeyLink.Desktop.Platform.Displays;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private const int AspectWidth = 14;
    private const int AspectHeight = 9;
    private const double ResizeAspect = (double)AspectWidth / AspectHeight;
    private const int ReferenceUnits = 100;
    private const uint WmSizing = 0x0214;
    private PixelSize _minimumClientPixels = new(ReferenceUnits * AspectWidth, ReferenceUnits * AspectHeight);
    private Screen? _minimumScreen;

    private enum SizingEdge
    {
        Left = 1, Right, Top, TopLeft, TopRight, Bottom, BottomLeft, BottomRight
    }

    private void InitializeWindowResize()
    {
        // Match the monitor Avalonia uses to center the window at startup.
        SetWindowMinimumSize(Screens.ScreenFromPoint(Position) ?? Screens.Primary);
        Width = MinWidth;
        Height = MinHeight;
        PositionChanged += (_, _) => UpdateWindowMinimumSize();
        ScalingChanged += (_, _) => UpdateWindowMinimumSize(refresh: true);
        Opened += (_, _) => UpdateWindowMinimumSize(refresh: true);

        if (OperatingSystem.IsWindows())
        {
            Win32Properties.AddWndProcHookCallback(this, ConstrainWindowsResize);
        }
        else if (OperatingSystem.IsMacOS() && TryGetPlatformHandle() is IMacOSTopLevelPlatformHandle mac)
        {
            var window = mac.NSWindow;
            if (window != 0)
                SetContentAspectRatio(window, sel_registerName("setContentAspectRatio:"), new(ResizeAspect, 1));
        }
    }

    private void UpdateWindowMinimumSize(bool refresh = false)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        if (refresh || screen != _minimumScreen) SetWindowMinimumSize(screen);
    }

    internal static PixelSize ClientSizeForResolution(PixelSize resolution)
    {
        double scale = Math.Min(resolution.Width / 2560.0, resolution.Height / 1440.0);
        int units = Math.Max(1, (int)Math.Round(ReferenceUnits * scale, MidpointRounding.AwayFromZero));
        return new PixelSize(units * AspectWidth, units * AspectHeight);
    }

    private void SetWindowMinimumSize(Screen? screen)
    {
        if (screen is null || screen.Bounds.Width <= 0 || screen.Bounds.Height <= 0) return;
        var resolution = screen.Bounds.Size;
        double scale = screen.Scaling > 0 ? screen.Scaling : RenderScaling;
        if (OperatingSystem.IsMacOS())
        {
            // Avalonia's macOS screen bounds are in AppKit points, including on Retina displays.
            scale = MacDisplays.BackingScale(screen);
            resolution = PixelSize.FromSize(new Size(resolution.Width, resolution.Height), scale);
        }
        _minimumClientPixels = ClientSizeForResolution(resolution);
        _minimumScreen = screen;
        MinWidth = _minimumClientPixels.Width / scale;
        MinHeight = _minimumClientPixels.Height / scale;
    }

    private nint ConstrainWindowsResize(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmSizing || WindowState != WindowState.Normal || lParam == 0)
            return 0;
        var edge = (SizingEdge)(int)wParam;
        if (edge is < SizingEdge.Left or > SizingEdge.BottomRight
            || !GetWindowRect(window, out var frame) || !GetClientRect(window, out var client))
            return 0;

        // WM_SIZING proposes an outer rectangle in physical pixels. Keep the client area proportional.
        int borderWidth = frame.Width - client.Width;
        int borderHeight = frame.Height - client.Height;
        var next = Marshal.PtrToStructure<ResizeRect>(lParam);
        int requestedWidth = next.Width - borderWidth;
        int requestedHeight = next.Height - borderHeight;
        double width = edge switch
        {
            SizingEdge.Left or SizingEdge.Right => requestedWidth,
            SizingEdge.Top or SizingEdge.Bottom => requestedHeight * ResizeAspect,
            _ => (requestedWidth * ResizeAspect + requestedHeight) * ResizeAspect / (ResizeAspect * ResizeAspect + 1)
        };
        width = Math.Max(width, _minimumClientPixels.Width);
        int frameWidth = (int)Math.Round(width) + borderWidth;
        int frameHeight = (int)Math.Round(width / ResizeAspect) + borderHeight;

        if (edge is SizingEdge.Left or SizingEdge.TopLeft or SizingEdge.BottomLeft)
            next.Left = next.Right - frameWidth;
        else
            next.Right = next.Left + frameWidth;
        if (edge is SizingEdge.Top or SizingEdge.TopLeft or SizingEdge.TopRight)
            next.Top = next.Bottom - frameHeight;
        else
            next.Bottom = next.Top + frameHeight;

        Marshal.StructureToPtr(next, lParam, fDeleteOld: false);
        handled = true;
        return 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResizeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out ResizeRect rect);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out ResizeRect rect);

    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SetContentAspectRatio(nint window, nint selector, Size size);
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
}
