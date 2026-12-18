using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace KeyLink.Storage.Secrets;

internal static class MacPairingKeys
{
    [SupportedOSPlatform("macos")]
    internal static byte[] LoadOrCreate(Guid deviceId, Func<byte[]> create)
    {
        byte[] service = "KeyLink device pairing"u8.ToArray();
        byte[] account = System.Text.Encoding.UTF8.GetBytes(deviceId.ToString("D"));
        const int itemNotFound = -25300;
        const int duplicateItem = -25299;

        byte[]? Read()
        {
            int result = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service,
                (uint)account.Length, account, out uint length, out IntPtr data, IntPtr.Zero);
            if (result == itemNotFound) return null;
            if (result != 0) throw new CryptographicException($"Keychain read failed ({result}).");
            try
            {
                if (length is 0 or > 8192) throw new CryptographicException("Invalid pairing credential length.");
                var secret = new byte[length];
                Marshal.Copy(data, secret, 0, secret.Length);
                return secret;
            }
            finally { SecKeychainItemFreeContent(IntPtr.Zero, data); }
        }

        if (Read() is { } existing) return existing;
        byte[] generated = create();
        try
        {
            int result = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service,
                (uint)account.Length, account, (uint)generated.Length, generated, IntPtr.Zero);
            if (result == 0) return generated;
            if (result == duplicateItem && Read() is { } concurrent)
            {
                CryptographicOperations.ZeroMemory(generated);
                return concurrent;
            }
            throw new CryptographicException($"Keychain write failed ({result}).");
        }
        catch
        {
            CryptographicOperations.ZeroMemory(generated);
            throw;
        }
    }

    private const string SecurityFramework = "/System/Library/Frameworks/Security.framework/Security";

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength,
        byte[] serviceName, uint accountNameLength, byte[] accountName, out uint passwordLength,
        out IntPtr passwordData, IntPtr itemRef);

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength,
        byte[] serviceName, uint accountNameLength, byte[] accountName, uint passwordLength,
        byte[] passwordData, IntPtr itemRef);

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);
}
