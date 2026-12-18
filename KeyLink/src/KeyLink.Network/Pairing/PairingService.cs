using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public enum PairingOutcome
{
    Success, Cancelled, Rejected, Busy, RateLimited, TimedOut, IdentityMismatch,
    CodeMismatch, NetworkError, ProtocolError, StorageError
}

public sealed record PairingPrompt(string Name, bool IsMac, string Address, string PeerFingerprint,
    string LocalFingerprint, string? Code);

public sealed partial class PairingService : IAsyncDisposable
{
    private const int MaxInboundConnections = 22;
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(5);
    private readonly PairingIdentity _identity;
    private readonly Func<Guid, TrustedPeer?> _findPeer;
    private readonly Action<TrustedPeer> _savePeer;
    private readonly Func<PairingPrompt, CancellationToken, Task<bool>> _ask;
    private readonly Func<PairingOutcome, Task> _incomingCompleted;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly List<(IPAddress Address, Guid Device, long Started)> _attempts = [];
    private readonly Task _acceptLoop;
    private Task<PairingOutcome>? _outgoing;
    private bool _active;

    public int Port { get; }
    public TrustedConnections? Connections { get; }

    public PairingService(PairingIdentity identity, Func<Guid, TrustedPeer?> findPeer, Action<TrustedPeer> savePeer,
        Func<PairingPrompt, CancellationToken, Task<bool>> ask, Func<PairingOutcome, Task> incomingCompleted,
        int port = UdpDiscoveryService.DefaultServicePort, bool enableCollaboration = false,
        Action<Guid, string>? revokePeer = null)
    {
        _identity = identity;
        _findPeer = findPeer;
        _savePeer = savePeer;
        _revokePeer = revokePeer;
        _ask = ask;
        _incomingCompleted = incomingCompleted;
        _listener = new TcpListener(IPAddress.Any, port);
        try
        {
            if (OperatingSystem.IsWindows()) _listener.ExclusiveAddressUse = true;
            _listener.Start(MaxInboundConnections);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }
        catch { _listener.Stop(); _stop.Dispose(); throw; }

        if (enableCollaboration) Connections = new TrustedConnections(identity, ReceiveRevocation);
        _acceptLoop = Task.Run(AcceptAsync);
    }

    public Task<PairingOutcome> PairAsync(DiscoveredDevice device,
        Func<PairingPrompt, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return Task.FromResult(PairingOutcome.Cancelled);
            if (_active) return Task.FromResult(PairingOutcome.Busy);
            _active = true;
            _outgoing = Task.Run(() => ConnectAsync(device, ask, token));
            return _outgoing;
        }
    }

    private async Task<PairingOutcome> ConnectAsync(DiscoveredDevice device,
        Func<PairingPrompt, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(device.Address, device.Port, connect.Token).ConfigureAwait(false);
            }

            using var transport = new PairingTransport(client);
            await PairingHandshakeAsync(transport, inbound: false, stop.Token).ConfigureAwait(false);
            if (transport.Peer.Id != device.Id) return PairingOutcome.IdentityMismatch;

            var endpoint = new IPEndPoint(device.Address, device.Port);
            var session = new PairingSession(_identity, transport, endpoint, SavePairedPeer, Connections is not null);
            await HelloAsync(session, inbound: false, stop.Token).ConfigureAwait(false);
            return await session.RunAsync(false, null, ask, stop.Token).ConfigureAwait(false);
        }
        catch (Exception error) { return GetOutcome(error, stop.Token); }
        finally { ReleaseSlot(); }
    }

    private async Task AcceptAsync()
    {
        var inbound = new List<Task>(MaxInboundConnections);
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                inbound.RemoveAll(task => task.IsCompletedSuccessfully);
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                inbound.RemoveAll(task => task.IsCompletedSuccessfully);
                if (inbound.Count >= MaxInboundConnections)
                {
                    client.Dispose();
                    continue;
                }

                inbound.Add(Task.Run(() => HandleIncomingAsync(client, token)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(inbound).ConfigureAwait(false); }
    }

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            bool slot = false;
            bool showedPrompt = false;
            PairingOutcome outcome;
            try
            {
                client.NoDelay = true;
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                using var transport = new PairingTransport(client);
                await PairingHandshakeAsync(transport, inbound: true, token).ConfigureAwait(false);
                // The source port on this TCP connection is ephemeral. The
                // production listener on the initiating device has the default port.
                var address = new IPEndPoint(remote.Address, UdpDiscoveryService.DefaultServicePort);
                var session = new PairingSession(_identity, transport, address, SavePairedPeer, Connections is not null);
                await HelloAsync(session, inbound: true, token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                var first = await transport.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                if (first.TrustRevoked is not null)
                {
                    if (session.IsRevocation(first, acknowledged: false) && ApplyRevocation(transport.Peer.Id, transport.Peer.FingerprintHex))
                        await transport.SendAsync(session.Revocation(acknowledged: true), deadline.Token).ConfigureAwait(false);
                    return;
                }
                if (first.AuthRequest is not null)
                {
                    if (Connections is not { } ready) return;
                    if (!ready.Pinned(transport))
                    {
                        if (_findPeer(transport.Peer.Id) is { IsRevoked: true } revoked && revoked.Fingerprint == transport.Peer.FingerprintHex)
                            await transport.SendAsync(session.Revocation(acknowledged: false), deadline.Token).ConfigureAwait(false);
                        return;
                    }
                    await session.AuthenticateTrustedAsync(first, deadline.Token).ConfigureAwait(false);
                    await ready.RunAsync(transport, session.Kind, inbound: true, token).ConfigureAwait(false);
                    return;
                }
                var request = session.ReadRequest(first);
                PairRejectReason reject;
                lock (_gate)
                {
                    reject = CheckIncoming(remote.Address, transport.Peer.Id);
                    if (reject == PairRejectReason.PairRejectUnspecified) _active = slot = true;
                }
                if (!slot)
                {
                    await session.SendRejectionAsync(reject, deadline.Token).ConfigureAwait(false);
                    return;
                }

                outcome = await session.RunAsync(true, request, (prompt, cancellation) =>
                {
                    showedPrompt = true;
                    return _ask(prompt, cancellation);
                }, token).ConfigureAwait(false);
                if (outcome == PairingOutcome.Success)
                {
                    lock (_gate) _attempts.RemoveAll(attempt => attempt.Device == transport.Peer.Id);
                }
            }
            catch (Exception error) { outcome = GetOutcome(error, token); }
            finally { if (slot && !showedPrompt) ReleaseSlot(); }

            if (showedPrompt)
            {
                try
                {
                    if (!token.IsCancellationRequested)
                        await _incomingCompleted(outcome).WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                finally { ReleaseSlot(); }
            }
        }
    }

    private async Task HelloAsync(PairingSession session, bool inbound, CancellationToken token)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(3));
        TrustedPeer? known;
        try { known = _findPeer(session.PeerId); }
        catch (Exception error) { throw new PairingFailure(PairingOutcome.StorageError, error); }
        if (known is { IsRevoked: false } && known.Fingerprint != session.PeerFingerprint)
            throw new PairingFailure(PairingOutcome.IdentityMismatch);

        await session.ExchangeHelloAsync(inbound, handshake.Token).ConfigureAwait(false);
    }

    private async Task PairingHandshakeAsync(PairingTransport transport, bool inbound, CancellationToken token)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(5));
        await transport.AuthenticateAsync(_identity, inbound, handshake.Token).ConfigureAwait(false);
    }

    private PairRejectReason CheckIncoming(IPAddress address, Guid id)
    {
        if (_active) return PairRejectReason.PairRejectBusy;
        long now = TimeProvider.System.GetTimestamp();
        _attempts.RemoveAll(attempt => TimeProvider.System.GetElapsedTime(attempt.Started, now) >= AttemptWindow);
        if (_attempts.Count >= 5 || _attempts.Count(attempt => attempt.Address.Equals(address) || attempt.Device == id) >= 3)
            return PairRejectReason.PairRejectRateLimited;

        _attempts.Add((address, id, now));
        return PairRejectReason.PairRejectUnspecified;
    }

    private void ReleaseSlot() { lock (_gate) _active = false; }

    internal static PairingOutcome GetOutcome(Exception error, CancellationToken token) => error switch
    {
        PairingFailure failure => failure.Outcome,
        OperationCanceledException when token.IsCancellationRequested => PairingOutcome.Cancelled,
        OperationCanceledException => PairingOutcome.TimedOut,
        SocketException or EndOfStreamException => PairingOutcome.NetworkError,
        AuthenticationException or CryptographicException => PairingOutcome.IdentityMismatch,
        InvalidDataException or Google.Protobuf.InvalidProtocolBufferException => PairingOutcome.ProtocolError,
        IOException => PairingOutcome.NetworkError,
        _ => PairingOutcome.ProtocolError
    };

    public async ValueTask DisposeAsync()
    {
        Task? outgoing;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            outgoing = _outgoing;
        }
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
            if (Connections is { } ready) await ready.DisposeAsync().ConfigureAwait(false);
            if (outgoing is not null) await outgoing.ConfigureAwait(false);
        }
        finally { _identity.Dispose(); _stop.Dispose(); }
    }
}

internal class PairingFailure(PairingOutcome outcome, Exception? inner = null)
    : Exception(outcome.ToString(), inner)
{
    internal PairingOutcome Outcome { get; } = outcome;
}
