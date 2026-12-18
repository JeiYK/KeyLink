using System.Net.Sockets;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public sealed partial class PairingService
{
    private readonly Action<Guid, string>? _revokePeer;
    public event Action<Guid>? TrustRevoked;

    private void SavePairedPeer(TrustedPeer peer)
    {
        _savePeer(peer);
        Connections?.RestoreTrust(peer);
    }

    public async Task<bool> RevokeTrustAsync(TrustedPeer peer)
    {
        if (!ApplyRevocation(peer.Id, peer.Fingerprint))
            throw new InvalidOperationException("The trusted peer changed or pairing is in progress.");
        if (Connections?.EndpointFor(peer) is not { } endpoint) return false;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await client.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            using var transport = new PairingTransport(client);
            await transport.AuthenticateAsync(_identity, inbound: false, deadline.Token).ConfigureAwait(false);
            if (transport.Peer.Id != peer.Id || transport.Peer.FingerprintHex != peer.Fingerprint) return false;
            var session = new PairingSession(_identity, transport, endpoint, _ => { }, collaboration: true);
            await session.ExchangeHelloAsync(inbound: false, deadline.Token).ConfigureAwait(false);
            if (_findPeer(peer.Id) is not { IsRevoked: true } current || current.Fingerprint != peer.Fingerprint) return false;
            await transport.SendAsync(session.Revocation(acknowledged: false), deadline.Token).ConfigureAwait(false);
            return session.IsRevocation(await transport.ReceiveAsync(deadline.Token).ConfigureAwait(false), acknowledged: true);
        }
        catch (Exception error) when (TrustedConnections.ConnectionFailure(error)) { return false; }
    }

    private void ReceiveRevocation(PairingTransport transport)
    {
        try { ApplyRevocation(transport.Peer.Id, transport.Peer.FingerprintHex); }
        catch (Exception error) { throw new PairingFailure(PairingOutcome.StorageError, error); }
    }

    private bool ApplyRevocation(Guid id, string fingerprint)
    {
        lock (_gate)
        {
            if (_revokePeer is null || _stop.IsCancellationRequested || _active
                || _findPeer(id) is not { } peer || peer.Fingerprint != fingerprint) return false;
            if (peer.IsRevoked) return true;
            _revokePeer(id, fingerprint);
            Connections?.RemoveTrust(id);
        }
        TrustRevoked?.Invoke(id);
        return true;
    }
}
