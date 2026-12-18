using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace KeyLink.Desktop.Platform.Screenshots;

internal static class WindowsScreenCapture
{
    public static PixelPoint? Cursor() => GetCursorPos(out var position) ? new PixelPoint(position.X, position.Y) : null;

    public static Bitmap Capture(PixelRect bounds)
    {
        nint desktop = GetDC(0);
        if (desktop == 0) throw new IOException("无法读取桌面。");
        nint memory = 0, image = 0, previous = 0, pixels = 0;
        try
        {
            memory = CreateCompatibleDC(desktop);
            image = CreateCompatibleBitmap(desktop, bounds.Width, bounds.Height);
            if (memory == 0 || image == 0) throw new IOException("无法创建截图缓冲区。");
            previous = SelectObject(memory, image);
            if (previous is 0 or -1) throw new IOException("无法选定截图缓冲区。");
            const uint sourceCopy = 0x00CC0020, captureLayered = 0x40000000;
            if (!BitBlt(memory, 0, 0, bounds.Width, bounds.Height, desktop, bounds.X, bounds.Y, sourceCopy | captureLayered)
                && !BitBlt(memory, 0, 0, bounds.Width, bounds.Height, desktop, bounds.X, bounds.Y, sourceCopy))
                throw new IOException("无法读取当前屏幕。");

            SelectObject(memory, previous);
            previous = 0;
            var info = new BitmapInfo
            {
                Size = 40, Width = bounds.Width, Height = -bounds.Height, Planes = 1, Bits = 32
            };
            int stride = checked(bounds.Width * 4);
            pixels = Marshal.AllocHGlobal(checked(stride * bounds.Height));
            if (GetDIBits(desktop, image, 0, (uint)bounds.Height, pixels, ref info, 0) != bounds.Height)
                throw new IOException("无法读取截图像素。");
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, pixels, bounds.Size, new Vector(96, 96), stride);
        }
        finally
        {
            if (previous is not (0 or -1)) SelectObject(memory, previous);
            if (image != 0) DeleteObject(image);
            if (memory != 0) DeleteDC(memory);
            if (pixels != 0) Marshal.FreeHGlobal(pixels);
            ReleaseDC(0, desktop);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct NativePoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant, Color;
    }

    [DllImport("user32")] private static extern bool GetCursorPos(out NativePoint position);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern bool BitBlt(nint dc, int x, int y, int width, int height, nint source, int sx, int sy, uint mode);
    [DllImport("gdi32")] private static extern int GetDIBits(nint dc, nint bitmap, uint first, uint lines, nint pixels, ref BitmapInfo info, uint usage);
}
