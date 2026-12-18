using KeyLink.Storage.Secrets;

namespace KeyLink.Storage;

public static class PairingKeyStore
{
    public static byte[] LoadOrCreate(string databasePath, Guid deviceId, Func<byte[]> create)
    {
        if (OperatingSystem.IsWindows())
            return WindowsPairingKeys.LoadOrCreate(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, deviceId, create);
        if (OperatingSystem.IsMacOS()) return MacPairingKeys.LoadOrCreate(deviceId, create);
        throw new PlatformNotSupportedException("A system credential store is required for device pairing.");
    }
}
