using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using KeyLink.Desktop.Collaboration.Clipboard;

namespace KeyLink.Desktop.Views.Controls;

internal sealed class ClipboardTextPreview(ClipboardCollaboration.ClipRecord record, int lines) : TextBlock
{
    internal const string Omitted = "......";

    protected override Size MeasureOverride(Size availableSize)
    {
        var names = record.Content?.FileList?.Entries.Select(entry => entry.Name).ToArray();
        var content = names is null ? record.Content?.Text?.Utf8Text ?? ""
            : $"[{string.Join(", ", names)}]";
        Text = Fit(content, availableSize.Width, names);
        return base.MeasureOverride(availableSize);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearValue(TextProperty);
        base.OnDetachedFromVisualTree(e);
    }

    private string Fit(string content, double width, string[]? names)
    {
        if (double.IsPositiveInfinity(width)) return content;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        TextLayout Layout(string text) => new(text, typeface, FontSize, Foreground,
            textWrapping: TextWrapping.Wrap, maxWidth: width, maxLines: lines + 1, lineHeight: LineHeight);
        bool Fits(TextLayout layout) => layout.TextLines.Count <= lines
            && layout.TextLines.All(line => line.Width <= width);

        using var full = Layout(content);
        if (Fits(full)) return content;
        if (names is not null)
        {
            int low = 0, high = names.Length - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                using var candidate = Layout(FileArray(names, middle));
                if (Fits(candidate)) low = middle;
                else high = middle - 1;
            }
            return FileArray(names, low);
        }

        var last = full.TextLines[Math.Min(lines, full.TextLines.Count) - 1];
        int end = Math.Min(content.Length, last.FirstTextSourceIndex + last.Length - last.NewLineLength);
        var boundaries = StringInfo.ParseCombiningCharacters(content[..end]);
        int start = 0, stop = boundaries.Length;
        string Prefix(int count) => content[..(count == boundaries.Length ? end : boundaries[count])].TrimEnd() + Omitted;
        while (start < stop)
        {
            int middle = (start + stop + 1) / 2;
            using var candidate = Layout(Prefix(middle));
            if (Fits(candidate)) start = middle;
            else stop = middle - 1;
        }
        return Prefix(start);
    }

    private static string FileArray(string[] names, int count) => count == 0
        ? $"[{Omitted}]" : $"[{string.Join(", ", names.Take(count))}, {Omitted}]";
}

internal sealed class ClipboardImagePreview : Panel
{
    private const double TileWidth = 120, TileHeight = 68, Gap = 8;
    private readonly TextBlock _omitted;
    private readonly int _count;
    private int _visible;
    private double _markerWidth;

    public ClipboardImagePreview(ClipboardCollaboration.ClipRecord record, IBrush background, IBrush line, IBrush ink)
    {
        _count = 1 + record.Content!.AdditionalImages.Count;
        ClipToBounds = true;
        for (int i = 0; i < _count; i++)
        {
            Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8), BorderBrush = line, BorderThickness = new Thickness(1),
                Background = background, Child = new Thumbnail(record, i)
            });
        }
        _omitted = new TextBlock
        {
            Text = ClipboardTextPreview.Omitted, Foreground = ink, FontSize = 12,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        Children.Add(_omitted);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_markerWidth == 0)
        {
            _omitted.Measure(Size.Infinity);
            _markerWidth = _omitted.DesiredSize.Width;
        }
        double width = availableSize.Width;
        _visible = _count * (TileWidth + Gap) - Gap <= width ? _count
            : Math.Clamp((int)((width - _markerWidth) / (TileWidth + Gap)), 0, _count - 1);
        for (int i = 0; i < _count; i++)
        {
            var tile = (Border)Children[i];
            var thumbnail = (Thumbnail)tile.Child!;
            if (i < _visible)
            {
                thumbnail.Load();
                tile.Measure(new Size(TileWidth, TileHeight));
            }
            else thumbnail.Release();
        }
        _omitted.IsVisible = _visible < _count;
        var desiredWidth = _visible < _count ? _visible * (TileWidth + Gap) + _markerWidth
            : _visible * (TileWidth + Gap) - Gap;
        return new Size(Math.Min(width, desiredWidth), TileHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int i = 0; i < _count; i++)
            Children[i].Arrange(i < _visible ? new Rect(i * (TileWidth + Gap), 0, TileWidth, TileHeight) : default);
        _omitted.Arrange(_visible < _count
            ? new Rect(_visible * (TileWidth + Gap), 0, _markerWidth, TileHeight) : default);
        return finalSize;
    }

    private sealed class Thumbnail(ClipboardCollaboration.ClipRecord record, int index) : Image
    {
        public void Load()
        {
            if (Source is not null) return;
            if (record.Content is not { } content) return;
            var image = index == 0 ? content.Image : content.AdditionalImages[index - 1];
            if (image is null) return;
            using var stream = new MemoryStream(image.PngData.ToByteArray(), writable: false);
            try
            {
                Source = image.Width * TileHeight >= image.Height * TileWidth
                    ? Bitmap.DecodeToWidth(stream, (int)Math.Min(TileWidth * 2, image.Width))
                    : Bitmap.DecodeToHeight(stream, (int)Math.Min(TileHeight * 2, image.Height));
            }
            catch (Exception error) when (ClipboardCollaboration.ClipboardFailure(error)) { }
        }

        public void Release()
        {
            var bitmap = Source as Bitmap;
            Source = null;
            bitmap?.Dispose();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Release();
            base.OnDetachedFromVisualTree(e);
        }
    }
}
