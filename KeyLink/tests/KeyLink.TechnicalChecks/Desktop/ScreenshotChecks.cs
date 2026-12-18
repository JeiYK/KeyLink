using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using KeyLink.Desktop.Platform.Screenshots;
using KeyLink.Desktop.Views.Screenshots;
using KeyLink.Desktop.Views.Themes;

internal static class ScreenshotChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        var bounds = new PixelSize(320, 240);
        Require(ScreenshotCanvas.SelectPixels(new Point(330, 250), new Point(-15, -8), bounds)
            == new PixelRect(0, 0, 320, 240), "Screenshot range must normalize direction and clamp to the captured image.");
        using var snapshot = new RenderTargetBitmap(bounds, new Vector(96, 96));
        using (var drawing = snapshot.CreateDrawingContext())
            drawing.FillRectangle(Brushes.White, new Rect(0, 0, 320, 240));
        var probe = new Window();
        var screen = probe.Screens.Primary ?? throw new InvalidOperationException("A desktop screen is required.");
        probe.Close();
        PixelSize? copied = null;
        var window = new ScreenshotWindow(screen, snapshot, ClientTheme.All[0], bitmap =>
        {
            using (bitmap) copied = bitmap.PixelSize;
            return Task.CompletedTask;
        }) { Width = 520, Height = 390, Topmost = false, ShowActivated = false };
        window.Show();
        var canvas = window.GetVisualDescendants().OfType<ScreenshotCanvas>().Single();
        try
        {
            while (canvas.Bounds.Width <= 0) await Task.Delay(20, token);
            var mouse = new Pointer(1, PointerType.Mouse, true);
            Point At(int x, int y) => canvas.TranslatePoint(
                new Point(x * canvas.Bounds.Width / bounds.Width, y * canvas.Bounds.Height / bounds.Height), window)!.Value;
            ulong stamp = (ulong)Environment.TickCount64;
            void Press(Point point) => canvas.RaiseEvent(new PointerPressedEventArgs(canvas, mouse, window, point, ++stamp,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
            void Move(Point point) => canvas.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, canvas, mouse, window, point, ++stamp,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
            void Release(Point point) => canvas.RaiseEvent(new PointerReleasedEventArgs(canvas, mouse, window, point, ++stamp,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

            for (int attempt = 0; attempt < 25 && window.InputHitTest(At(248, 184)) != canvas; attempt++)
                await Task.Delay(20, token);
            Require(window.InputHitTest(At(248, 184)) == canvas,
                $"The editor overlay must allow input to reach the selection canvas, hit {window.InputHitTest(At(248, 184))?.GetType().Name}.");
            Press(At(248, 184));
            Move(At(40, 32));
            Require(canvas.Selection == new PixelRect(40, 32, 208, 152) && canvas.Dragging,
                "The live size must report actual pixels during a reverse drag.");
            Release(At(40, 32));
            Require(canvas.Selection.Size == new PixelSize(208, 152) && !canvas.Dragging,
                "The live pixel size must persist after releasing the pointer.");
            Require(window.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "208 × 152 px" && label.IsEffectivelyVisible),
                "The editor must show the physical selection size after the drag.");

            Press(At(148, 128));
            Move(At(80, 80));
            Release(At(80, 80));
            using var rectangle = canvas.Export();
            Require(rectangle.PixelSize == canvas.Selection.Size && IsRed(rectangle, 40, 55),
                "Export must preserve original pixel dimensions and include the selected outline color.");

            canvas.Tool = ScreenshotTool.Line;
            Press(At(72, 66));
            Move(At(112, 66));
            Release(At(132, 66));
            using var withLine = canvas.Export();
            Require(IsRed(withLine, 64, 34), "Export must include the freehand line.");
            canvas.Undo();
            using var undone = canvas.Export();
            Require(!IsRed(undone, 64, 34) && IsRed(undone, 40, 55), "Undo must remove only the latest annotation.");
            canvas.AddText(window.TranslatePoint(At(153, 65), canvas)!.Value, "TEST", Brushes.Black);
            using var withText = canvas.Export();
            using var before = new MemoryStream();
            using var after = new MemoryStream();
            undone.Save(before);
            withText.Save(after);
            Require(!before.ToArray().SequenceEqual(after.ToArray()), "Export must include entered text.");

            if (OperatingSystem.IsWindows())
            {
                using var captured = WindowsScreenCapture.Capture(screen.Bounds);
                Require(captured.PixelSize == screen.Bounds.Size, "Native Windows capture must match the display pixel dimensions.");
            }

            var finish = window.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "完成"));
            finish.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(copied == new PixelSize(208, 152) && !window.IsVisible,
                "Finish must pass the edited image to the clipboard writer and close the editor.");
        }
        finally { if (window.IsVisible) window.Close(); }
        Console.WriteLine("PASS: screenshot overlay, live pixel dimensions, edited export, undo, completion, and capture.");
    }

    private static bool IsRed(Bitmap image, int x, int y)
    {
        using var png = new MemoryStream();
        image.Save(png);
        png.Position = 0;
        using var bitmap = WriteableBitmap.DecodeToWidth(png, image.PixelSize.Width);
        using var pixels = bitmap.Lock();
        int position = y * pixels.RowBytes + x * 4;
        byte first = Marshal.ReadByte(pixels.Address, position);
        byte green = Marshal.ReadByte(pixels.Address, position + 1);
        byte third = Marshal.ReadByte(pixels.Address, position + 2);
        return Math.Max(first, third) > 210 && green < 50 && Math.Min(first, third) < 50;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
