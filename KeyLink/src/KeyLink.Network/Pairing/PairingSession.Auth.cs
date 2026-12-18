using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

internal sealed partial class PairingSession
{
    private const string DirectCapability = "collaboration.direct-v1";
    internal ConnectionKind Kind => _remote.ConnectionKind;

    internal async Task AuthenticateTrustedAsync(Envelope? first, CancellationToken token, Action? revoked = null)
    {
        if (!collaboration || !_remote.Capabilities.Contains(DirectCapability))
            throw new PairingFailure(PairingOutcome.ProtocolError);

        if (first is { } incoming)
        {
            var request = incoming.AuthRequest ?? throw InvalidAuth();
            if (!incoming.CorrelationId.Equals(_remote.ConnectionId) || !request.ConnectionId.Equals(_remote.ConnectionId)
                || request.ConnectionKind != Kind || !request.DeviceId.Equals(_remote.DeviceId)
                || !request.CertFingerprint.Equals(_remote.CertFingerprint)
                || !request.InitiatorNonce.Equals(_remote.Nonce) || !request.ResponderNonce.Equals(_localNonce)
                || !VerifyAuth("Request", true, request.Signature))
                throw InvalidAuth();

            await transport.SendAsync(new Envelope
            {
                CorrelationId = _remote.ConnectionId,
                AuthResponse = new AuthResponse
                {
                    ConnectionId = _remote.ConnectionId, DeviceId = _localId, CertFingerprint = identity.Fingerprint,
                    InitiatorNonce = _remote.Nonce, ResponderNonce = _localNonce, ConnectionKind = Kind,
                    Signature = identity.Sign(AuthTranscript("Response", true)), SentAtUnixMs = Now
                }
            }, token).ConfigureAwait(false);
        }
        else
        {
            await transport.SendAsync(new Envelope
            {
                CorrelationId = _remote.ConnectionId,
                AuthRequest = new AuthRequest
                {
                    ConnectionId = _remote.ConnectionId, DeviceId = _localId, CertFingerprint = identity.Fingerprint,
                    InitiatorNonce = _localNonce, ResponderNonce = _remote.Nonce, ConnectionKind = Kind,
                    Signature = identity.Sign(AuthTranscript("Request", false)), SentAtUnixMs = Now
                }
            }, token).ConfigureAwait(false);
            var envelope = await transport.ReceiveAsync(token).ConfigureAwait(false);
            if (IsRevocation(envelope, acknowledged: false))
            {
                revoked?.Invoke();
                throw InvalidAuth();
            }
            var response = envelope.AuthResponse ?? throw InvalidAuth();
            if (!envelope.CorrelationId.Equals(_remote.ConnectionId) || !response.ConnectionId.Equals(_remote.ConnectionId)
                || response.ConnectionKind != Kind || !response.DeviceId.Equals(_remote.DeviceId)
                || !response.CertFingerprint.Equals(_remote.CertFingerprint)
                || !response.InitiatorNonce.Equals(_localNonce) || !response.ResponderNonce.Equals(_remote.Nonce)
                || !VerifyAuth("Response", false, response.Signature))
                throw InvalidAuth();
        }
        transport.EnterReady(Kind);
    }

    internal Envelope Revocation(bool acknowledged) => new()
    {
        CorrelationId = _remote.ConnectionId,
        TrustRevoked = new TrustRevoked
        {
            SenderDeviceId = _localId, RevokedPeerDeviceId = _remote.DeviceId,
            Reason = TrustRevokeReason.TrustRevokeUserRevoked, RevokedAtUnixMs = Now, Acknowledged = acknowledged
        }
    };

    internal bool IsRevocation(Envelope message, bool acknowledged) =>
        message.CorrelationId.Equals(_remote.ConnectionId) && message.TrustRevoked is { } notice
        && notice.Acknowledged == acknowledged && notice.Reason == TrustRevokeReason.TrustRevokeUserRevoked
        && notice.SenderDeviceId.Equals(_remote.DeviceId) && notice.RevokedPeerDeviceId.Equals(_localId);

    private bool VerifyAuth(string label, bool inbound, ByteString signature) =>
        signature.Length == 64 && transport.Peer.Key.VerifyData(AuthTranscript(label, inbound), signature.Span,
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private byte[] AuthTranscript(string label, bool inbound) =>
        Encoding.ASCII.GetBytes($"KeyLink-Auth-{label}-v1").Concat(_remote.ConnectionId).Append((byte)Kind)
            .Concat(inbound ? _remote.Nonce : _localNonce).Concat(inbound ? _localNonce : _remote.Nonce)
            .Concat(inbound ? _remote.DeviceId : _localId).Concat(inbound ? _localId : _remote.DeviceId)
            .Concat(inbound ? _remote.CertFingerprint : identity.Fingerprint)
            .Concat(inbound ? identity.Fingerprint : _remote.CertFingerprint).ToArray();

    private static PairingFailure InvalidAuth() => new(PairingOutcome.IdentityMismatch);
}
