using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Clipboard;

internal sealed partial class ClipboardCollaboration
{
    private readonly string? _transferDirectory;
    private string? ReceiveCheckpointPath => _transferDirectory is null ? null : Path.Combine(_transferDirectory, "receive.json");
    private string? SendCheckpointPath => _transferDirectory is null ? null : Path.Combine(_transferDirectory, "send.json");
    private Guid _receiptPeer;

    private sealed record SavedSend(Guid Peer, string Fingerprint, LocalFile[] Files, byte[] Manifest);
    private sealed record SavedReceive(Guid Peer, string Fingerprint, byte[] List, byte[] Manifest,
        string Directory, string Stage, string? Destination, string[] Files, int Index, ulong Offset, ulong Bytes, byte[] PrefixHash);

    private void SaveSendCheckpoint(SendCheckpoint saved)
    {
        WriteCheckpoint(SendCheckpointPath, new SavedSend(saved.Peer, saved.Fingerprint, saved.Files, saved.Manifest.ToByteArray()));
        _sendCheckpoint = saved;
        _nextSendQuery = 0;
    }

    private void ClearSendCheckpoint()
    {
        _sendCheckpoint = null;
        DeleteCheckpoint(SendCheckpointPath);
    }

    private async Task SaveReceiveCheckpointAsync(ReceiveJob job)
    {
        if (job.Manifest is not { ResumeSupported: true } manifest || job.Stage is null || job.NeedsRestore) return;
        if (job.Offset != 0)
        {
            job.PrefixHash = ByteString.CopyFrom(job.Sha!.GetCurrentHash());
        }
        else job.PrefixHash = ByteString.Empty;
        var names = job.StagedFiles.Select(path => Path.GetFileName(path)!).ToArray();
        var saved = new SavedReceive(job.Peer, job.Fingerprint, job.List.ToByteArray(),
            manifest.ToByteArray(), job.Directory, Path.GetFileName(job.Stage), Path.GetFileName(job.Destination),
            names, job.Index, job.Offset, job.Bytes, job.PrefixHash.ToByteArray());
        var stream = job.Stream;
        var write = Task.Run(() =>
        {
            stream?.Flush(flushToDisk: true);
            WriteCheckpoint(ReceiveCheckpointPath, saved);
        });
        job.PendingWrite = write;
        try { await write; }
        finally { job.PendingWrite = null; }
        job.SavedBytes = job.Bytes;
    }

    private void SaveReceipt(ReceiveJob job)
    {
        _receiptPeer = job.Peer;
        _receiveReceipt = Result(job, TransferTaskStatus.TransferStatusCompleted);
    }

    private static void WriteCheckpoint<T>(string? path, T value)
    {
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static T? ReadCheckpoint<T>(string? path)
    {
        if (path is null || !File.Exists(path)) return default;
        using var stream = File.OpenRead(path);
        if (stream.Length > 2 * 1024 * 1024) throw new InvalidDataException("Transfer checkpoint is too large.");
        return JsonSerializer.Deserialize<T>(stream);
    }

    private static void DeleteCheckpoint(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception error) when (ClipboardFailure(error)) { }
    }

    private static bool ValidSavedManifest(TransferOffer manifest, ByteString sender, ByteString receiver)
    {
        if (manifest is not { ResumeSupported: true, RequestOnly: false, ManifestVersion: 1, DirCount: 0 }
            || manifest.TransferId.Length != 16 || manifest.SourceOfferId.Length != 16
            || manifest.SenderDeviceId != sender || manifest.ReceiverDeviceId != receiver
            || manifest.Entries.Count is < 1 or > ItemLimit || manifest.FileCount != manifest.Entries.Count
            || manifest.ManifestHash != ManifestHash(manifest)) return false;
        var ids = new HashSet<ByteString>();
        ulong bytes = 0;
        foreach (var file in manifest.Entries)
        {
            if (file.IsDir || !ValidName(file.RelativePath) || file.Sha256.Length != 32 || file.FileId.Length != 16
                || !ids.Add(file.FileId) || file.SizeBytes > long.MaxValue - bytes) return false;
            bytes += file.SizeBytes;
        }
        return bytes == manifest.TotalBytes;
    }

    private void LoadTransferCheckpoints()
    {
        try
        {
            if (ReadCheckpoint<SavedSend>(SendCheckpointPath) is { } send)
            {
                var manifest = TransferOffer.Parser.ParseFrom(send.Manifest);
                if (!ValidSavedManifest(manifest, _localId, ProtocolIds.Encode(send.Peer)) || send.Files is null
                    || send.Files.Length != manifest.Entries.Count || send.Files.Where((file, i) => file is null
                        || !Path.IsPathFullyQualified(file.Path) || file.Name != manifest.Entries[i].RelativePath
                        || file.Length < 0 || (ulong)file.Length != manifest.Entries[i].SizeBytes).Any())
                    throw new InvalidDataException("Invalid sending checkpoint.");
                _sendCheckpoint = new(send.Peer, send.Fingerprint, send.Files, manifest);
            }
        }
        catch (Exception error) when (ClipboardFailure(error) || error is JsonException)
        {
            DeleteCheckpoint(SendCheckpointPath);
            TransferStatus = "无法读取发送续传进度，请重新复制文件。";
        }
        try
        {
            if (ReadCheckpoint<SavedReceive>(ReceiveCheckpointPath) is { } receive) LoadReceiveCheckpoint(receive);
        }
        catch (Exception error) when (ClipboardFailure(error) || error is JsonException)
        {
            DeleteCheckpoint(ReceiveCheckpointPath);
            TransferStatus = "无法读取接收续传进度，请重新接收文件。";
        }
    }

    private void LoadReceiveCheckpoint(SavedReceive saved)
    {
        var list = FileListOffer.Parser.ParseFrom(saved.List);
        var manifest = TransferOffer.Parser.ParseFrom(saved.Manifest);
        var prefixHash = ByteString.CopyFrom(saved.PrefixHash);
        if (!ValidList(list) || !ValidSavedManifest(manifest, ProtocolIds.Encode(saved.Peer), _localId)
            || manifest.SourceOfferId != list.OfferId || manifest.FileCount != list.TotalCount
            || manifest.TotalBytes != list.TotalSizeBytes || saved.Index < 0
            || !ValidResumePosition(manifest, (uint)saved.Index, saved.Offset, prefixHash, saved.Bytes)
            || !Path.IsPathFullyQualified(saved.Directory) || !ValidName(saved.Stage)
            || !saved.Stage.StartsWith(".keylink-", StringComparison.Ordinal) || !saved.Stage.EndsWith(".partial", StringComparison.Ordinal)
            || saved.Destination is { } destination && (!ValidName(destination) || !destination.StartsWith("KeyLink-", StringComparison.Ordinal))
            || saved.Files is null || saved.Files.Length != saved.Index + (saved.Offset == 0 ? 0 : 1)
            || saved.Files.Any(name => !ValidName(name)) || saved.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != saved.Files.Length)
            throw new InvalidDataException("Invalid receiving checkpoint.");
        for (int i = 0; i < list.Entries.Count; i++)
            if (manifest.Entries[i].RelativePath != list.Entries[i].Name || manifest.Entries[i].SizeBytes != list.Entries[i].SizeBytes)
                throw new InvalidDataException("The transfer list changed.");
        var job = new ReceiveJob(saved.Peer, saved.Fingerprint, list, manifest.TransferId, saved.Directory)
        {
            Manifest = manifest, Stage = Path.Combine(saved.Directory, saved.Stage), Index = saved.Index,
            Offset = saved.Offset, Bytes = saved.Bytes, SavedBytes = saved.Bytes, PrefixHash = prefixHash,
            Chunk = (uint)(saved.Offset / ChunkSize), Paused = true, NeedsRestore = true,
            Destination = saved.Destination is { } final ? Path.Combine(saved.Directory, final) : null
        };
        if (!Directory.Exists(job.Stage) && job.Index == manifest.Entries.Count && job.Destination is { } path && Directory.Exists(path))
        {
            RequirePlainDirectory(path);
            for (int i = 0; i < saved.Files.Length; i++)
            {
                var file = new FileInfo(Path.Combine(path, saved.Files[i]));
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0
                    || (ulong)file.Length != manifest.Entries[i].SizeBytes)
                    throw new InvalidDataException("The received files no longer match the completion record.");
            }
            SaveReceipt(job);
            return;
        }
        RequirePlainDirectory(job.Stage);
        job.StagedFiles.AddRange(saved.Files.Select(name => Path.Combine(job.Stage, name)));
        _receiving = job;
        TransferStatus = "已恢复文件接收任务，等待连接…";
    }

    private static void RequirePlainDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The temporary directory is missing or changed.");
    }

    private async Task RestoreReceiveAsync(ReceiveJob job)
    {
        job.Restoring = true;
        try
        {
            var restore = Task.Run(() => OpenStagedFiles(job));
            job.PendingWrite = restore;
            var (stream, sha) = await restore;
            if (_receiving != job)
            {
                stream?.Dispose();
                sha?.Dispose();
                return;
            }
            job.Stream = stream;
            job.Sha = sha;
            job.NeedsRestore = false;
            job.NextRequest = 0;
        }
        catch (Exception error) when (ClipboardFailure(error) || error is CryptographicException)
        {
            FailReceive(job, "临时文件已变更或无法读取，请重新接收。", reply: false);
        }
        finally
        {
            job.PendingWrite = null;
            job.Restoring = false;
        }
    }

    private static (FileStream?, IncrementalHash?) OpenStagedFiles(ReceiveJob job)
    {
        RequirePlainDirectory(job.Stage!);
        // Remove an unfinished file created after the last durable checkpoint.
        foreach (var path in Directory.EnumerateFiles(job.Stage!))
            if (!job.StagedFiles.Contains(path, StringComparer.OrdinalIgnoreCase)) File.Delete(path);
        FileStream? current = null;
        IncrementalHash? hash = null;
        try
        {
            for (int i = 0; i < job.StagedFiles.Count; i++)
            {
                var path = job.StagedFiles[i];
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Temporary file changed.");
                if (i < job.Index)
                {
                    using var done = File.OpenRead(path);
                    var entry = job.Manifest!.Entries[i];
                    if ((ulong)done.Length != entry.SizeBytes || ByteString.CopyFrom(SHA256.HashData(done)) != entry.Sha256)
                        throw new InvalidDataException("Completed file changed.");
                }
                else
                {
                    current = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, ChunkSize, FileOptions.Asynchronous);
                    if ((ulong)current.Length < job.Offset) throw new InvalidDataException("Temporary file was truncated.");
                    hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] buffer = new byte[ChunkSize];
                    for (ulong read = 0; read < job.Offset; read += ChunkSize)
                    {
                        current.ReadExactly(buffer);
                        hash.AppendData(buffer);
                    }
                    if (ByteString.CopyFrom(hash.GetCurrentHash()) != job.PrefixHash)
                        throw new InvalidDataException("Temporary file changed.");
                    current.SetLength((long)job.Offset);
                }
            }
            return (current, hash);
        }
        catch
        {
            current?.Dispose();
            hash?.Dispose();
            throw;
        }
    }

    private void PreserveTransfersOnExit()
    {
        if (_receiving is { } receive)
        {
            if (receive.Manifest?.ResumeSupported == true && ReceiveCheckpointPath is not null)
            {
                _receiving = null;
                _ = CloseAfterWriteAsync(receive);
            }
            else FailReceive(receive, "客户端已退出", reply: false);
        }
        if (_sending is { Stop.IsCancellationRequested: false } send) send.Stop.Cancel();
    }

    private static async Task CloseAfterWriteAsync(ReceiveJob job)
    {
        try { if (job.PendingWrite is { } write) await write; }
        catch (Exception error) when (ClipboardFailure(error)) { }
        finally { CloseFile(job); }
    }
}
