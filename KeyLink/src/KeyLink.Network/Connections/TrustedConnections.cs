using System.Net;
using System.Net.Sockets;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public readonly record struct ConnectionDiagnostics(int Interactive, int Bulk, int Reconnects,
    int Samples, double? P50Milliseconds, double? P95Milliseconds);

public sealed class TrustedConnections : IAsyncDisposable
{
    private readonly PairingIdentity _identity;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<(Guid, ConnectionKind), PeerChannel> _channels = [];
    private readonly Dictionary<(Guid, ConnectionKind), Task> _dialing = [];
    private readonly HashSet<Guid> _previouslyConnected = [];
    private readonly HashSet<Guid> _revoked = [];
    private readonly Action<PairingTransport>? _receiveRevocation;
    private int _reconnects;
    private volatile TrustedPeer[] _peers = [];
    private volatile DiscoveredDevice[] _locations = [];
    private readonly Task _dialLoop;

    public event Action? Changed;
    public event Func<PeerChannel, Envelope, CancellationToken, Task>? Received;

    public Guid[] OnlinePeers
    {
        get
        {
            lock (_gate)
                return _channels.Values.Where(channel => channel.Kind == ConnectionKind.Interactive && channel.IsOpen)
                    .Select(channel => channel.PeerId).ToArray();
        }
    }

    internal TrustedConnections(PairingIdentity identity, Action<PairingTransport>? receiveRevocation = null)
    {
        _identity = identity;
        _receiveRevocation = receiveRevocation;
        _dialLoop = Task.Run(DialLoopAsync);
    }

    public TrustedPeer? GetPeer(Guid id)
    {
        lock (_gate) return _revoked.Contains(id) ? null : _peers.FirstOrDefault(peer => peer.Id == id && !peer.IsRevoked);
    }

    internal void RemoveTrust(Guid id)
    {
        lock (_gate)
        {
            _revoked.Add(id);
            _previouslyConnected.Remove(id);
            foreach (var channel in _channels.Values.Where(channel => channel.PeerId == id)) channel.Abort();
        }
        Changed?.Invoke();
    }

    internal void RestoreTrust(TrustedPeer peer)
    {
        lock (_gate)
        {
            _peers = [.. _peers.Where(existing => existing.Id != peer.Id), peer];
            _revoked.Remove(peer.Id);
        }
    }

    internal IPEndPoint? EndpointFor(TrustedPeer peer)
    {
        var visible = _locations.FirstOrDefault(device => device.Id == peer.Id);
        IPAddress? address = visible?.Address;
        if (address is null && !IPAddress.TryParse(peer.Address, out address)) return null;
        return address.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(address, visible?.Port ?? peer.Port ?? UdpDiscoveryService.DefaultServicePort) : null;
    }

    public void Update(TrustedPeer[] peers, DiscoveredDevice[] locations)
    {
        _locations = locations;
        lock (_gate)
        {
            _peers = peers;
            _previouslyConnected.RemoveWhere(id => GetPeer(id) is null);
            foreach (var channel in _channels.Values)
            {
                if (GetPeer(channel.PeerId)?.Fingerprint != channel.Fingerprint)
                    channel.Abort();
            }
        }
    }

    public PeerChannel? GetChannel(Guid peer, ConnectionKind kind = ConnectionKind.Interactive)
    {
        lock (_gate)
            return _channels.TryGetValue((peer, kind), out var channel) && channel.IsOpen ? channel : null;
    }

    public ConnectionDiagnostics GetDiagnostics()
    {
        PeerChannel[] channels;
        int reconnects;
        lock (_gate)
        {
            channels = _channels.Values.Where(channel => channel.IsOpen).ToArray();
            reconnects = _reconnects;
        }
        var interactive = channels.Where(channel => channel.Kind == ConnectionKind.Interactive).ToArray();
        var samples = interactive.SelectMany(channel => channel.LatencySamples()).Order().ToArray();
        double? Percentile(double fraction) => samples.Length == 0 ? null
            : samples[(int)Math.Ceiling(samples.Length * fraction) - 1];
        return new(interactive.Length, channels.Length - interactive.Length, reconnects,
            samples.Length, Percentile(0.50), Percentile(0.95));
    }

    private async Task DialLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                lock (_gate)
                {
                    foreach (var dial in _dialing.Where(entry => entry.Value.IsCompleted).ToArray())
                        _dialing.Remove(dial.Key);
                }
                var now = _peers.Take(7);
                foreach (var peer in now)
                {
                    if (EndpointFor(peer) is not { } endpoint) continue;
                    lock (_gate)
                    {
                        if (GetPeer(peer.Id) is null) continue;
                        StartIfMissing(peer, endpoint, ConnectionKind.Interactive);
                        if (peer.AllowClipboard && GetChannel(peer.Id) is not null)
                            StartIfMissing(peer, endpoint, ConnectionKind.Bulk);
                    }
                }
            } while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void StartIfMissing(TrustedPeer peer, IPEndPoint endpoint, ConnectionKind kind)
    {
        var key = (peer.Id, kind);
        if (_dialing.TryGetValue(key, out var last))
        {
            if (!last.IsCompleted) return;
            _dialing.Remove(key);
        }
        if (GetChannel(peer.Id, kind) is null && _dialing.Count < 22)
            _dialing.Add(key, Task.Run(() => DialAsync(peer.Id, kind, endpoint, _stop.Token)));
    }

    private async Task DialAsync(Guid peerId, ConnectionKind kind, IPEndPoint endpoint, CancellationToken token)
    {
        try
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            using var transport = new PairingTransport(socket);
            await transport.AuthenticateAsync(_identity, inbound: false, deadline.Token).ConfigureAwait(false);
            if (transport.Peer.Id != peerId || !Pinned(transport)) return;
            var hello = new PairingSession(_identity, transport, endpoint, _ => { }, collaboration: true);
            await hello.ExchangeHelloAsync(false, deadline.Token, kind).ConfigureAwait(false);
            await hello.AuthenticateTrustedAsync(null, deadline.Token,
                () => _receiveRevocation?.Invoke(transport)).ConfigureAwait(false);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            await RunAsync(transport, kind, inbound: false, token).ConfigureAwait(false);
        }
        catch (Exception error) when (ConnectionFailure(error)) { }
    }

    internal bool Pinned(PairingTransport transport) =>
        GetPeer(transport.Peer.Id) is { } peer && peer.Fingerprint == transport.Peer.FingerprintHex;

    internal async Task RunAsync(PairingTransport transport, ConnectionKind kind, bool inbound, CancellationToken token)
    {
        if (!Pinned(transport)) return;
        bool localFirst = _identity.Node.Id.ToByteArray(bigEndian: true).AsSpan()
            .SequenceCompareTo(transport.Peer.Id.ToByteArray(bigEndian: true)) < 0;
        using var channel = new PeerChannel(transport, kind, preferred: inbound != localFirst, token, _stop.Token);
        var key = (channel.PeerId, kind);
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !Pinned(transport) || _channels.Count >= 16 && !_channels.ContainsKey(key))
                return;
            bool replacingOpenChannel = _channels.TryGetValue(key, out var existing) && existing.IsOpen;
            if (replacingOpenChannel)
            {
                if (existing!.Preferred || !channel.Preferred) return;
                existing.Abort();
            }
            if (kind == ConnectionKind.Interactive && !_previouslyConnected.Add(channel.PeerId) && !replacingOpenChannel)
                _reconnects++;
            _channels[key] = channel;
        }
        try
        {
            Changed?.Invoke();
            await channel.RunAsync((message, cancellation) => DispatchAsync(channel, message, cancellation)).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_channels.TryGetValue(key, out var current) && ReferenceEquals(current, channel)) _channels.Remove(key);
            }
            Changed?.Invoke();
        }
    }

    private Task DispatchAsync(PeerChannel channel, Envelope message, CancellationToken token)
    {
        if (GetPeer(channel.PeerId)?.Fingerprint != channel.Fingerprint)
        {
            channel.Abort();
            return Task.CompletedTask;
        }
        return Received?.Invoke(channel, message, token) ?? Task.CompletedTask;
    }

    internal static bool ConnectionFailure(Exception error) => error is IOException or SocketException
        or OperationCanceledException or InvalidDataException or PairingFailure or ObjectDisposedException
        or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _dialLoop.ConfigureAwait(false);
        await Task.WhenAll(_dialing.Values).ConfigureAwait(false);
        _stop.Dispose();
    }
}
