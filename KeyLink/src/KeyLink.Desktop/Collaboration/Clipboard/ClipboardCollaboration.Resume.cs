using System.Security.Cryptography;
using Google.Protobuf;
using KeyLink.Network;
using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Clipboard;

internal sealed partial class ClipboardCollaboration
{
    private const int CheckpointInterval = 4 * 1024 * 1024;
    private SendCheckpoint? _sendCheckpoint;
    private TransferResult? _receiveReceipt;
    private long _nextSendQuery;

    private sealed record SendCheckpoint(Guid Peer, string Fingerprint, LocalFile[] Files, TransferOffer Manifest);

    private bool TransferAllowed(Guid peer, string fingerprint) => !_disposed && Enabled
        && (AllowedTypes & ClipboardTypes.Files) != 0
        && _connections.GetPeer(peer) is { AllowClipboard: true, AllowFiles: true } trusted && trusted.Fingerprint == fingerprint;

    private PeerChannel? TransferChannel(Guid peer) => _connections.GetChannel(peer, ConnectionKind.Bulk) is { } channel
        && CanSync(channel, ClipboardTypes.Files) ? channel : null;

    private bool RemoteDisabled(PeerChannel? channel) => channel is not null && Current(channel)
        && _remote.TryGetValue(channel, out var types) && (types & ClipboardTypes.Files) == 0;

    private void CheckTransfers()
    {
        long now = Environment.TickCount64;
        if (_receiving is { } job && job.PendingWrite is null)
        {
            var available = _connections.GetChannel(job.Peer, ConnectionKind.Bulk);
            if (!TransferAllowed(job.Peer, job.Fingerprint) || RemoteDisabled(available))
                FailReceive(job, "文件接收权限已关闭。", reply: false);
            else if (!job.Paused && (job.Channel is null || !Current(job.Channel) || now >= job.Deadline))
            {
                if (job.Manifest?.ResumeSupported != true) FailReceive(job, "连接中断或传输超时，请重试。");
                else _ = PauseReceiveAsync(job);
            }
            else if (job.Paused && !job.Restoring && TransferChannel(job.Peer) is { } channel && now >= job.NextRequest)
                SendResumeState(job, channel);
        }

        if (_sending is { Stop.IsCancellationRequested: false } sending)
        {
            if (_sendCheckpoint is { } saved && (!TransferAllowed(saved.Peer, saved.Fingerprint) || RemoteDisabled(sending.Channel)))
                StopSending(sending, "文件发送权限已关闭。", TransferTaskStatus.TransferStatusFailed);
            else if (!Current(sending.Channel))
            {
                if (_sendCheckpoint is not null) sending.Stop.Cancel();
                else StopSending(sending, "文件发送已中断。", TransferTaskStatus.TransferStatusFailed);
            }
            else if (!CanSync(sending.Channel, ClipboardTypes.Files))
                StopSending(sending, "文件发送权限已关闭。", TransferTaskStatus.TransferStatusFailed);
        }
        else if (_sending is null && _sendCheckpoint is { } pending)
        {
            if (!TransferAllowed(pending.Peer, pending.Fingerprint) || RemoteDisabled(_connections.GetChannel(pending.Peer, ConnectionKind.Bulk)))
            {
                ClearSendCheckpoint();
                SetTransferStatus("文件发送权限已关闭。");
            }
            else if (now >= _nextSendQuery && TransferChannel(pending.Peer) is { } channel)
            {
                _nextSendQuery = now + 2500;
                channel.Send(new Envelope { TransferResumeQuery = new TransferResumeQuery
                {
                    TransferId = pending.Manifest.TransferId, RequesterDeviceId = _localId, SentAtUnixMs = Now()
                } });
            }
        }
    }

    private async Task PauseReceiveAsync(ReceiveJob job)
    {
        // A new channel fences off any chunks queued before the interruption.
        job.Channel?.Abort();
        job.Channel = null;
        job.Paused = true;
        try { await SaveReceiveCheckpointAsync(job); }
        catch (Exception error) when (ClipboardFailure(error))
        {
            FailReceive(job, "无法保存文件续传进度。", reply: false);
            return;
        }
        if (_receiving == job) SetTransferStatus("文件接收已中断，等待连接恢复…");
    }

    private void SendResumeState(ReceiveJob job, PeerChannel channel)
    {
        job.NextRequest = Environment.TickCount64 + 2500;
        if (job.NeedsRestore)
        {
            _ = RestoreReceiveAsync(job);
            return;
        }
        job.Channel = channel;
        channel.Send(new Envelope { TransferResumeState = new TransferResumeState
        {
            TransferId = job.Id, ResponderDeviceId = _localId, Status = TransferTaskStatus.TransferStatusInterrupted,
            ResumeAllowed = true, ManifestHash = job.Manifest!.ManifestHash, CompletedPrefixFiles = (uint)job.Index,
            NextOffset = job.Offset, PrefixSha256 = job.PrefixHash, CompletedBytes = job.Bytes,
            TotalBytes = job.List.TotalSizeBytes, TotalFiles = job.List.TotalCount
        } });
    }

    private void RespondToResumeQuery(PeerChannel channel, TransferResumeQuery query)
    {
        if (query.TransferId.Length != 16 || query.RequesterDeviceId != ProtocolIds.Encode(channel.PeerId)) return;
        if (_receiveReceipt is { } receipt && receipt.TransferId == query.TransferId
            && _receiptPeer == channel.PeerId)
        {
            channel.Send(new Envelope { TransferResult = receipt });
            return;
        }
        if (_receiving is { } job && job.Peer == channel.PeerId && job.Id == query.TransferId)
        {
            if (job.Paused && job.PendingWrite is null && !job.Restoring) SendResumeState(job, channel);
            return;
        }
        _terminalTransfers.TryGetValue((channel.PeerId, query.TransferId), out var terminal);
        channel.Send(new Envelope { TransferResumeState = new TransferResumeState
        {
            TransferId = query.TransferId, ResponderDeviceId = _localId,
            Status = terminal.Status == TransferTaskStatus.TransferStatusCancelled
                ? terminal.Status : TransferTaskStatus.TransferStatusFailed
        } });
    }

    private void ResumeSending(PeerChannel channel, TransferResumeState state, CancellationToken token)
    {
        if (state.TransferId.Length != 16 || state.ResponderDeviceId != ProtocolIds.Encode(channel.PeerId)) return;
        if (_sending is not null) return;
        if (_sendCheckpoint is { } other && (other.Peer != channel.PeerId || other.Manifest.TransferId != state.TransferId)) return;
        if (_sendCheckpoint is not { } saved)
        {
            if (state.ResumeAllowed) Reject(channel, state.TransferId);
            return;
        }
        if (!state.ResumeAllowed)
        {
            ClearSendCheckpoint();
            SetTransferStatus(state.Status == TransferTaskStatus.TransferStatusCancelled
                ? "对方已取消文件接收。" : "对方没有可用的续传进度，请重新复制文件。");
            return;
        }

        var manifest = saved.Manifest;
        uint index = state.CompletedPrefixFiles;
        ulong offset = state.NextOffset;
        if (!TransferAllowed(saved.Peer, saved.Fingerprint) || state.ManifestHash != manifest.ManifestHash
            || state.TotalFiles != manifest.FileCount || state.TotalBytes != manifest.TotalBytes
            || !ValidResumePosition(manifest, index, offset, state.PrefixSha256, state.CompletedBytes))
        {
            Reject(channel, state.TransferId);
            return;
        }
        var offer = new LocalOffer(saved.Files, manifest.TotalBytes, long.MaxValue, []);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _sending = new SendJob(channel, state.TransferId, offer, stop);
        SetTransferStatus("正在校验源文件并续传…");
        _ = SendFilesAsync(_sending, manifest.SourceOfferId, true, manifest, (int)index, offset, state.PrefixSha256);
    }

    private static bool ValidResumePosition(TransferOffer manifest, uint index, ulong offset, ByteString prefixHash, ulong bytes)
    {
        if (index > manifest.FileCount || offset > long.MaxValue || offset % ChunkSize != 0
            || offset / ChunkSize > uint.MaxValue || prefixHash.Length != (offset == 0 ? 0 : 32)
            || offset != 0 && (index == manifest.FileCount || offset >= manifest.Entries[(int)index].SizeBytes)) return false;
        return manifest.Entries.Take((int)index).Aggregate(offset, (total, file) => total + file.SizeBytes) == bytes;
    }

    private static async Task ValidateSourceAsync(FileStream source, TransferFileEntry entry, ulong offset,
        ByteString? prefixHash, byte[] buffer, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (offset > 0)
        {
            for (ulong read = 0; read < offset; read += (ulong)buffer.Length)
            {
                await source.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
                hash.AppendData(buffer);
            }
            if (ByteString.CopyFrom(hash.GetCurrentHash()) != prefixHash) throw new InvalidDataException("Source prefix changed.");
        }
        int count;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            hash.AppendData(buffer.AsSpan(0, count));
        if (ByteString.CopyFrom(hash.GetHashAndReset()) != entry.Sha256) throw new InvalidDataException("Source file changed.");
    }

    public void PeerTrustRevoked(Guid peer)
    {
        if (_receiving is { } receive && receive.Peer == peer)
            FailReceive(receive, "设备信任已撤销，文件接收已停止。", reply: false);
        if (_sending is { Stop.IsCancellationRequested: false } send && send.Channel.PeerId == peer)
            StopSending(send, "设备信任已撤销，文件发送已停止。", TransferTaskStatus.TransferStatusFailed);
        else if (_sendCheckpoint?.Peer == peer) ClearSendCheckpoint();
        if (_receiptPeer == peer)
        {
            _receiveReceipt = null;
            if (_receiving is null) DeleteCheckpoint(ReceiveCheckpointPath);
        }
    }
}
