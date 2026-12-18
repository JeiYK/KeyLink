using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace KeyLink.Storage.Secrets;

internal static class WindowsPairingKeys
{
    [SupportedOSPlatform("windows")]
    internal static byte[] LoadOrCreate(string directory, Guid deviceId, Func<byte[]> create)
    {
        string path = Path.Combine(directory, $"pairing-{deviceId:D}.key");
        byte[] entropy = deviceId.ToByteArray(bigEndian: true);
        if (File.Exists(path))
            return ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);

        byte[] secret = create();
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] encrypted = ProtectedData.Protect(secret, entropy, DataProtectionScope.CurrentUser);
            using (var destination = new FileStream(temporary, FileMode.CreateNew))
            {
                destination.Write(encrypted);
                destination.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, path);
                return secret;
            }
            catch (IOException) when (File.Exists(path))
            {
                CryptographicOperations.ZeroMemory(secret);
                return ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            }
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
