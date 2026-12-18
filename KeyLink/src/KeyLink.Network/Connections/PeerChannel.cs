using System.Diagnostics;
using System.Threading.Channels;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public sealed class PeerChannel : IDisposable
{
    private readonly PairingTransport _transport;
    private readonly CancellationTokenSource _life;
    private readonly Channel<(Envelope Message, bool CountsAsMovement)> _outbox;
    private readonly Queue<double> _roundTrips = new();
    private ulong _pendingPing;
    private long _pingStarted;
    private int _queuedMoves;

    public Guid PeerId { get; }
    public ConnectionKind Kind { get; }
    public bool IsOpen => !_life.IsCancellationRequested;
    internal bool Preferred { get; }
    internal string Fingerprint { get; }

    internal PeerChannel(PairingTransport transport, ConnectionKind kind, bool preferred,
        CancellationToken connection, CancellationToken service)
    {
        _transport = transport;
        Kind = kind;
        Preferred = preferred;
        PeerId = transport.Peer.Id;
        Fingerprint = transport.Peer.FingerprintHex;
        _life = CancellationTokenSource.CreateLinkedTokenSource(connection, service);
        _outbox = System.Threading.Channels.Channel.CreateBounded<(Envelope, bool)>(new BoundedChannelOptions(kind == ConnectionKind.Bulk ? 4 : 128)
        {
            SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait
        });
    }

    public bool Send(Envelope message) => IsOpen && _outbox.Writer.TryWrite((message, false));

    public bool TrySendMovement(Envelope message)
    {
        if (!IsOpen || message.InputBatch is not { Events.Count: 1 } batch || batch.Events[0].MouseMove is null)
            return false;
        if (Interlocked.Increment(ref _queuedMoves) <= 2 && _outbox.Writer.TryWrite((message, true)))
            return true;
        Interlocked.Decrement(ref _queuedMoves);
        return false;
    }

    public async ValueTask QueueAsync(Envelope message, CancellationToken token)
    {
        if (!IsOpen) throw new IOException("Peer disconnected.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _life.Token);
        try { await _outbox.Writer.WriteAsync((message, false), linked.Token).ConfigureAwait(false); }
        catch (ChannelClosedException error) { throw new IOException("Peer disconnected.", error); }
    }

    public void Abort()
    {
        try { _life.Cancel(); }
        catch (ObjectDisposedException) { }
        _outbox.Writer.TryComplete();
    }

    internal async Task RunAsync(Func<Envelope, CancellationToken, Task> receive)
    {
        var token = _life.Token;
        var writer = WriteAsync(token);
        var heartbeat = HeartbeatAsync(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(Kind == ConnectionKind.Bulk ? 35 : 8));
                var message = await _transport.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                if (message.Ping is { } ping)
                {
                    if (!Send(new Envelope { Pong = new Pong { PingId = ping.PingId, Nonce = ping.Nonce } })
                        && Kind == ConnectionKind.Interactive) break;
                }
                else if (message.Pong is { } pong)
                {
                    if (Kind == ConnectionKind.Interactive) RecordPong(pong.PingId);
                }
                else
                {
                    await receive(message, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) when (TrustedConnections.ConnectionFailure(error)) { }
        finally
        {
            Abort();
            await Task.WhenAll(writer, heartbeat).ConfigureAwait(false);
        }
    }

    private async Task WriteAsync(CancellationToken token)
    {
        try
        {
            await foreach (var (message, countsAsMovement) in _outbox.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(Kind == ConnectionKind.Bulk ? 30 : 5));
                try { await _transport.SendAsync(message, deadline.Token).ConfigureAwait(false); }
                finally { if (countsAsMovement) Interlocked.Decrement(ref _queuedMoves); }
            }
        }
        catch (Exception error) when (TrustedConnections.ConnectionFailure(error)) { }
        finally { Abort(); }
    }

    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        ulong sequence = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                sequence++;
                if (Kind == ConnectionKind.Interactive)
                {
                    lock (_roundTrips)
                    {
                        _pendingPing = sequence;
                        _pingStarted = Stopwatch.GetTimestamp();
                    }
                }
                if (!Send(new Envelope { Ping = new Ping { PingId = sequence } }) && Kind == ConnectionKind.Interactive)
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { Abort(); }
    }

    private void RecordPong(ulong sequence)
    {
        lock (_roundTrips)
        {
            if (sequence == 0 || sequence != _pendingPing) return;
            _pendingPing = 0;
            if (_roundTrips.Count == 30) _roundTrips.Dequeue();
            _roundTrips.Enqueue(Stopwatch.GetElapsedTime(_pingStarted).TotalMilliseconds);
        }
    }

    internal double[] LatencySamples()
    {
        lock (_roundTrips) return _roundTrips.ToArray();
    }

    public void Dispose()
    {
        Abort();
        _life.Dispose();
    }
}
