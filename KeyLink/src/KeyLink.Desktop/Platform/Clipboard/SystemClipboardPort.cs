using System.Runtime.InteropServices;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Google.Protobuf;
using KeyLink.Protocol.V2;
using KeyLink.Desktop.Collaboration.Clipboard;

namespace KeyLink.Desktop.Platform.Clipboard;

internal sealed class SystemClipboardPort(IClipboard clipboard, IStorageProvider storage) : IClipboardPort
{
    private static readonly DataFormat<byte[]> ImageSequenceFormat = DataFormat.CreateBytesApplicationFormat("keylink-image-sequence");

    public long? ReadRevision()
    {
        if (OperatingSystem.IsWindows())
        {
            uint sequence = GetClipboardSequenceNumber();
            return sequence == 0 ? null : sequence;
        }
        if (!OperatingSystem.IsMacOS()) return null;
        var pasteboardClass = objc_getClass("NSPasteboard");
        if (pasteboardClass == IntPtr.Zero) return null;
        var pasteboard = SendObject(pasteboardClass, sel_registerName("generalPasteboard"));
        return pasteboard == IntPtr.Zero ? null : SendInteger(pasteboard, sel_registerName("changeCount"));
    }

    [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendObject(IntPtr target, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendInteger(IntPtr target, IntPtr selector);

    public async Task<ClipboardData> ReadAsync()
    {
        using var transfer = await clipboard.TryGetDataAsync();
        if (transfer is null) return new([]);
        if (transfer.Contains(DataFormat.File) && await transfer.TryGetFilesAsync() is { Length: > 0 } items)
        {
            try { return new(items.OfType<IStorageFile>().Select(item => item.TryGetLocalPath()).OfType<string>().ToArray()); }
            finally { foreach (var item in items) item.Dispose(); }
        }
        if (transfer.Contains(DataFormat.Text) && await transfer.TryGetTextAsync() is { Length: > 0 } text)
            return new([], text);
        if (transfer.Contains(ImageSequenceFormat)
            && await transfer.TryGetValueAsync(ImageSequenceFormat) is { } bytes
            && bytes.Length <= ClipboardCollaboration.ImageLimit + 4096)
        {
            try
            {
                var sequence = ClipboardUpdate.Parser.ParseFrom(bytes);
                if (ClipboardCollaboration.ValidImages(sequence)) return new([], ImageSequence: sequence);
            }
            catch (InvalidProtocolBufferException) { }
        }
        if (!transfer.Contains(DataFormat.Bitmap)) return new([]);
        var imageItems = transfer.GetItems(DataFormat.Bitmap).Take(ClipboardCollaboration.ImageCountLimit + 1).ToArray();
        if (imageItems.Length > ClipboardCollaboration.ImageCountLimit) return new([]);
        var images = new List<Bitmap>();
        try
        {
            foreach (var item in imageItems)
                if (await item.TryGetBitmapAsync() is { } bitmap) images.Add(bitmap);
            return new([], Images: [.. images]);
        }
        catch
        {
            foreach (var bitmap in images) bitmap.Dispose();
            throw;
        }
    }

    public Task SetTextAsync(string text) => clipboard.SetTextAsync(text);

    internal static async Task SetScreenshotAsync(IClipboard clipboard, Bitmap bitmap)
    {
        if (OperatingSystem.IsMacOS())
        {
            using (bitmap) SetMacScreenshot(bitmap);
            return;
        }

        // Keep the bitmap alive until OLE has finished serving the delayed clipboard data.
        var transfer = new ScreenshotTransfer(bitmap);
        await clipboard.SetDataAsync(transfer);
        await clipboard.FlushAsync();
    }

    private static void SetMacScreenshot(Bitmap bitmap)
    {
        using var png = new MemoryStream();
        bitmap.Save(png);
        nint data = CFDataCreate(0, png.GetBuffer(), (nint)png.Length);
        if (data == 0) throw new IOException("无法创建截图的剪贴板数据。");
        nint item = 0;
        try
        {
            var type = SendUtf8(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), "public.png");
            var board = SendObject(objc_getClass("NSPasteboard"), sel_registerName("generalPasteboard"));
            item = SendObject(SendObject(objc_getClass("NSPasteboardItem"), sel_registerName("alloc")), sel_registerName("init"));
            if (board == 0 || item == 0 || type == 0 || !SendData(item, sel_registerName("setData:forType:"), data, type))
                throw new IOException("无法创建截图的剪贴板数据。");
            var items = SendObjectArgument(objc_getClass("NSArray"), sel_registerName("arrayWithObject:"), item);
            if (items == 0) throw new IOException("无法创建截图的剪贴板数据。");
            SendInteger(board, sel_registerName("clearContents"));
            if (!SendBoolean(board, sel_registerName("writeObjects:"), items)) throw new IOException("无法写入剪贴板。");
        }
        finally
        {
            if (item != 0) SendVoid(item, sel_registerName("release"));
            CFRelease(data);
        }
    }

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(CoreFoundation)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendVoid(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendObjectArgument(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendUtf8(nint target, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendBoolean(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendData(nint target, nint selector, nint data, nint type);

    private sealed class ScreenshotTransfer : IDataTransfer, IAsyncDataTransfer
    {
        private readonly DataTransferItem[] _items;
        private Bitmap? _bitmap;

        public ScreenshotTransfer(Bitmap bitmap)
        {
            var item = new DataTransferItem();
            item.SetBitmap(bitmap);
            _items = [item];
            _bitmap = bitmap;
        }

        public IReadOnlyList<DataFormat> Formats { get; } = [DataFormat.Bitmap];
        public IReadOnlyList<IDataTransferItem> Items => _items;
        IReadOnlyList<IAsyncDataTransferItem> IAsyncDataTransfer.Items => _items;
        public void Dispose() => Interlocked.Exchange(ref _bitmap, null)?.Dispose();
    }

    public Task SetImagesAsync(Bitmap[] images, ClipboardUpdate content)
    {
        if (images.Length == 1) return clipboard.SetBitmapAsync(images[0]);
        var transfer = new DataTransfer();
        var first = new DataTransferItem();
        first.SetBitmap(images[0]);
        // Windows exposes one native bitmap. Keep the complete sequence available to KeyLink.
        var sequence = new ClipboardUpdate { Image = content.Image, ContentType = content.ContentType };
        sequence.AdditionalImages.Add(content.AdditionalImages);
        first.Set(ImageSequenceFormat, sequence.ToByteArray());
        transfer.Add(first);
        if (OperatingSystem.IsMacOS())
        {
            foreach (var bitmap in images.Skip(1))
            {
                var item = new DataTransferItem();
                item.SetBitmap(bitmap);
                transfer.Add(item);
            }
        }
        return clipboard.SetDataAsync(transfer);
    }

    public async Task SetFilesAsync(string[] paths)
    {
        var transfer = new DataTransfer();
        var files = new List<IStorageFile>();
        try
        {
            foreach (var path in paths)
            {
                var file = await storage.TryGetFileFromPathAsync(path);
                if (file is null) throw new FileNotFoundException();
                files.Add(file);
                transfer.Add(DataTransferItem.CreateFile(file));
            }
            await clipboard.SetDataAsync(transfer);
            await clipboard.FlushAsync();
        }
        finally
        {
            foreach (var file in files) file.Dispose();
        }
    }
}
