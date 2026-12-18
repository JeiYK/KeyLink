using Avalonia.Media.Imaging;
using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Clipboard;

internal interface IClipboardPort
{
    long? ReadRevision();
    Task<ClipboardData> ReadAsync();
    Task SetTextAsync(string text);
    Task SetImagesAsync(Bitmap[] images, ClipboardUpdate content);
    Task SetFilesAsync(string[] paths);
}

internal sealed record ClipboardData(string[] Paths, string? Text = null, Bitmap[]? Images = null,
    ClipboardUpdate? ImageSequence = null);
