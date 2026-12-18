using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using KeyLink.Core;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;

namespace KeyLink.Network;

public sealed class PairingIdentity : IDisposable
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    private const string P256 = "1.2.840.10045.3.1.7";
    private const string SanOid = "2.5.29.17";
    private const int MaxCertificateBytes = 4096;
    private readonly ECDsa _key;

    public LocalNode Node { get; }
    internal byte[] Certificate { get; }
    internal AsymmetricKeyParameter TlsKey { get; }
    internal ByteString Fingerprint { get; }

    public static PairingIdentity Load(LocalNode node, Func<Func<byte[]>, byte[]> loadOrCreate)
    {
        byte[] secret = loadOrCreate(() => CreateSecret(node.Id));
        try { return new PairingIdentity(node, secret); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private PairingIdentity(LocalNode node, byte[] secret)
    {
        if (secret.Length <= 4) throw new CryptographicException("Invalid pairing credential.");
        int certLength = BinaryPrimitives.ReadInt32BigEndian(secret);
        if (certLength <= 0 || certLength > MaxCertificateBytes || certLength >= secret.Length - 4)
            throw new CryptographicException("Invalid pairing credential.");

        Node = node;
        Certificate = secret[4..(4 + certLength)];
        using var peer = PeerCertificate.Parse(Certificate);
        if (peer.Id != node.Id) throw new CryptographicException("The certificate belongs to another device.");
        Fingerprint = peer.Fingerprint;

        byte[] pkcs8 = secret[(4 + certLength)..];
        _key = ECDsa.Create();
        try
        {
            _key.ImportPkcs8PrivateKey(pkcs8, out int used);
            if (used != pkcs8.Length || !_key.ExportSubjectPublicKeyInfo().AsSpan()
                    .SequenceEqual(peer.Key.ExportSubjectPublicKeyInfo()))
                throw new CryptographicException("The private key does not match the pairing certificate.");
            TlsKey = PrivateKeyFactory.CreateKey(pkcs8);
        }
        catch { _key.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(pkcs8); }
    }

    private static byte[] CreateSecret(Guid id)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=keylink:{id:D}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri($"keylink://device/{id:D}"));
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(ServerAuth), new Oid(ClientAuth) }, false));

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        byte[] cert = certificate.RawData;
        byte[] pkcs8 = key.ExportPkcs8PrivateKey();
        try
        {
            byte[] secret = new byte[4 + cert.Length + pkcs8.Length];
            BinaryPrimitives.WriteInt32BigEndian(secret, cert.Length);
            cert.CopyTo(secret, 4);
            pkcs8.CopyTo(secret, 4 + cert.Length);
            return secret;
        }
        finally { CryptographicOperations.ZeroMemory(pkcs8); }
    }

    internal ByteString Sign(byte[] transcript)
    {
        lock (_key)
        {
            return ByteString.CopyFrom(_key.SignData(transcript, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
    }

    public void Dispose() => _key.Dispose();

    internal sealed class PeerCertificate : IDisposable
    {
        internal Guid Id { get; }
        internal X509Certificate2 Certificate { get; }
        internal ECDsa Key { get; }
        internal ByteString Fingerprint { get; }
        internal string FingerprintHex => Convert.ToHexStringLower(Fingerprint.Span);

        private PeerCertificate(Guid id, X509Certificate2 certificate, ECDsa key, byte[] encoded)
        {
            Id = id;
            Certificate = certificate;
            Key = key;
            Fingerprint = ByteString.CopyFrom(SHA256.HashData(encoded));
        }

        internal static PeerCertificate Parse(byte[] encoded)
        {
            if (encoded.Length is 0 or > MaxCertificateBytes)
                throw new CryptographicException("Invalid device certificate length.");

            var certificate = X509CertificateLoader.LoadCertificate(encoded);
            ECDsa? key = null;
            try
            {
                key = certificate.GetECDsaPublicKey();
                var now = DateTime.UtcNow;
                var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
                var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
                var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
                var purposes = eku?.EnhancedKeyUsages.Cast<Oid>().Select(oid => oid.Value).ToArray() ?? [];
                if (certificate.Version != 3 || key?.ExportParameters(false).Curve.Oid.Value != P256
                    || !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
                    || certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() < now
                    || constraints is null || constraints.CertificateAuthority
                    || usage is null || (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0
                    || !purposes.Contains(ServerAuth) || !purposes.Contains(ClientAuth))
                    throw new CryptographicException("Invalid device certificate.");

                var san = certificate.Extensions[SanOid] ?? throw new CryptographicException("Missing device certificate SAN.");
                var reader = new AsnReader(san.RawData, AsnEncodingRules.DER);
                var names = reader.ReadSequence();
                string uri = names.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6));
                names.ThrowIfNotEmpty();
                reader.ThrowIfNotEmpty();

                const string deviceUri = "keylink://device/";
                if (!uri.StartsWith(deviceUri, StringComparison.Ordinal)
                    || !Guid.TryParseExact(uri.AsSpan(deviceUri.Length), "D", out var id)
                    || id.Version is not (4 or 7) || (id.Variant & 0b1100) != 0b1000
                    || uri != $"{deviceUri}{id:D}" || certificate.SubjectName.Name != $"CN=keylink:{id:D}")
                    throw new CryptographicException("Invalid identity in the device certificate.");

                var parsed = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(encoded);
                parsed.Verify(parsed.GetPublicKey());
                return new PeerCertificate(id, certificate, key!, encoded);
            }
            catch
            {
                key?.Dispose();
                certificate.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Key.Dispose();
            Certificate.Dispose();
        }
    }
}
