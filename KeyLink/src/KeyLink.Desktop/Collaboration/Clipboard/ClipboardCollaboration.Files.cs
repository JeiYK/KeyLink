using System.Globalization;
using System.Security.Cryptography;
using Google.Protobuf;
using KeyLink.Network;
using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Clipboard;

internal sealed partial class ClipboardCollaboration
{
    private const int ChunkSize = 128 * 1024;
    private ReceiveJob? _receiving;
    private SendJob? _sending;
    private readonly Dictionary<(Guid Peer, ByteString Id), (TransferTaskStatus Status, bool TempCleaned)> _terminalTransfers = [];
    private readonly Queue<(Guid Peer, ByteString Id)> _terminalOrder = [];
    private bool _cleaningReceive;
    public string? TransferStatus { get; private set; }
    public bool ReceivingFiles => _receiving is not null || _cleaningReceive;
    public bool SendingFiles => _sendCheckpoint is not null || _sending is { Stop.IsCancellationRequested: false };
    public int CompletedTransfers { get; private set; }
    public bool CanCancelSend => _sending is { Stop.IsCancellationRequested: false } job
        ? Volatile.Read(ref job.Phase) == 0 : _sendCheckpoint is not null;

    internal readonly record struct FileProgress(Guid Peer, string? File, int FileNumber, int FileCount,
        ulong Bytes, ulong TotalBytes, long Started, bool Finalizing, bool Paused = false, ulong StartingBytes = 0);

    private sealed record SendPosition(int Index, ulong Bytes, long Started, bool Finalizing, ulong StartingBytes = 0);

    private sealed class SendJob(PeerChannel channel, ByteString id, LocalOffer offer, CancellationTokenSource stop)
    {
        public readonly PeerChannel Channel = channel;
        public readonly ByteString Id = id;
        public readonly LocalOffer Offer = offer;
        public readonly CancellationTokenSource Stop = stop;
        public volatile SendPosition Position = new(0, 0, 0, false);
        public int Phase;
        public bool Terminal;
    }

    public FileProgress? SendProgress
    {
        get
        {
            if (_sending is not { Stop.IsCancellationRequested: false } job)
                return _sendCheckpoint is { } saved ? new(saved.Peer, saved.Files[0].Name, 1, saved.Files.Length,
                    0, saved.Manifest.TotalBytes, 0, false, Paused: true) : null;
            var position = job.Position;
            return new(job.Channel.PeerId, job.Offer.Files[position.Index].Name, position.Index + 1, job.Offer.Files.Length,
                position.Bytes, job.Offer.TotalBytes, position.Started, position.Finalizing, StartingBytes: position.StartingBytes);
        }
    }

    public FileProgress? ReceiveProgress
    {
        get
        {
            if (_receiving is not { } job) return null;
            var list = job.List;
            int index = Math.Min(job.Index, list.Entries.Count - 1);
            return new(job.Peer, list.Entries[index].Name, index + 1, list.Entries.Count,
                job.Bytes, list.TotalSizeBytes, job.Started, job.Index == list.Entries.Count, job.Paused, job.StartingBytes);
        }
    }

    private sealed class ReceiveJob(Guid peer, string fingerprint, FileListOffer list, ByteString id, string directory)
    {
        public readonly Guid Peer = peer;
        public readonly string Fingerprint = fingerprint;
        public readonly FileListOffer List = list;
        public readonly ByteString Id = id;
        public readonly string Directory = directory;
        public readonly List<string> StagedFiles = [];
        public PeerChannel? Channel;
        public TransferOffer? Manifest;
        public string? Stage;
        public string? Destination;
        public FileStream? Stream;
        public IncrementalHash? Sha;
        public int Index;
        public ulong Offset;
        public ulong Bytes;
        public uint Chunk;
        public long Started;
        public ulong StartingBytes;
        public Task? PendingWrite;
        public long Deadline = Environment.TickCount64 + 45_000;
        public bool Paused;
        public long NextRequest;
        public ulong SavedBytes;
        public ByteString PrefixHash = ByteString.Empty;
        public bool NeedsRestore;
        public bool Restoring;
    }

    public void RequestFiles(RemoteOffer offer, string folder)
    {
        if (ReceivingFiles || !_offers.Contains(offer) || offer.Expires <= Environment.TickCount64
            || _connections.GetPeer(offer.Channel.PeerId) is not { } peer
            || !CanSync(offer.Channel, ClipboardTypes.Files) || !Directory.Exists(folder)) return;
        var directory = Path.GetFullPath(folder);
        var id = NewId();
        if (!offer.Channel.Send(new Envelope
        {
            TransferOffer = new TransferOffer
            {
                TransferId = id, SourceOfferId = offer.List.OfferId, SenderDeviceId = ProtocolIds.Encode(offer.Channel.PeerId),
                ReceiverDeviceId = _localId, RequestOnly = true, ManifestVersion = 1, ResumeSupported = true
            }
        }))
        {
            SetTransferStatus("文件请求未发出，请稍后重试。");
            return;
        }
        _receiving = new ReceiveJob(peer.Id, peer.Fingerprint, offer.List, id, directory) { Channel = offer.Channel };
        SetTransferStatus("正在等待对方准备文件…");
    }

    private async Task ReceiveTransferAsync(PeerChannel channel, Envelope message, CancellationToken token)
    {
        if (message.TransferResumeQuery is { } query)
        {
            RespondToResumeQuery(channel, query);
            return;
        }
        if (message.TransferResumeState is { } state)
        {
            ResumeSending(channel, state, token);
            return;
        }
        if (message.TransferCancel is { } cancel)
        {
            await ReceiveCancellationAsync(channel, cancel);
            return;
        }
        if (message.TransferOffer is { RequestOnly: true } request)
        {
            StartSending(channel, request, token);
            return;
        }
        if (message.TransferResult is { Status: TransferTaskStatus.TransferStatusCompleted } receipt
            && _sending is null && _sendCheckpoint is { } saved && saved.Peer == channel.PeerId
            && receipt.TransferId == saved.Manifest.TransferId && receipt.ReportedByDeviceId == ProtocolIds.Encode(channel.PeerId)
            && receipt.CompletedFiles == saved.Manifest.FileCount && receipt.TotalBytes == saved.Manifest.TotalBytes
            && receipt.TransferredBytes == saved.Manifest.TotalBytes)
        {
            ClearSendCheckpoint();
            CompletedTransfers++;
            SetTransferStatus("对方已收到并校验文件。");
            return;
        }
        if (message.TransferResult is { } result && _sending is { Stop.IsCancellationRequested: false } sending && sending.Channel == channel
            && sending.Id.Equals(result.TransferId) && result.ReportedByDeviceId.Equals(ProtocolIds.Encode(channel.PeerId)))
        {
            if (result.Status == TransferTaskStatus.TransferStatusCompleted && Volatile.Read(ref sending.Phase) == 1
                && result.CompletedFiles == (uint)sending.Offer.Files.Length)
            {
                RememberTerminal(channel.PeerId, sending.Id, TransferTaskStatus.TransferStatusCompleted, tempCleaned: true);
                sending.Terminal = true;
                ClearSendCheckpoint();
                CompletedTransfers++;
                sending.Stop.Cancel();
                SetTransferStatus("对方已收到并校验文件。");
            }
            else if (result.Status == TransferTaskStatus.TransferStatusCancelled)
            {
                StopSending(sending, "对方已取消文件接收。", TransferTaskStatus.TransferStatusCancelled);
            }
            else if (result.Status == TransferTaskStatus.TransferStatusFailed)
            {
                StopSending(sending, "对方未能完成文件接收。", TransferTaskStatus.TransferStatusFailed);
            }
            return;
        }
        if (_receiving is not { } job || job.Channel != channel) return;
        try
        {
            if (message.TransferOffer is { } manifest && manifest.TransferId.Equals(job.Id))
            {
                if (job.Paused && job.Manifest is { } previous && previous.Equals(manifest))
                {
                    job.Paused = false;
                    job.Started = Environment.TickCount64;
                    job.StartingBytes = job.Bytes;
                    job.Deadline = Environment.TickCount64 + 20_000;
                    SetTransferStatus("从断点继续接收文件…");
                }
                else await BeginReceiveAsync(job, manifest);
            }
            else if (message.TransferChunk is { } chunk && chunk.TransferId.Equals(job.Id))
            {
                if (!job.Paused) await WriteChunkAsync(job, chunk);
            }
            else if (message.TransferComplete is { } complete && complete.TransferId.Equals(job.Id))
                await CompleteReceiveAsync(job, complete);
            else if (message.TransferReject is { } reject && reject.TransferId.Equals(job.Id))
                FailReceive(job, "对方无法提供此文件清单，请重新复制后重试。", reply: false);
        }
        catch (Exception error) when (ClipboardFailure(error) || error is CryptographicException or OperationCanceledException)
        {
            FailReceive(job, "文件接收或校验失败，请重新复制文件后重试。");
        }
    }

    private void StartSending(PeerChannel channel, TransferOffer request, CancellationToken token)
    {
        if (request.TransferId.Length != 16 || _terminalTransfers.ContainsKey((channel.PeerId, request.TransferId))
            || !request.SenderDeviceId.Equals(_localId)
            || !request.ReceiverDeviceId.Equals(ProtocolIds.Encode(channel.PeerId))) return;
        if (SendingFiles || !_localOffers.TryGetValue(request.SourceOfferId, out var offer)
            || offer.Expires <= Environment.TickCount64 || !offer.Recipients.Contains(channel))
        {
            Reject(channel, request.TransferId);
            return;
        }
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _sending = new SendJob(channel, request.TransferId, offer, stop);
        SetTransferStatus("正在准备发送文件…");
        _ = SendFilesAsync(_sending, request.SourceOfferId, request.ResumeSupported);
    }

    private async Task SendFilesAsync(SendJob job, ByteString offerId, bool resumable,
        TransferOffer? saved = null, int firstFile = 0, ulong firstOffset = 0, ByteString? prefixHash = null)
    {
        bool complete = false;
        var channel = job.Channel;
        var offer = job.Offer;
        var stop = job.Stop;
        try
        {
            var token = stop.Token;
            var manifest = saved ?? await Task.Run(async () =>
            {
                var manifest = new TransferOffer
                {
                    TransferId = job.Id, SourceOfferId = offerId, ManifestVersion = 1,
                    SenderDeviceId = _localId, ReceiverDeviceId = ProtocolIds.Encode(channel.PeerId),
                    FileCount = (uint)offer.Files.Length, CreatedAtUnixMs = Now(), ResumeSupported = resumable
                };
                for (int i = 0; i < offer.Files.Length; i++)
                {
                    var file = offer.Files[i];
                    job.Position = new(i, 0, 0, false);
                    await using var source = OpenOfferedFile(file);
                    manifest.Entries.Add(new TransferFileEntry
                    {
                        FileId = NewId(), RelativePath = file.Name, SizeBytes = (ulong)file.Length,
                        Sha256 = ByteString.CopyFrom(await SHA256.HashDataAsync(source, token).ConfigureAwait(false))
                    });
                    manifest.TotalBytes += (ulong)file.Length;
                }
                manifest.ManifestHash = ManifestHash(manifest);
                return manifest;
            }, token);
            token.ThrowIfCancellationRequested();
            if (resumable && saved is null && _connections.GetPeer(channel.PeerId) is { } peer)
                SaveSendCheckpoint(new(peer.Id, peer.Fingerprint, offer.Files, manifest));
            await Task.Run(async () =>
            {
                var buffer = new byte[ChunkSize];
                if (saved is not null)
                {
                    for (int i = 0; i < offer.Files.Length; i++)
                    {
                        await using var source = OpenOfferedFile(offer.Files[i]);
                        await ValidateSourceAsync(source, manifest.Entries[i], i == firstFile ? firstOffset : 0,
                            prefixHash, buffer, token).ConfigureAwait(false);
                    }
                }
                await channel.QueueAsync(new Envelope { TransferOffer = manifest }, token).ConfigureAwait(false);
                long started = Environment.TickCount64;
                ulong bytes = manifest.Entries.Take(firstFile).Aggregate(firstOffset, (total, file) => total + file.SizeBytes);
                ulong startingBytes = bytes;
                job.Position = new(Math.Min(firstFile, offer.Files.Length - 1), bytes, started, false, startingBytes);
                for (int i = firstFile; i < offer.Files.Length; i++)
                {
                    var entry = manifest.Entries[i];
                    await using var source = OpenOfferedFile(offer.Files[i]);
                    ulong offset = i == firstFile ? firstOffset : 0;
                    source.Position = (long)offset;
                    uint index = checked((uint)(offset / ChunkSize));
                    do
                    {
                        int length = (int)Math.Min((ulong)buffer.Length, entry.SizeBytes - offset);
                        await source.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                        bool final = offset + (ulong)length == entry.SizeBytes;
                        var data = ByteString.CopyFrom(buffer, 0, length);
                        await channel.QueueAsync(new Envelope
                        {
                            TransferChunk = new TransferChunk
                            {
                                TransferId = job.Id, FileId = entry.FileId, Offset = offset, ChunkIndex = index++,
                                ChunkSize = (uint)length, ChunkHash = Hash(data.Span), Data = data, IsFinalChunk = final
                            }
                        }, token).ConfigureAwait(false);
                        offset += (ulong)length;
                        bytes += (ulong)length;
                        job.Position = new(i, bytes, started, false, startingBytes);
                    } while (offset < entry.SizeBytes);
                }
                if (Interlocked.CompareExchange(ref job.Phase, 1, 0) != 0) return;
                job.Position = job.Position with { Finalizing = true };
                await channel.QueueAsync(new Envelope
                {
                    TransferComplete = new TransferComplete
                    {
                        TransferId = job.Id, SenderDeviceId = _localId, TotalFiles = manifest.FileCount,
                        TotalBytes = manifest.TotalBytes, ManifestHash = manifest.ManifestHash
                    }
                }, token).ConfigureAwait(false);
            }, token);
            complete = true;
            // Keep the job registered for the receiver's verified completion response.
            await Task.Delay(TimeSpan.FromSeconds(45), token);
        }
        catch (Exception error) when (ClipboardFailure(error) || error is CryptographicException or OperationCanceledException)
        {
            if (!job.Terminal && _sendCheckpoint?.Manifest.TransferId == job.Id
                && (stop.IsCancellationRequested || !channel.IsOpen) && TransferAllowed(channel.PeerId, _sendCheckpoint.Fingerprint))
            {
                if (!_disposed) SetTransferStatus("文件发送已中断，等待连接恢复…");
            }
            else if (!stop.IsCancellationRequested)
            {
                Reject(channel, job.Id);
                StopSending(job, "发送失败，请确认源文件仍可读取。", TransferTaskStatus.TransferStatusFailed);
            }
        }
        finally
        {
            if (complete && !stop.IsCancellationRequested)
            {
                if (_sendCheckpoint?.Manifest.TransferId == job.Id)
                {
                    if (!_disposed) SetTransferStatus("等待对方确认文件接收结果…");
                }
                else StopSending(job, "等待对方校验结果超时。", TransferTaskStatus.TransferStatusFailed);
            }
            stop.Dispose();
            if (_sending == job)
            {
                _sending = null;
                if (!_disposed) Changed?.Invoke();
            }
        }
    }

    private static FileStream OpenOfferedFile(LocalFile file)
    {
        var info = new FileInfo(file.Path);
        if (!info.Exists || info.Length != file.Length || info.LastWriteTimeUtc != file.Modified
            || (info.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("The copied file changed.");
        return new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private void Reject(PeerChannel channel, ByteString id) =>
        channel.Send(new Envelope { TransferReject = new TransferReject
        {
            TransferId = id, ResponderDeviceId = _localId
        } });

    private static ByteString ManifestHash(TransferOffer manifest)
    {
        var clone = manifest.Clone();
        clone.ManifestHash = ByteString.Empty;
        return Hash(clone.ToByteArray());
    }

    private async Task BeginReceiveAsync(ReceiveJob job, TransferOffer manifest)
    {
        var list = job.List;
        if (job.Manifest is not null || manifest.ManifestVersion != 1 || !manifest.SourceOfferId.Equals(list.OfferId)
            || !manifest.SenderDeviceId.Equals(ProtocolIds.Encode(job.Peer))
            || !manifest.ReceiverDeviceId.Equals(_localId) || manifest.Entries.Count != list.Entries.Count
            || manifest.TotalBytes != list.TotalSizeBytes || manifest.FileCount != list.TotalCount || manifest.DirCount != 0
            || !manifest.ManifestHash.Equals(ManifestHash(manifest))) throw new InvalidDataException("Invalid file manifest.");
        var ids = new HashSet<ByteString>();
        for (int i = 0; i < list.Entries.Count; i++)
        {
            var file = manifest.Entries[i];
            if (file.IsDir || file.FileId.Length != 16 || !ids.Add(file.FileId) || file.Sha256.Length != 32
                || file.RelativePath != list.Entries[i].Name || file.SizeBytes != list.Entries[i].SizeBytes)
                throw new InvalidDataException("File manifest does not match the clipboard offer.");
        }
        var stage = Path.Combine(job.Directory, $".keylink-{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(stage);
        job.Stage = stage;
        job.Manifest = manifest;
        job.Started = Environment.TickCount64;
        job.Deadline = Environment.TickCount64 + 20_000;
        await SaveReceiveCheckpointAsync(job);
        if (_receiving == job) SetTransferStatus("正在接收文件…");
    }

    private async Task WriteChunkAsync(ReceiveJob job, TransferChunk chunk)
    {
        if (job.Manifest is not { } manifest || job.Stage is null || job.Index >= manifest.Entries.Count)
            throw new InvalidDataException("Unexpected file data.");
        var file = manifest.Entries[job.Index];
        if (!file.FileId.Equals(chunk.FileId) || chunk.Offset != job.Offset || chunk.ChunkIndex != job.Chunk
            || chunk.ChunkSize != chunk.Data.Length || chunk.ChunkSize > ChunkSize
            || manifest.ResumeSupported && !chunk.IsFinalChunk && chunk.ChunkSize != ChunkSize
            || job.Offset + chunk.ChunkSize > file.SizeBytes || !chunk.ChunkHash.Equals(Hash(chunk.Data.Span))
            || chunk.IsFinalChunk != (job.Offset + chunk.ChunkSize == file.SizeBytes) || chunk.ChunkSize == 0 && !chunk.IsFinalChunk)
            throw new InvalidDataException("Invalid file chunk.");
        if (job.Stream is null)
        {
            var path = Path.Combine(job.Stage, file.RelativePath);
            if (job.StagedFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(file.RelativePath);
                if (stem.Length > 152) stem = stem[..152];
                string extension = Path.GetExtension(file.RelativePath);
                if (stem.Length + extension.Length > 161) extension = extension[..Math.Min(extension.Length, 161 - stem.Length)];
                do { path = Path.Combine(job.Stage, $"{stem} ({Guid.NewGuid():N}){extension}"); }
                while (job.StagedFiles.Contains(path, StringComparer.OrdinalIgnoreCase));
            }
            job.Stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize, FileOptions.Asynchronous);
            job.StagedFiles.Add(path);
            job.Sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }
        var write = job.Stream.WriteAsync(chunk.Data.Memory).AsTask();
        job.PendingWrite = write;
        try { await write; }
        finally { job.PendingWrite = null; }
        if (_receiving != job) return;
        job.Sha!.AppendData(chunk.Data.Span);
        job.Offset += chunk.ChunkSize;
        job.Bytes += chunk.ChunkSize;
        job.Chunk++;
        job.Deadline = Environment.TickCount64 + 20_000;
        if (!chunk.IsFinalChunk)
        {
            if (manifest.ResumeSupported && job.Bytes - job.SavedBytes >= CheckpointInterval)
                await SaveReceiveCheckpointAsync(job);
            return;
        }
        if (!ByteString.CopyFrom(job.Sha.GetHashAndReset()).Equals(file.Sha256)) throw new InvalidDataException("File hash mismatch.");
        job.Index++;
        job.Offset = 0;
        job.Chunk = 0;
        await SaveReceiveCheckpointAsync(job);
        if (_receiving == job) CloseFile(job);
    }

    private async Task CompleteReceiveAsync(ReceiveJob job, TransferComplete complete)
    {
        if (job.Manifest is not { } manifest || job.Stage is null || job.Index != manifest.Entries.Count
            || !complete.SenderDeviceId.Equals(manifest.SenderDeviceId)
            || complete.TotalFiles != manifest.FileCount || complete.TotalBytes != manifest.TotalBytes
            || !complete.ManifestHash.Equals(manifest.ManifestHash))
            throw new InvalidDataException("Unexpected transfer completion.");
        var destination = job.Destination ??= Path.Combine(job.Directory,
            $"KeyLink-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}");
        RequirePlainDirectory(job.Stage);
        var contents = Directory.EnumerateFileSystemEntries(job.Stage).ToArray();
        if (!contents.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(job.StagedFiles.Select(Path.GetFileName))
            || contents.Any(path => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
            throw new IOException("The temporary directory changed.");
        await SaveReceiveCheckpointAsync(job);
        if (_receiving != job) return;
        if (!TransferAllowed(job.Peer, job.Fingerprint)) throw new InvalidDataException("File transfer permission was withdrawn.");
        Directory.Move(job.Stage, destination);
        var record = _records.Find(item => item.Peer == job.Peer
            && item.Content?.FileList?.OfferId == job.List.OfferId);
        if (record is not null)
            record.Paths = job.StagedFiles.Select(path => Path.Combine(destination, Path.GetFileName(path))).ToArray();
        if (manifest.ResumeSupported) SaveReceipt(job);
        _receiving = null;
        _offers.RemoveAll(offer => offer.Channel.PeerId == job.Peer && offer.List.OfferId == job.List.OfferId);
        RememberTerminal(job.Peer, job.Id, TransferTaskStatus.TransferStatusCompleted, tempCleaned: true);
        CompletedTransfers++;
        ReportResult(job, TransferTaskStatus.TransferStatusCompleted);
        SetTransferStatus($"已接收 {job.Index} 个文件，保存到 {destination}");
    }

    private void FailReceive(ReceiveJob job, string message, bool reply = true)
        => _ = EndReceiveAsync(job, message, TransferTaskStatus.TransferStatusFailed, reply);

    public void CancelReceiving()
    {
        if (_receiving is not { } job) return;
        if (job.Channel is { } channel) _ = SendTransferControlAsync(channel, CancellationMessage(job.Id));
        _ = EndReceiveAsync(job, "已取消接收。", TransferTaskStatus.TransferStatusCancelled, report: true);
    }

    public void CancelSending()
    {
        if (_sending is not { Stop.IsCancellationRequested: false } job)
        {
            if (_sendCheckpoint is not { } saved) return;
            RememberTerminal(saved.Peer, saved.Manifest.TransferId, TransferTaskStatus.TransferStatusCancelled, tempCleaned: true);
            ClearSendCheckpoint();
            SetTransferStatus("已取消发送。");
            return;
        }
        if (Interlocked.CompareExchange(ref job.Phase, 2, 0) != 0) return;
        StopSending(job, "已取消发送。", TransferTaskStatus.TransferStatusCancelled);
        _ = NotifyCancelledSenderAsync(job);
    }

    private async Task NotifyCancelledSenderAsync(SendJob job)
    {
        await SendTransferControlAsync(job.Channel, CancellationMessage(job.Id));
        // Older versions process rejection but do not understand TransferCancel.
        await SendTransferControlAsync(job.Channel, new Envelope { TransferReject = new TransferReject
        {
            TransferId = job.Id, ResponderDeviceId = _localId
        } });
    }

    private Envelope CancellationMessage(ByteString id) => new()
    {
        TransferCancel = new TransferCancel
        {
            TransferId = id, InitiatedByDeviceId = _localId, Reason = TransferCancelReason.TransferCancelUser,
            RequestedAtUnixMs = Now()
        }
    };

    private async Task ReceiveCancellationAsync(PeerChannel channel, TransferCancel cancel)
    {
        if (cancel.TransferId.Length != 16 || !cancel.InitiatedByDeviceId.Equals(ProtocolIds.Encode(channel.PeerId))) return;
        if (_receiving is { } job && job.Peer == channel.PeerId && job.Id.Equals(cancel.TransferId))
            await EndReceiveAsync(job, "对方已取消发送。", TransferTaskStatus.TransferStatusCancelled, report: true);
        else if (_sending is { Stop.IsCancellationRequested: false } sending && sending.Channel.PeerId == channel.PeerId && sending.Id.Equals(cancel.TransferId))
            StopSending(sending, "对方已取消文件接收。", TransferTaskStatus.TransferStatusCancelled);
        else if (_sendCheckpoint is { } saved && saved.Peer == channel.PeerId && saved.Manifest.TransferId == cancel.TransferId)
        {
            ClearSendCheckpoint();
            RememberTerminal(channel.PeerId, cancel.TransferId, TransferTaskStatus.TransferStatusCancelled, tempCleaned: true);
            SetTransferStatus("对方已取消文件接收。");
        }

        if (_terminalTransfers.TryGetValue((channel.PeerId, cancel.TransferId), out var terminal))
            await SendTransferControlAsync(channel, new Envelope { TransferCancelAck = new TransferCancelAck
            {
                TransferId = cancel.TransferId, ResponderDeviceId = _localId,
                Accepted = terminal.Status == TransferTaskStatus.TransferStatusCancelled, TempCleaned = terminal.TempCleaned,
                FinalStatus = terminal.Status, CompletedAtUnixMs = Now()
            } });
    }

    private async Task EndReceiveAsync(ReceiveJob job, string message, TransferTaskStatus status, bool report)
    {
        if (_receiving != job) return;
        _receiving = null;
        _cleaningReceive = true;
        if (job.PendingWrite is { IsCompleted: false } write)
        {
            try { await write; }
            catch (Exception error) when (ClipboardFailure(error) || error is OperationCanceledException) { }
        }
        if (job.Manifest?.ResumeSupported == true) DeleteCheckpoint(ReceiveCheckpointPath);

        bool cleaned = true;
        try { CloseFile(job); }
        catch (Exception error) when (ClipboardFailure(error)) { cleaned = false; }
        if (job.Stage is { } stage)
        {
            foreach (var path in job.StagedFiles)
                try { File.Delete(path); }
                catch (Exception error) when (ClipboardFailure(error)) { cleaned = false; }
            try { Directory.Delete(stage); }
            catch (Exception error) when (ClipboardFailure(error)) { cleaned = false; }
        }
        RememberTerminal(job.Peer, job.Id, status, cleaned);
        _cleaningReceive = false;
        if (!_disposed) SetTransferStatus(cleaned ? message : $"{message} 无法清理部分临时文件，请检查接收目录。");
        if (report && job.Channel is { } channel)
            await SendTransferControlAsync(channel, new Envelope { TransferResult = Result(job, status) });
    }

    private void StopSending(SendJob job, string message, TransferTaskStatus status)
    {
        Interlocked.Exchange(ref job.Phase, 2);
        job.Terminal = true;
        if (_sendCheckpoint?.Manifest.TransferId == job.Id) ClearSendCheckpoint();
        RememberTerminal(job.Channel.PeerId, job.Id, status, tempCleaned: true);
        job.Stop.Cancel();
        if (!_disposed) SetTransferStatus(message);
    }

    private void RememberTerminal(Guid peer, ByteString id, TransferTaskStatus status, bool tempCleaned)
    {
        var key = (peer, id);
        if (_terminalTransfers.TryAdd(key, (status, tempCleaned))) _terminalOrder.Enqueue(key);
        if (_terminalOrder.Count > 32) _terminalTransfers.Remove(_terminalOrder.Dequeue());
    }

    private static async Task SendTransferControlAsync(PeerChannel channel, Envelope message)
    {
        if (channel.Send(message) || !channel.IsOpen) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await channel.QueueAsync(message, timeout.Token); }
        catch (Exception error) when (ClipboardFailure(error) || error is OperationCanceledException) { }
    }

    private static void CloseFile(ReceiveJob job)
    {
        job.Sha?.Dispose();
        job.Sha = null;
        job.Stream?.Dispose();
        job.Stream = null;
    }

    private TransferResult Result(ReceiveJob job, TransferTaskStatus status) => new()
    {
        TransferId = job.Id, ReportedByDeviceId = _localId, Status = status, CompletedFiles = (uint)job.Index,
        TotalFiles = job.List.TotalCount, TotalBytes = job.List.TotalSizeBytes, TransferredBytes = job.Bytes,
        CompletedAtUnixMs = Now()
    };

    private void ReportResult(ReceiveJob job, TransferTaskStatus status)
    {
        if (job.Channel is { } channel) _ = SendTransferControlAsync(channel, new Envelope { TransferResult = Result(job, status) });
    }

    private void StopTransfers(string message)
    {
        if (_receiving is { } receive) FailReceive(receive, message);
        if (_sending is { Stop.IsCancellationRequested: false } sending)
            StopSending(sending, message, TransferTaskStatus.TransferStatusFailed);
        else ClearSendCheckpoint();
    }

    private void SetTransferStatus(string status)
    {
        TransferStatus = status;
        Changed?.Invoke();
    }
}
