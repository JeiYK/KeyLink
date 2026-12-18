using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Authentication;
using Google.Protobuf;
using KeyLink.Protocol.V2;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using PeerCertificate = KeyLink.Network.PairingIdentity.PeerCertificate;

namespace KeyLink.Network;

// Use the same TLS 1.3 implementation on Windows and macOS, independent of
// the TLS versions exposed by the operating system's SslStream provider.
internal sealed class PairingTransport(TcpClient client) : IDisposable
{
    private const int ControlLimit = 16 * 1024;
    private const int ClipboardLimit = 9 * 1024 * 1024;
    private const int HeaderLength = 12;
    private static readonly ProtocolName Alpn = ProtocolName.AsUtf8Encoding("keylink/2");
    private static readonly SignatureAndHashAlgorithm EcdsaP256 = SignatureAndHashAlgorithm.GetInstance(
        Org.BouncyCastle.Tls.HashAlgorithm.sha256, SignatureAlgorithm.ecdsa);
    private static readonly int[] CipherSuites =
        [CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_CHACHA20_POLY1305_SHA256];

    private readonly NetworkStream _stream = client.GetStream();
    private readonly SemaphoreSlim _engine = new(1);
    private Task _writeTail = Task.CompletedTask;
    private readonly byte[] _networkInput = new byte[16 * 1024];
    private TlsProtocol _tls = null!;
    private PeerCertificate? _peer;
    private ConnectionKind _mode;

    internal void EnterReady(ConnectionKind kind) => _mode = kind;

    private static byte ChannelFor(Envelope.BodyOneofCase body) => body switch
    {
        Envelope.BodyOneofCase.InputBatch or Envelope.BodyOneofCase.InputAck or Envelope.BodyOneofCase.InputNack => 2,
        Envelope.BodyOneofCase.ClipboardUpdate or Envelope.BodyOneofCase.ClipboardAck => 3,
        >= Envelope.BodyOneofCase.TransferOffer and <= Envelope.BodyOneofCase.TransferError => 4,
        _ => 1
    };

    private int Limit(byte channel) => (_mode, channel) switch
    {
        (ConnectionKind.Bulk, 3) => ClipboardLimit,
        (ConnectionKind.Bulk, 4) => 512 * 1024,
        (ConnectionKind.Interactive, 2) => ControlLimit,
        (_, 1) => ControlLimit,
        _ => 0
    };

    internal PeerCertificate Peer => _peer ?? throw new AuthenticationException("Peer certificate missing.");

    internal async Task AuthenticateAsync(PairingIdentity identity, bool inbound, CancellationToken token)
    {
        var crypto = new BcTlsCrypto(new SecureRandom());
        if (inbound)
        {
            var server = new TlsServerProtocol();
            _tls = server;
            server.Accept(new Server(crypto, identity, VerifyCertificate));
        }
        else
        {
            var outbound = new TlsClientProtocol();
            _tls = outbound;
            outbound.Connect(new Client(crypto, identity, VerifyCertificate));
        }

        await DrainOutput(token).ConfigureAwait(false);
        while (!_tls.IsConnected)
            await ReceiveRecordAsync(token).ConfigureAwait(false);

        _ = Peer;
    }

    internal async Task SendAsync(Envelope frame, CancellationToken token)
    {
        frame.ProtocolMajor = 2;
        frame.MessageId = (MessageType)frame.BodyCase;
        byte channel = ChannelFor(frame.BodyCase);
        int length = frame.CalculateSize();
        if (length <= 0 || length > Limit(channel)) throw new InvalidDataException("Frame exceeds the channel size limit.");
        byte[] body = frame.ToByteArray();

        var bytes = new byte[HeaderLength + body.Length];
        "KLY2"u8.CopyTo(bytes);
        bytes[5] = 1;
        bytes[6] = channel;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), body.Length);
        body.CopyTo(bytes, HeaderLength);

        for (int offset = 0; offset < bytes.Length; offset += 16 * 1024)
        {
            Task write;
            await _engine.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _tls.WriteApplicationData(bytes, offset, Math.Min(16 * 1024, bytes.Length - offset));
                write = DrainOutput(token);
            }
            finally { _engine.Release(); }
            await write.ConfigureAwait(false);
        }
    }

    internal async Task<Envelope> ReceiveAsync(CancellationToken token)
    {
        var header = new byte[HeaderLength];
        await ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        if (!header.AsSpan(0, 4).SequenceEqual("KLY2"u8) || header[4] != 0 || header[5] != 1
            || length <= 0 || length > Limit(header[6]))
            throw new InvalidDataException("Invalid frame header.");

        var body = new byte[length];
        await ReadExactlyAsync(body, token).ConfigureAwait(false);
        var frame = Envelope.Parser.WithDiscardUnknownFields(true).ParseFrom(body);
        if (frame.ProtocolMajor != 2 || frame.ProtocolMinor != 0 || frame.BodyCase == Envelope.BodyOneofCase.None
            || (int)frame.MessageId != (int)frame.BodyCase || ChannelFor(frame.BodyCase) != header[6])
            throw new InvalidDataException("Invalid envelope.");
        return frame;
    }

    private async Task ReadExactlyAsync(byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            await _engine.WaitAsync(token).ConfigureAwait(false);
            int read;
            try { read = _tls.ReadInput(buffer, offset, buffer.Length - offset); }
            finally { _engine.Release(); }

            if (read == 0)
                await ReceiveRecordAsync(token).ConfigureAwait(false);
            else
                offset += read;
        }
    }

    // Serialize TLS engine access and queue socket writes in record order. The
    // reader must be able to consume records while a socket write is pending.
    private async Task ReceiveRecordAsync(CancellationToken token)
    {
        int read = await _stream.ReadAsync(_networkInput, token).ConfigureAwait(false);
        if (read == 0) throw new EndOfStreamException();

        Task write;
        await _engine.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _tls.OfferInput(_networkInput, 0, read);
            write = DrainOutput(token);
            if (_tls.IsClosed) throw new EndOfStreamException();
        }
        finally { _engine.Release(); }
        if (_mode == ConnectionKind.Unspecified) await write.ConfigureAwait(false);
        else if (write.IsFaulted) await write.ConfigureAwait(false);
    }

    private Task DrainOutput(CancellationToken token)
    {
        int size = _tls.GetAvailableOutputBytes();
        if (size == 0) return Task.CompletedTask;
        var output = new byte[size];
        _tls.ReadOutput(output, 0, size);
        _writeTail = WriteAfterAsync(_writeTail, output, token);
        return _writeTail;
    }

    private async Task WriteAfterAsync(Task previous, byte[] output, CancellationToken token)
    {
        await previous.ConfigureAwait(false);
        await _stream.WriteAsync(output, token).ConfigureAwait(false);
    }

    private void VerifyCertificate(Certificate chain)
    {
        if (chain.Length != 1 || _peer is not null)
            throw new TlsFatalAlert(AlertDescription.bad_certificate);
        try
        {
            _peer = PeerCertificate.Parse(chain.GetCertificateAt(0).GetEncoded());
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException
            or System.Formats.Asn1.AsnContentException or Org.BouncyCastle.Security.GeneralSecurityException
            or IOException or ArgumentException or InvalidOperationException)
        {
            throw new TlsFatalAlert(AlertDescription.bad_certificate, error);
        }
    }

    public void Dispose()
    {
        _peer?.Dispose();
        _engine.Dispose();
    }

    private static TlsCredentialedSigner Credentials(TlsContext context, BcTlsCrypto crypto, PairingIdentity identity)
    {
        var cert = new Certificate([], [new CertificateEntry(crypto.CreateCertificate(identity.Certificate), null)]);
        return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(context), crypto, identity.TlsKey, cert, EcdsaP256);
    }

    private static void CheckProtocol(TlsContext context)
    {
        if (!Alpn.Equals(context.SecurityParameters.ApplicationProtocol))
            throw new TlsFatalAlert(AlertDescription.no_application_protocol);
    }

    private sealed class Client(BcTlsCrypto crypto, PairingIdentity identity, Action<Certificate> verify)
        : DefaultTlsClient(crypto), TlsAuthentication
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv13];
        protected override int[] GetSupportedCipherSuites() => CipherSuites;
        protected override IList<ProtocolName> GetProtocolNames() => [Alpn];
        public override TlsAuthentication GetAuthentication() => this;
        public TlsCredentials GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest request) =>
            Credentials(m_context, crypto, identity);
        public void NotifyServerCertificate(TlsServerCertificate certificate) => verify(certificate.Certificate);
        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            CheckProtocol(m_context);
        }
    }

    private sealed class Server(BcTlsCrypto crypto, PairingIdentity identity, Action<Certificate> verify)
        : DefaultTlsServer(crypto)
    {
        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv13];
        protected override int[] GetSupportedCipherSuites() => CipherSuites;
        protected override IList<ProtocolName> GetProtocolNames() => [Alpn];
        public override TlsCredentials GetCredentials() => Credentials(m_context, crypto, identity);
        public override Org.BouncyCastle.Tls.CertificateRequest GetCertificateRequest() => new([], [EcdsaP256], null, null);
        public override void NotifyClientCertificate(Certificate certificate) => verify(certificate);
        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            CheckProtocol(m_context);
        }
    }
}
