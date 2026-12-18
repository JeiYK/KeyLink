using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

internal sealed partial class PairingSession(PairingIdentity identity, PairingTransport transport, IPEndPoint endpoint,
    Action<TrustedPeer> savePeer, bool collaboration = false)
{
    private const int TtlSeconds = 120;
    private static readonly string AppVersion = typeof(PairingSession).Assembly.GetName().Version!.ToString(3);
    private static readonly Platform LocalPlatform = OperatingSystem.IsMacOS() ? Platform.Macos : Platform.Windows;
    private readonly ByteString _localNonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32));
    private readonly ByteString _pairingNonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32));
    private readonly ByteString _localId = ProtocolIds.Encode(identity.Node.Id);
    private readonly string _localName = DiscoveryBeaconCodec.FitName(identity.Node.Name);
    private ByteString _pairingId = ByteString.Empty;
    private ByteString _remotePairingNonce = ByteString.Empty;
    private DeviceHello _remote = null!;

    internal Guid PeerId => transport.Peer.Id;
    internal string PeerFingerprint => transport.Peer.FingerprintHex;
    private static ulong Now => (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal async Task ExchangeHelloAsync(bool inbound, CancellationToken token, ConnectionKind kind = ConnectionKind.Interactive)
    {
        if (inbound)
        {
            _remote = (await transport.ReceiveAsync(token).ConfigureAwait(false)).DeviceHello
                ?? throw new PairingFailure(PairingOutcome.ProtocolError);
            ValidateHello(_remote);
            var hello = new HelloAck
            {
                    ConnectionId = _remote.ConnectionId, DeviceId = _localId, DeviceName = _localName,
                    Platform = LocalPlatform, OsVersion = Environment.OSVersion.Version.ToString(), AppVersion = AppVersion,
                    ProtocolMajor = 2, CertFingerprint = identity.Fingerprint, Nonce = _localNonce,
                    ConnectionKind = _remote.ConnectionKind, SentAtUnixMs = Now,
                    PairingNonceCommitment = CommitNonce(_pairingNonce)
            };
            if (collaboration) hello.Capabilities.Add(DirectCapability);
            await transport.SendAsync(new Envelope { HelloAck = hello }, token).ConfigureAwait(false);
        }
        else
        {
            var connectionId = ProtocolIds.Encode(Guid.CreateVersion7());
            var hello = new DeviceHello
            {
                    ConnectionId = connectionId, DeviceId = _localId, DeviceName = _localName,
                    Platform = LocalPlatform, OsVersion = Environment.OSVersion.Version.ToString(), AppVersion = AppVersion,
                    ProtocolMajor = 2, CertFingerprint = identity.Fingerprint, Nonce = _localNonce,
                    ConnectionKind = kind, SentAtUnixMs = Now,
                    PairingNonceCommitment = CommitNonce(_pairingNonce)
            };
            if (collaboration) hello.Capabilities.Add(DirectCapability);
            await transport.SendAsync(new Envelope { DeviceHello = hello }, token).ConfigureAwait(false);
            var ack = (await transport.ReceiveAsync(token).ConfigureAwait(false)).HelloAck
                ?? throw new PairingFailure(PairingOutcome.ProtocolError);
            _remote = new DeviceHello
            {
                ConnectionId = ack.ConnectionId, DeviceId = ack.DeviceId, DeviceName = ack.DeviceName,
                Platform = ack.Platform, AppVersion = ack.AppVersion, ProtocolMajor = ack.ProtocolMajor,
                ProtocolMinor = ack.ProtocolMinor, CertFingerprint = ack.CertFingerprint, Nonce = ack.Nonce,
                ConnectionKind = ack.ConnectionKind, PairingNonceCommitment = ack.PairingNonceCommitment
            };
            _remote.Capabilities.AddRange(ack.Capabilities);
            if (!_remote.ConnectionId.Equals(connectionId) || _remote.ConnectionKind != kind)
                throw new PairingFailure(PairingOutcome.ProtocolError);
            ValidateHello(_remote);
        }
    }

    private void ValidateHello(DeviceHello hello)
    {
        if ((hello.ConnectionKind != ConnectionKind.Interactive && (!collaboration || hello.ConnectionKind != ConnectionKind.Bulk))
            || hello.ProtocolMajor != 2 || hello.ProtocolMinor != 0
            || !IsV7(hello.ConnectionId) || hello.Nonce.Length != 32 || hello.Nonce.Equals(_localNonce)
            || hello.PairingNonceCommitment.Length != 32
            || hello.Platform is not (Platform.Windows or Platform.Macos)
            || hello.DeviceName != DiscoveryBeaconCodec.FitName(hello.DeviceName)
            || hello.AppVersion.Length > 64 || hello.AppVersion.Any(char.IsControl))
            throw new PairingFailure(PairingOutcome.ProtocolError);
        if (transport.Peer.Id == identity.Node.Id || !hello.DeviceId.Equals(ProtocolIds.Encode(transport.Peer.Id))
            || !hello.CertFingerprint.Equals(transport.Peer.Fingerprint))
            throw new PairingFailure(PairingOutcome.IdentityMismatch);
    }

    internal PairRequest ReadRequest(Envelope frame)
    {
        var request = frame.PairRequest ?? throw new PairingFailure(PairingOutcome.ProtocolError);
        if (_remote.ConnectionKind != ConnectionKind.Interactive || !IsV7(request.PairingId) || !frame.CorrelationId.Equals(request.PairingId)
            || !request.RequesterDeviceId.Equals(_remote.DeviceId) || request.RequesterDeviceName != _remote.DeviceName
            || request.RequesterPlatform != _remote.Platform || request.RequesterAppVersion != _remote.AppVersion
            || !request.RequesterCertFingerprint.Equals(_remote.CertFingerprint)
            || request.SasTtlS != TtlSeconds)
            throw new PairingFailure(PairingOutcome.ProtocolError);
        _pairingId = request.PairingId;
        CheckNonceDisclosure(request.RequesterNonce);
        return request;
    }

    internal Task SendRejectionAsync(PairRejectReason reason, CancellationToken token) =>
        WriteAsync(new Envelope
        {
            PairResponse = new PairResponse { PairingId = _pairingId, Accepted = false, RejectReason = reason, SentAtUnixMs = Now }
        }, token);

    internal async Task<PairingOutcome> RunAsync(bool inbound, PairRequest? request,
        Func<PairingPrompt, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        session.CancelAfter(TimeSpan.FromSeconds(TtlSeconds));
        var ct = session.Token;
        Task<Envelope>? pending = null;
        try
        {
            if (inbound)
            {
                _pairingId = request!.PairingId;
                ulong expiresAt = Now + TtlSeconds * 1000UL;
                pending = ReadAsync(ct);
                if (!await AskAsync(ask, CreatePrompt(null), pending, null, ct).ConfigureAwait(false))
                {
                    await SendRejectionAsync(PairRejectReason.PairRejectUserRejected, ct).ConfigureAwait(false);
                    return PairingOutcome.Rejected;
                }

                await WriteAsync(new Envelope
                {
                    PairResponse = new PairResponse
                    {
                        PairingId = _pairingId, ResponderDeviceId = _localId, ResponderCertFingerprint = identity.Fingerprint,
                        ResponderNonce = _pairingNonce, Accepted = true, ExpiresAtUnixMs = expiresAt, SentAtUnixMs = Now
                    }
                }, ct).ConfigureAwait(false);
            }
            else
            {
                _pairingId = ProtocolIds.Encode(Guid.CreateVersion7());
                await WriteAsync(new Envelope
                {
                    PairRequest = new PairRequest
                    {
                        PairingId = _pairingId, RequesterDeviceId = _localId, RequesterDeviceName = _localName,
                        RequesterPlatform = LocalPlatform, RequesterAppVersion = AppVersion,
                        RequesterCertFingerprint = identity.Fingerprint, RequesterNonce = _pairingNonce,
                        SasTtlS = TtlSeconds, SentAtUnixMs = Now
                    }
                }, ct).ConfigureAwait(false);
                var response = (await ReadAsync(ct).ConfigureAwait(false)).PairResponse
                    ?? throw new PairingFailure(PairingOutcome.ProtocolError);
                if (!response.PairingId.Equals(_pairingId)) throw new PairingFailure(PairingOutcome.ProtocolError);
                if (!response.Accepted)
                {
                    return response.RejectReason switch
                    {
                        PairRejectReason.PairRejectBusy => PairingOutcome.Busy,
                        PairRejectReason.PairRejectRateLimited => PairingOutcome.RateLimited,
                        _ => PairingOutcome.Rejected
                    };
                }
                if (!response.ResponderDeviceId.Equals(_remote.DeviceId)
                    || !response.ResponderCertFingerprint.Equals(_remote.CertFingerprint)
                    || response.ExpiresAtUnixMs == 0)
                    throw new PairingFailure(PairingOutcome.IdentityMismatch);
                CheckNonceDisclosure(response.ResponderNonce);
            }

            var (code, transcript) = BuildTranscript();
            var hash = ByteString.CopyFrom(SHA256.HashData(transcript));
            string digits = code.ToString("D6", CultureInfo.InvariantCulture);
            pending ??= ReadAsync(ct);
            if (!await AskAsync(ask, CreatePrompt(digits.Insert(3, " ")), pending,
                    frame => ValidateConfirm(frame, code, transcript, hash), ct).ConfigureAwait(false))
            {
                await CancelAsync(PairCancelReason.PairCancelUserCancelled, PairingOutcome.Cancelled).ConfigureAwait(false);
                return PairingOutcome.Cancelled;
            }

            ct.ThrowIfCancellationRequested();
            await WriteAsync(new Envelope
            {
                PairConfirm = new PairConfirm
                {
                    PairingId = _pairingId, DeviceId = _localId, Sas = code, TranscriptSha256 = hash,
                    Signature = identity.Sign(transcript), ConfirmedAtUnixMs = Now
                }
            }, ct).ConfigureAwait(false);
            ValidateConfirm(await pending.ConfigureAwait(false), code, transcript, hash);
            pending = null;

            ct.ThrowIfCancellationRequested();
            var peer = transport.Peer;
            try
            {
                savePeer(new TrustedPeer(peer.Id, _remote.DeviceName, _remote.Platform == Platform.Macos, _remote.AppVersion,
                    peer.FingerprintHex, peer.Certificate.ExportCertificatePem(), peer.Key.ExportSubjectPublicKeyInfoPem(),
                    endpoint.Address.ToString(), endpoint.Port));
            }
            catch (Exception error) { throw new PairingFailure(PairingOutcome.StorageError, error); }

            await WriteAsync(new Envelope
            {
                PairComplete = new PairComplete
                {
                    PairingId = _pairingId, DeviceId = _localId, PeerDeviceId = _remote.DeviceId, Sas = code,
                    LocalCertFingerprint = identity.Fingerprint, PeerCertFingerprint = _remote.CertFingerprint,
                    TranscriptSha256 = hash, CompletedAtUnixMs = Now
                }
            }, ct).ConfigureAwait(false);

            var complete = (await ReadAsync(ct).ConfigureAwait(false)).PairComplete
                ?? throw new PairingFailure(PairingOutcome.ProtocolError);
            if (!complete.PairingId.Equals(_pairingId) || !complete.DeviceId.Equals(_remote.DeviceId)
                || !complete.PeerDeviceId.Equals(_localId) || complete.Sas != code || !complete.TranscriptSha256.Equals(hash)
                || !complete.LocalCertFingerprint.Equals(_remote.CertFingerprint)
                || !complete.PeerCertFingerprint.Equals(identity.Fingerprint))
                throw new PairingFailure(PairingOutcome.ProtocolError);

            return PairingOutcome.Success;
        }
        catch (Exception error)
        {
            var outcome = PairingService.GetOutcome(error, token);
            if (error is not RemotePairingCancel)
            {
                var reason = outcome switch
                {
                    PairingOutcome.Cancelled => PairCancelReason.PairCancelUserCancelled,
                    PairingOutcome.TimedOut => PairCancelReason.PairCancelTimeout,
                    PairingOutcome.CodeMismatch => PairCancelReason.PairCancelSasMismatch,
                    PairingOutcome.IdentityMismatch => PairCancelReason.PairCancelCertFingerprintMismatch,
                    PairingOutcome.StorageError => PairCancelReason.PairCancelTrustWriteFailed,
                    _ => PairCancelReason.PairCancelProtocolError
                };
                if (outcome != PairingOutcome.NetworkError) await CancelAsync(reason, outcome).ConfigureAwait(false);
            }
            return outcome;
        }
        finally
        {
            session.Cancel();
            if (pending is not null)
            {
                try { await pending.ConfigureAwait(false); }
                catch (Exception) { /* The pairing result already describes the failure. */ }
            }
        }
    }

    private PairingPrompt CreatePrompt(string? code) => new(_remote.DeviceName, _remote.Platform == Platform.Macos,
        endpoint.Address.ToString(), PeerFingerprint, Convert.ToHexStringLower(identity.Fingerprint.Span), code);

    private static async Task<bool> AskAsync(Func<PairingPrompt, CancellationToken, Task<bool>> ask, PairingPrompt prompt,
        Task<Envelope> pending, Action<Envelope>? validateEarlyFrame, CancellationToken token)
    {
        using var promptLife = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var decision = ask(prompt, promptLife.Token).WaitAsync(promptLife.Token);
            if (await Task.WhenAny(decision, pending).ConfigureAwait(false) == pending)
            {
                var received = await pending.ConfigureAwait(false);
                if (validateEarlyFrame is null) throw new PairingFailure(PairingOutcome.ProtocolError);
                validateEarlyFrame(received);
            }
            return await decision.ConfigureAwait(false);
        }
        finally { promptLife.Cancel(); }
    }

    private void ValidateConfirm(Envelope frame, uint code, byte[] transcript, ByteString hash)
    {
        var confirm = frame.PairConfirm ?? throw new PairingFailure(PairingOutcome.ProtocolError);
        if (!confirm.PairingId.Equals(_pairingId) || !confirm.DeviceId.Equals(_remote.DeviceId)
            || confirm.Sas != code || !confirm.TranscriptSha256.Equals(hash) || confirm.Signature.Length != 64
            || !transport.Peer.Key.VerifyData(transcript, confirm.Signature.Span, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new PairingFailure(PairingOutcome.CodeMismatch);
    }

    private (uint Code, byte[] Transcript) BuildTranscript()
    {
        bool localIdFirst = _localId.Span.SequenceCompareTo(_remote.DeviceId.Span) < 0;
        bool localPinFirst = identity.Fingerprint.Span.SequenceCompareTo(_remote.CertFingerprint.Span) < 0;
        var shared = (localPinFirst ? identity.Fingerprint : _remote.CertFingerprint)
            .Concat(localPinFirst ? _remote.CertFingerprint : identity.Fingerprint)
            .Concat(localIdFirst ? _pairingNonce : _remotePairingNonce)
            .Concat(localIdFirst ? _remotePairingNonce : _pairingNonce)
            .Concat(localIdFirst ? _localId : _remote.DeviceId)
            .Concat(localIdFirst ? _remote.DeviceId : _localId)
            .ToArray();
        byte[] digest = SHA256.HashData("KeyLink-Pair-SAS-v1"u8.ToArray().Concat(shared).ToArray());
        uint code = BinaryPrimitives.ReadUInt32BigEndian(digest) % 1_000_000;
        byte[] sas = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(sas, code);
        return (code, "KeyLink-Pair-Confirm-v1"u8.ToArray().Concat(_pairingId).Concat(sas).Concat(shared).ToArray());
    }

    // Commit before either nonce is disclosed, so a peer cannot choose its
    // nonce after learning ours to search for a matching short code.
    private static ByteString CommitNonce(ByteString nonce) =>
        ByteString.CopyFrom(SHA256.HashData("KeyLink-Pair-Nonce-v1"u8.ToArray().Concat(nonce).ToArray()));

    private void CheckNonceDisclosure(ByteString nonce)
    {
        if (nonce.Length != 32 || nonce.Equals(_pairingNonce) || !CommitNonce(nonce).Equals(_remote.PairingNonceCommitment))
            throw new PairingFailure(PairingOutcome.CodeMismatch);
        _remotePairingNonce = nonce;
    }

    private Task WriteAsync(Envelope frame, CancellationToken token)
    {
        frame.CorrelationId = _pairingId;
        return transport.SendAsync(frame, token);
    }

    private async Task<Envelope> ReadAsync(CancellationToken token)
    {
        var frame = await transport.ReceiveAsync(token).ConfigureAwait(false);
        if (!frame.CorrelationId.Equals(_pairingId)) throw new PairingFailure(PairingOutcome.ProtocolError);
        if (frame.PairCancel is { } cancel)
        {
            if (!cancel.PairingId.Equals(_pairingId) || !cancel.DeviceId.Equals(_remote.DeviceId))
                throw new PairingFailure(PairingOutcome.ProtocolError);
            throw new RemotePairingCancel(cancel.Reason switch
            {
                PairCancelReason.PairCancelTimeout => PairingOutcome.TimedOut,
                PairCancelReason.PairCancelSasMismatch => PairingOutcome.CodeMismatch,
                PairCancelReason.PairCancelTrustWriteFailed => PairingOutcome.StorageError,
                PairCancelReason.PairCancelCertFingerprintMismatch => PairingOutcome.IdentityMismatch,
                _ => PairingOutcome.Cancelled
            });
        }
        return frame;
    }

    private async Task CancelAsync(PairCancelReason reason, PairingOutcome outcome)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await WriteAsync(new Envelope
            {
                PairCancel = new PairCancel
                {
                    PairingId = _pairingId, DeviceId = _localId, Reason = reason, CancelledAtUnixMs = Now,
                    ErrorCode = outcome switch
                    {
                        PairingOutcome.TimedOut => ErrorCode.PairingTimeout,
                        PairingOutcome.CodeMismatch => ErrorCode.PairingSasMismatch,
                        PairingOutcome.IdentityMismatch => ErrorCode.CertFingerprintMismatch,
                        PairingOutcome.StorageError => ErrorCode.InternalError,
                        PairingOutcome.ProtocolError => ErrorCode.MessageInvalid,
                        _ => ErrorCode.PairingRejected
                    }
                }
            }, limit.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* Cancellation is best effort once the connection fails. */ }
    }

    private static bool IsV7(ByteString value) => value.Length == 16
        && new Guid(value.Span, bigEndian: true) is { Version: 7 } id && (id.Variant & 0b1100) == 0b1000;

    private sealed class RemotePairingCancel(PairingOutcome outcome) : PairingFailure(outcome);
}
