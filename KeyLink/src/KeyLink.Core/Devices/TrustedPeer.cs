namespace KeyLink.Core;

public sealed record TrustedPeer(
    Guid Id, string Name, bool IsMac, string AppVersion, string Fingerprint,
    string CertificatePem, string PublicKeyPem, string? Address, int? Port,
    bool AllowInput = true, bool AllowClipboard = true, bool AllowFiles = true,
    bool AutoAcceptFiles = false, bool IsRevoked = false);
