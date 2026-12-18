using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

internal static class TlsCheck
{
    public static async Task RunAsync()
    {
        using var serverIdentity = CreateIdentity("KeyLink test listener");
        using var clientIdentity = CreateIdentity("KeyLink test peer");
        using var otherIdentity = CreateIdentity("Unrecognized test peer");
        await CheckConnectionAsync(serverIdentity, clientIdentity, clientIdentity, expectSuccess: true);
        await CheckConnectionAsync(serverIdentity, otherIdentity, clientIdentity, expectSuccess: false);
        Console.WriteLine("PASS: loopback mutual TLS, authorized peer round trip, unknown certificate rejected.");
    }

    private static async Task CheckConnectionAsync(
        X509Certificate2 serverIdentity, X509Certificate2 presentedIdentity,
        X509Certificate2 expectedClient, bool expectSuccess)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accept = listener.AcceptTcpClientAsync(token);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await accept;
        bool PinsMatch(X509Certificate? peer, X509Certificate2 expected) =>
            peer is not null && CryptographicOperations.FixedTimeEquals(
                peer.GetCertHash(HashAlgorithmName.SHA256), expected.GetCertHash(HashAlgorithmName.SHA256));

        using var inbound = new SslStream(server.GetStream(), false, (_, peer, _, _) => PinsMatch(peer, expectedClient));
        using var outbound = new SslStream(client.GetStream(), false, (_, peer, _, _) => PinsMatch(peer, serverIdentity));
        var serverHandshake = inbound.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = serverIdentity,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, token);
        var clientHandshake = outbound.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ClientCertificates = [presentedIdentity],
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, token);
        try
        {
            await Task.WhenAll(serverHandshake, clientHandshake);
        }
        catch (Exception) when (!expectSuccess && serverHandshake.Exception?.GetBaseException() is AuthenticationException)
        {
            return;
        }
        if (!expectSuccess || !inbound.IsMutuallyAuthenticated || !outbound.IsMutuallyAuthenticated)
        {
            throw new InvalidOperationException("Unexpected mutual TLS authentication result.");
        }

        await outbound.WriteAsync(new byte[] { 42 }, token);
        var received = new byte[1];
        await inbound.ReadExactlyAsync(received, token);
        if (received[0] != 42)
        {
            throw new InvalidOperationException("Unexpected loopback payload.");
        }
    }

    private static X509Certificate2 CreateIdentity(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        // Schannel needs a provider-backed private key.
        using (certificate)
        {
            byte[] pfx = certificate.Export(X509ContentType.Pfx);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
    }
}
