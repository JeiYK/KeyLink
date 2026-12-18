using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace KeyLink.Desktop.Platform.Screenshots;

internal static class MacScreenCapture
{
    private const string Quartz = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    public static Screen? ScreenAtCursor(Screens screens)
    {
        nint mouse = CGEventCreate(0);
        if (mouse == 0) return screens.Primary;
        try
        {
            var position = CGEventGetLocation(mouse);
            return screens.All.FirstOrDefault(screen => screen.TryGetPlatformHandle() is { HandleDescriptor: "CGDirectDisplayID" } handle
                && GlobalBounds((uint)handle.Handle).Contains(new PixelPoint((int)Math.Floor(position.X), (int)Math.Floor(position.Y))))
                ?? screens.Primary;
        }
        finally { CFRelease(mouse); }
    }

    public static async Task<Bitmap> CaptureAsync(Screen screen, CancellationToken token)
    {
        if (!CGPreflightScreenCaptureAccess() && !CGRequestScreenCaptureAccess())
            throw new UnauthorizedAccessException("请在「系统设置 → 隐私与安全性 → 屏幕录制」允许 KeyLink，然后重试。必要时退出并重新打开 KeyLink。");
        uint display = screen.TryGetPlatformHandle() is { HandleDescriptor: "CGDirectDisplayID" } handle
            ? (uint)handle.Handle : CGMainDisplayID();
        var bounds = GlobalBounds(display);
        string path = Path.Combine(Path.GetTempPath(), $"keylink-capture-{Guid.NewGuid():N}.png");
        try
        {
            var start = new ProcessStartInfo("/usr/sbin/screencapture") { UseShellExecute = false };
            start.ArgumentList.Add("-x");
            start.ArgumentList.Add("-R" + FormattableString.Invariant($"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}"));
            start.ArgumentList.Add(path);
            using var process = Process.Start(start) ?? throw new IOException("无法启动 macOS 截图服务。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
                token.ThrowIfCancellationRequested();
                throw new IOException("macOS 截图服务未及时响应。");
            }
            if (process.ExitCode != 0 || !File.Exists(path)) throw new IOException("无法读取屏幕，请检查 KeyLink 的屏幕录制权限。");
            using var image = File.OpenRead(path);
            return new Bitmap(image);
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static PixelRect GlobalBounds(uint id)
    {
        var rect = CGDisplayBounds(id);
        return new((int)rect.Origin.X, (int)rect.Origin.Y, (int)rect.Size.X, (int)rect.Size.Y);
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct CGPoint(double X, double Y);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct CGRect(CGPoint Origin, CGPoint Size);
    [DllImport(Quartz)] private static extern nint CGEventCreate(nint source);
    [DllImport(Quartz)] private static extern CGPoint CGEventGetLocation(nint e);
    [DllImport(Quartz)] private static extern uint CGMainDisplayID();
    [DllImport(Quartz)] private static extern CGRect CGDisplayBounds(uint display);
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(Quartz)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestScreenCaptureAccess();
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);
}
