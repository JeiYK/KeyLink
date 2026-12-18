using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Network;
using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Clipboard;

[Flags]
internal enum ClipboardTypes : uint { Text = 1, Image = 2, Files = 4, All = Text | Image | Files }

internal sealed partial class ClipboardCollaboration : IDisposable
{
    internal const int HistoryLimit = 20;
    internal const int ImageCountLimit = 32;
    private const int TextLimit = 1024 * 1024;
    internal const int ImageLimit = 8 * 1024 * 1024;
    private const int FileListLimit = 512 * 1024;
    private const int ItemLimit = 500;
    internal const int OfferLifetimeMs = 300_000;
    private const long PixelLimit = 16_777_216;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private readonly ByteString _localId;
    private readonly TrustedConnections _connections;
    private readonly IClipboardPort _clipboard;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(75) };
    private readonly SemaphoreSlim _clipboardAccess = new(1);
    private readonly Dictionary<PeerChannel, ClipboardTypes> _remote = [];
    private readonly List<ClipRecord> _records = [];
    private readonly List<RemoteOffer> _offers = [];
    private readonly Dictionary<ByteString, LocalOffer> _localOffers = [];
    private ByteString? _lastHash;
    private long? _lastRevision;
    private bool _baseline = true, _disposed;
    private long _nextStatus;
    private Bitmap[] _clipboardImages = [];
    private int _generation;
    private int _historyGeneration;
    private bool _clipboardChanged;
    private long _nextRead, _nextProbe;
    private readonly Dictionary<(PeerChannel Channel, ByteString Id), long> _acknowledgements = [];

    internal sealed class ClipRecord(DateTimeOffset time, Guid? peer, ClipboardUpdate content, string[]? paths)
    {
        public DateTimeOffset Time { get; set; } = time;
        public Guid? Peer { get; } = peer;
        public ClipboardUpdate? Content { get; private set; } = content;
        public string[]? Paths { get; set; } = paths;

        public void Release()
        {
            Content = null;
            Paths = null;
        }
    }
    internal sealed record RemoteOffer(PeerChannel Channel, FileListOffer List, long Expires);
    private sealed record LocalFile(string Path, string Name, long Length, DateTime Modified);
    private sealed record LocalOffer(LocalFile[] Files, ulong TotalBytes, long Expires, HashSet<PeerChannel> Recipients);

    public bool Enabled { get; private set; }
    public int ConnectedCount => _remote.Keys.Count(CanSync);
    public ClipboardTypes AllowedTypes { get; private set; } = ClipboardTypes.All;
    public string? LastError { get; private set; }
    public IReadOnlyList<ClipRecord> Records => _records;
    public IReadOnlyList<RemoteOffer> Offers => _offers;
    public event Action? Changed;

    public ClipboardCollaboration(Guid id, TrustedConnections connections, IClipboardPort clipboard, bool enabled, string? transferDirectory = null)
    {
        _localId = ProtocolIds.Encode(id);
        _connections = connections;
        _clipboard = clipboard;
        Enabled = enabled;
        _transferDirectory = transferDirectory;
        LoadTransferCheckpoints();
        _lastRevision = _clipboard.ReadRevision();
        _baseline = true;
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    public void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        _generation++;
        _lastRevision = _clipboard.ReadRevision();
        _baseline = true;
        _lastHash = null;
        _clipboardChanged = false;
        _nextProbe = Environment.TickCount64 + 1000;
        LastError = null;
        if (!enabled)
        {
            _offers.Clear();
            _localOffers.Clear();
            _acknowledgements.Clear();
            StopTransfers("剪贴板同步已关闭");
        }
        BroadcastStatus();
        Changed?.Invoke();
    }

    public void SetAllowedTypes(ClipboardTypes types)
    {
        AllowedTypes = types & ClipboardTypes.All;
        ConnectionsChanged();
    }

    public void ClearRecords()
    {
        _historyGeneration++;
        ReleaseHistory();
        Changed?.Invoke();
    }

    private void ReleaseHistory()
    {
        foreach (var record in _records) record.Release();
        _records.Clear();
    }

    public void ConnectionsChanged()
    {
        if (_disposed) return;
        foreach (var channel in _remote.Keys.Where(channel => !Current(channel)).ToArray()) _remote.Remove(channel);
        _offers.RemoveAll(offer => !CanSync(offer.Channel, ClipboardTypes.Files));
        foreach (var offer in _localOffers.Values)
            offer.Recipients.RemoveWhere(channel => !CanSync(channel, ClipboardTypes.Files));
        CheckTransfers();
        BroadcastStatus();
        Changed?.Invoke();
    }

    public void NotifySystemChange()
    {
        _clipboardChanged = true;
        _nextRead = 0;
        Dispatcher.UIThread.Post(Poll, DispatcherPriority.Background);
    }

    private bool Current(PeerChannel channel) => channel.IsOpen && _connections.GetChannel(channel.PeerId, ConnectionKind.Bulk) == channel;

    private bool CanSync(PeerChannel channel) => CanSync(channel, ClipboardTypes.All);

    private bool CanSync(PeerChannel channel, ClipboardTypes types) => Current(channel)
        && _connections.GetPeer(channel.PeerId) is { } peer
        && (_remote.GetValueOrDefault(channel) & TypesFor(peer) & types) != 0;

    private ClipboardTypes TypesFor(TrustedPeer peer) => !_disposed && Enabled && peer.AllowClipboard
        ? AllowedTypes & (peer.AllowFiles ? ClipboardTypes.All : ClipboardTypes.Text | ClipboardTypes.Image)
        : 0;

    private static ClipboardTypes TypeOf(ClipboardUpdate content) => content.ContentType switch
    {
        ClipboardContentType.ClipboardContentText => ClipboardTypes.Text,
        ClipboardContentType.ClipboardContentImage => ClipboardTypes.Image,
        ClipboardContentType.ClipboardContentFileList => ClipboardTypes.Files,
        _ => 0
    };

    private void BroadcastStatus()
    {
        _nextStatus = Environment.TickCount64 + 2500;
        foreach (var id in _connections.OnlinePeers)
            if (_connections.GetChannel(id, ConnectionKind.Bulk) is { } channel
                && _connections.GetPeer(id) is { } peer)
            {
                var types = TypesFor(peer);
                channel.Send(new Envelope
                {
                    NodeStatusUpdate = new NodeStatusUpdate
                    {
                        DeviceId = _localId, ClipboardEnabled = types != 0,
                        TransferEnabled = (types & ClipboardTypes.Files) != 0, ClipboardTypeMask = (uint)types
                    }
                });
            }
    }

    private async void Poll()
    {
        if (_disposed) return;
        long now = Environment.TickCount64;
        if (now >= _nextStatus) BroadcastStatus();
        if (_offers.RemoveAll(offer => offer.Expires <= now) > 0) Changed?.Invoke();
        if (_localOffers.Count != 0)
            foreach (var (id, offer) in _localOffers.ToArray())
                if (offer.Expires <= now || offer.Recipients.Count == 0) _localOffers.Remove(id);
        foreach (var pending in _acknowledgements.Where(item => item.Value <= now || !Current(item.Key.Channel)).ToArray())
        {
            _acknowledgements.Remove(pending.Key);
            SetClipboardError("对方未确认同步，请检查连接后重新复制。");
        }
        CheckTransfers();
        if (!Enabled || now < _nextRead || !_clipboardAccess.Wait(0)) return;
        try
        {
            int generation = _generation;
            int historyGeneration = _historyGeneration;
            long? revision = _clipboard.ReadRevision();
            bool notified = _clipboardChanged;
            if (!_baseline && !notified && revision.HasValue && revision == _lastRevision && (!OperatingSystem.IsWindows() || now < _nextProbe)) return;
            _clipboardChanged = false;
            var (update, hash, files) = await ReadAsync();
            if (!Enabled || _disposed || generation != _generation) return;
            var currentRevision = _clipboard.ReadRevision();
            if (revision != currentRevision)
            {
                // Materializing a delayed Windows format can itself advance the sequence. Re-read once it has settled.
                _clipboardChanged = true;
                return;
            }
            bool changed = hash != _lastHash;
            bool revisionChanged = revision.HasValue && _lastRevision != revision;
            _nextProbe = now + 1000;
            bool seedOnly = _baseline && !notified && (!revisionChanged || !_lastRevision.HasValue);
            _baseline = false;
            _lastRevision = revision;
            _lastHash = hash;
            if (seedOnly || update is null || !changed && !revisionChanged) return;
            update.SyncId = NewId();
            update.OriginDeviceId = _localId;
            update.PayloadVersion = 1;
            update.CreatedAtUnixMs = Now();
            var recipients = _remote.Keys.Where(channel => CanSync(channel, TypeOf(update))).ToArray();
            var offer = recipients.Length > 0 && files is not null && update.FileList is { } fileList
                ? new LocalOffer(files, fileList.TotalSizeBytes, now + OfferLifetimeMs, []) : null;
            foreach (var channel in recipients)
            {
                if (!channel.Send(new Envelope { ClipboardUpdate = update })) continue;
                offer?.Recipients.Add(channel);
                _acknowledgements[(channel, update.SyncId)] = now + 25_000;
            }
            if (offer is { Recipients.Count: > 0 } && update.FileList is { } list)
            {
                if (_localOffers.Count == HistoryLimit)
                    _localOffers.Remove(_localOffers.MinBy(item => item.Value.Expires).Key);
                _localOffers.Add(list.OfferId, offer);
            }
            if (historyGeneration == _historyGeneration)
                Record(new(DateTimeOffset.Now, null, update, files?.Select(file => file.Path).ToArray()));
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            _clipboardChanged = true;
            _nextRead = now + 250;
            SetClipboardError("系统剪贴板暂时无法读取，正在重试。");
        }
        finally
        {
            if (_disposed) ReleaseClipboardImages();
            _clipboardAccess.Release();
        }
    }

    private async Task<(ClipboardUpdate? Update, ByteString? Hash, LocalFile[]? Files)> ReadAsync()
    {
        var data = await _clipboard.ReadAsync();
        var paths = data.Paths;
        if (paths.Length > 0)
        {
            if (paths.Length > ItemLimit) return (null, null, null);
            var files = new List<LocalFile>();
            foreach (var path in paths)
            {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || !ValidName(info.Name)) continue;
                files.Add(new(path, info.Name, info.Length, info.LastWriteTimeUtc));
            }
            if (files.Count == 0) return (null, null, null);
            var offer = new FileListOffer
            {
                OfferId = NewId(), ExpiresAtUnixMs = Now() + OfferLifetimeMs, TotalCount = (uint)files.Count
            };
            for (int i = 0; i < files.Count; i++)
            {
                offer.Entries.Add(new FileListOfferEntry { EntryIndex = (uint)i, Name = files[i].Name, SizeBytes = (ulong)files[i].Length });
                offer.TotalSizeBytes = checked(offer.TotalSizeBytes + (ulong)files[i].Length);
            }
            if (offer.TotalSizeBytes > long.MaxValue || offer.CalculateSize() > FileListLimit) return (null, null, null);
            var hash = Hash(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(file => $"{file.Path}\0{file.Length}\0{file.Modified.Ticks}"))));
            return (new ClipboardUpdate
            {
                ContentType = ClipboardContentType.ClipboardContentFileList, FileList = offer,
                ContentSize = (ulong)offer.CalculateSize(), ContentHash = Hash(offer.ToByteArray())
            }, hash, [.. files]);
        }
        var text = data.Text;
        if (!string.IsNullOrEmpty(text))
        {
            int length = Encoding.UTF8.GetByteCount(text);
            if (length > TextLimit) return (null, null, null);
            var hash = Hash(Encoding.UTF8.GetBytes(text));
            return (new ClipboardUpdate
            {
                ContentType = ClipboardContentType.ClipboardContentText, Text = new TextContent { Utf8Text = text },
                ContentSize = (ulong)length, ContentHash = hash
            }, hash, null);
        }
        if (data.ImageSequence is { Image: { } first } sequence)
        {
            sequence.ContentSize = (ulong)first.PngData.Length;
            sequence.ContentHash = Hash(first.PngData.Span);
            return (sequence, ImageHash(sequence), null);
        }
        var images = data.Images ?? [];
        if (images.Length == 0) return (null, null, null);
        try
        {
            if (images.Length > ImageCountLimit) return (null, null, null);
            var update = new ClipboardUpdate { ContentType = ClipboardContentType.ClipboardContentImage };
            long bytes = 0, pixels = 0;
            foreach (var bitmap in images)
            {
                var size = bitmap.PixelSize;
                pixels += (long)size.Width * size.Height;
                if (!ValidImageSize((uint)size.Width, (uint)size.Height) || pixels > PixelLimit)
                    return (null, null, null);
                using var png = new MemoryStream();
                bitmap.Save(png);
                bytes += png.Length;
                if (bytes > ImageLimit) return (null, null, null);
                var image = new ImageContent
                {
                    PngData = ByteString.CopyFrom(png.GetBuffer(), 0, (int)png.Length),
                    Width = (uint)size.Width, Height = (uint)size.Height, MimeType = "image/png"
                };
                if (update.Image is null) update.Image = image;
                else update.AdditionalImages.Add(image);
            }
            update.ContentSize = (ulong)update.Image.PngData.Length;
            update.ContentHash = Hash(update.Image.PngData.Span);
            return (update, ImageHash(update), null);
        }
        finally
        {
            foreach (var bitmap in images)
                if (!_clipboardImages.Contains(bitmap)) bitmap.Dispose();
        }
    }

    public async Task ReceiveAsync(PeerChannel channel, Envelope message, CancellationToken token)
    {
        if (_disposed) return;
        if (message.NodeStatusUpdate is { } status && status.DeviceId.Equals(ProtocolIds.Encode(channel.PeerId)))
        {
            var next = status.ClipboardEnabled
                ? status.HasClipboardTypeMask ? (ClipboardTypes)status.ClipboardTypeMask & ClipboardTypes.All
                    : ClipboardTypes.All
                : 0;
            if (!status.TransferEnabled) next &= ~ClipboardTypes.Files;
            if (!_remote.TryGetValue(channel, out var old) || old != next)
            {
                _remote[channel] = next;
                _offers.RemoveAll(offer => !CanSync(offer.Channel, ClipboardTypes.Files));
                CheckTransfers();
                Changed?.Invoke();
            }
            return;
        }
        if (message.ClipboardUpdate is { } update && update.OriginDeviceId.Equals(ProtocolIds.Encode(channel.PeerId))
            && update.SyncId.Length == 16)
        {
            int historyGeneration = _historyGeneration;
            var result = _records.Any(record => record.Peer == channel.PeerId && record.Content?.SyncId == update.SyncId)
                ? ClipboardApplyResult.ClipboardApplyDuplicate
                : await ApplyAsync(channel, update, token);
            channel.Send(new Envelope
            {
                ClipboardAck = new ClipboardAck { SyncId = update.SyncId, ReceiverDeviceId = _localId, Applied = result }
            });
            if (!_disposed && historyGeneration == _historyGeneration && result == ClipboardApplyResult.ClipboardApplyApplied)
                Record(new(DateTimeOffset.Now, channel.PeerId, update, null));
            return;
        }
        if (message.ClipboardAck is { } ack && ack.ReceiverDeviceId.Equals(ProtocolIds.Encode(channel.PeerId))
            && _acknowledgements.Remove((channel, ack.SyncId)))
        {
            if (ack.Applied is not (ClipboardApplyResult.ClipboardApplyApplied or ClipboardApplyResult.ClipboardApplyDuplicate))
                SetClipboardError("对方未能写入剪贴板，请检查双方同步状态并重试。");
            return;
        }
        if (CanSync(channel, ClipboardTypes.Files)) await ReceiveTransferAsync(channel, message, token);
    }

    private async Task<ClipboardApplyResult> ApplyAsync(PeerChannel channel, ClipboardUpdate update, CancellationToken token)
    {
        const ClipboardApplyResult rejected = ClipboardApplyResult.ClipboardApplyRejected;
        const ClipboardApplyResult applied = ClipboardApplyResult.ClipboardApplyApplied;
        if (!CanSync(channel, TypeOf(update)) || update.PayloadVersion != 1 || update.ContentHash.Length != 32
            || update.Image is null && update.AdditionalImages.Count != 0)
            return rejected;
        if (update.FileList is { } list && update.ContentType == ClipboardContentType.ClipboardContentFileList)
        {
            if (!ValidList(list) || !ValidContent(update, list.ToByteArray())) return rejected;
            if (_offers.Any(offer => offer.Channel == channel && offer.List.OfferId.Equals(list.OfferId)))
                return ClipboardApplyResult.ClipboardApplyDuplicate;
            if (_offers.Count == HistoryLimit) _offers.RemoveAt(0);
            _offers.Add(new(channel, list, Environment.TickCount64 + OfferLifetimeMs));
            return applied;
        }
        await _clipboardAccess.WaitAsync(token);
        try
        {
            if (!CanSync(channel, TypeOf(update)) || token.IsCancellationRequested) return rejected;
            if (update.Text is { } text && update.ContentType == ClipboardContentType.ClipboardContentText)
            {
                if (text.Utf8Text.Length > TextLimit || Encoding.UTF8.GetByteCount(text.Utf8Text) > TextLimit
                    || !ValidContent(update, Encoding.UTF8.GetBytes(text.Utf8Text))) return rejected;
                await WriteAsync(update, null);
            }
            else if (update.Image is { } image && update.ContentType == ClipboardContentType.ClipboardContentImage)
            {
                if (!ValidImages(update) || !ValidContent(update, image.PngData.Span)) return rejected;
                await WriteAsync(update, null);
            }
            else return rejected;
            return applied;
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            SetClipboardError("收到内容，但系统剪贴板写入失败。");
            return rejected;
        }
        finally { _clipboardAccess.Release(); }
    }

    internal static IEnumerable<ImageContent> Images(ClipboardUpdate content)
    {
        if (content.Image is { } first) yield return first;
        foreach (var image in content.AdditionalImages) yield return image;
    }

    internal static bool ValidImages(ClipboardUpdate content)
    {
        if (content.Image is null || content.AdditionalImages.Count >= ImageCountLimit) return false;
        long bytes = 0, pixels = 0;
        foreach (var image in Images(content))
        {
            if (!ValidImage(image)) return false;
            bytes += image.PngData.Length;
            pixels += (long)image.Width * image.Height;
            if (bytes > ImageLimit || pixels > PixelLimit) return false;
        }
        return true;
    }

    private static ByteString ImageHash(ClipboardUpdate content)
    {
        if (content.AdditionalImages.Count == 0) return content.ContentHash;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var image in Images(content)) hash.AppendData(Hash(image.PngData.Span).Span);
        return ByteString.CopyFrom(hash.GetHashAndReset());
    }

    private static bool ValidImage(ImageContent image)
    {
        var bytes = image.PngData.Span;
        return bytes.Length is >= 33 and <= ImageLimit && bytes[..8].SequenceEqual(PngSignature)
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) == 13 && bytes[12..16].SequenceEqual("IHDR"u8)
            && ValidImageSize(image.Width, image.Height)
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) == image.Width
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) == image.Height;
    }

    private static bool ValidImageSize(uint width, uint height) => width is > 0 and <= 8192 && height is > 0 and <= 8192
        && (ulong)width * height <= PixelLimit;

    private static bool ValidList(FileListOffer list)
    {
        if (list.OfferId.Length != 16 || list.Entries.Count is < 1 or > ItemLimit || list.TotalCount != list.Entries.Count
            || list.CalculateSize() > FileListLimit) return false;
        ulong total = 0;
        for (int i = 0; i < list.Entries.Count; i++)
        {
            var entry = list.Entries[i];
            if (entry.EntryIndex != i || entry.IsDir || !ValidName(entry.Name) || entry.SizeBytes > long.MaxValue - total) return false;
            total += entry.SizeBytes;
        }
        return list.TotalSizeBytes == total;
    }

    private static bool ValidContent(ClipboardUpdate update, ReadOnlySpan<byte> bytes) =>
        update.ContentSize == (ulong)bytes.Length && Hash(bytes).Equals(update.ContentHash);

    private static bool ValidName(string name)
    {
        if (name.Length is < 1 or > 200 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')
            || name.Any(c => c < 32 || "/\\:<>|\"?*".Contains(c))) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "NUL" or "PRN" or "AUX")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(stem[3]));
    }

    private void Record(ClipRecord record)
    {
        LastError = null;
        _records.Insert(0, record);
        if (_records.Count > HistoryLimit)
        {
            var oldest = _records[^1];
            _records.RemoveAt(_records.Count - 1);
            if (oldest.Content?.FileList is { } list)
            {
                if (oldest.Peer is { } peer)
                    _offers.RemoveAll(offer => offer.Channel.PeerId == peer && offer.List.OfferId == list.OfferId);
                else
                    _localOffers.Remove(list.OfferId);
            }
            oldest.Release();
        }
        Changed?.Invoke();
    }

    public async Task<bool> CopyToLocalAsync(ClipRecord record)
    {
        await _clipboardAccess.WaitAsync();
        try
        {
            if (_disposed || record.Content is not { } content || !_records.Contains(record)) return false;
            var localPaths = record.Paths;
            if (content.FileList is not null && (localPaths is not { Length: > 0 } paths
                || paths.Any(path => !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)))
            {
                SetClipboardError("文件尚未接收，或已移动或删除。");
                return false;
            }
            await WriteAsync(content, localPaths);
            if (!_disposed && _records.Remove(record))
            {
                record.Time = DateTimeOffset.Now;
                LastError = null;
                _records.Insert(0, record);
                Changed?.Invoke();
            }
            return true;
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            SetClipboardError("无法复制到本机剪贴板，请稍后重试。");
            return false;
        }
        finally { _clipboardAccess.Release(); }
    }

    private async Task WriteAsync(ClipboardUpdate content, string[]? paths)
    {
        if (paths is not null) await _clipboard.SetFilesAsync(paths);
        else if (content.Text is { } text) await _clipboard.SetTextAsync(text.Utf8Text);
        else
        {
            var bitmaps = new List<Bitmap>();
            try
            {
                foreach (var image in Images(content))
                {
                    using var stream = new MemoryStream(image.PngData.ToByteArray(), writable: false);
                    bitmaps.Add(new Bitmap(stream));
                }
                await _clipboard.SetImagesAsync([.. bitmaps], content);
            }
            catch
            {
                foreach (var bitmap in bitmaps) bitmap.Dispose();
                throw;
            }
            ReleaseClipboardImages();
            _clipboardImages = [.. bitmaps];
        }
        if (content.Image is null) ReleaseClipboardImages();

        // Clipboard implementations can change the image encoding on write.
        _lastRevision = _clipboard.ReadRevision();
        _baseline = false;
        _clipboardChanged = false;
        _nextProbe = Environment.TickCount64 + 1000;
        try
        {
            long? revision = _lastRevision;
            _lastHash = (await ReadAsync()).Hash;
            if (revision == _lastRevision && !_clipboardChanged) _lastRevision = _clipboard.ReadRevision();
        }
        catch (Exception error) when (ClipboardFailure(error))
        {
            _lastHash = content.Image is null ? content.ContentHash : ImageHash(content);
        }
        if (_disposed) ReleaseClipboardImages();
    }

    private void ReleaseClipboardImages()
    {
        foreach (var bitmap in _clipboardImages) bitmap.Dispose();
        _clipboardImages = [];
    }

    private void SetClipboardError(string text)
    {
        if (LastError == text) return;
        LastError = text;
        Changed?.Invoke();
    }

    internal static bool ClipboardFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ExternalException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException;
    private static ByteString Hash(ReadOnlySpan<byte> bytes) => ByteString.CopyFrom(SHA256.HashData(bytes));
    private static ByteString NewId() => ProtocolIds.Encode(Guid.NewGuid());
    private static ulong Now() => (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        PreserveTransfersOnExit();
        _localOffers.Clear();
        ReleaseHistory();
        _offers.Clear();
        _acknowledgements.Clear();
        if (_clipboardAccess.CurrentCount > 0) ReleaseClipboardImages();
    }
}
