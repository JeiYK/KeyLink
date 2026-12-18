using System.Net;
using System.Text;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public sealed record DiscoveredDevice(Guid Id, string Name, Platform Platform, IPAddress Address, int Port, bool PairingOpen);

internal static class DiscoveryBeaconCodec
{
    internal const int MaxDatagramBytes = 1200;
    private const int MaxNameBytes = 64;
    private const uint ProtocolMajor = 2;
    private const uint DiscoveryVersion = 1;
    internal const int LifetimeSeconds = 8;

    internal static DiscoveryBeacon Create(LocalNode local, ByteString instance, Platform platform, int servicePort,
        bool pairingOpen = false) => new()
    {
        DiscoveryVersion = DiscoveryVersion,
        DeviceId = ProtocolIds.Encode(local.Id),
        DeviceName = FitName(local.Name),
        Platform = platform,
        OsVersion = Environment.OSVersion.Version.ToString(),
        AppVersion = typeof(DiscoveryBeaconCodec).Assembly.GetName().Version?.ToString() ?? string.Empty,
        ServicePort = (uint)servicePort,
        ProtocolMajor = ProtocolMajor,
        TtlS = LifetimeSeconds,
        PairingOpen = pairingOpen,
        InstanceNonce = instance
    };

    internal static DiscoveryBeacon? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxDatagramBytes) return null;

        DiscoveryBeacon beacon;
        try
        {
            beacon = DiscoveryBeacon.Parser.WithDiscardUnknownFields(true).ParseFrom(bytes);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }

        if (beacon.DiscoveryVersion != DiscoveryVersion || beacon.ProtocolMajor != ProtocolMajor
            || beacon.DeviceId.Length != 16 || beacon.InstanceNonce.Length != 16
            || beacon.TtlS != LifetimeSeconds || beacon.SentAtUnixMs == 0
            || beacon.ServicePort is < 1024 or > 65535
            || beacon.Platform is not (Platform.Windows or Platform.Macos)
            || string.IsNullOrWhiteSpace(beacon.DeviceName) || beacon.DeviceName.Any(char.IsControl)
            || Encoding.UTF8.GetByteCount(beacon.DeviceName) > MaxNameBytes)
        {
            return null;
        }

        return beacon;
    }

    internal static string FitName(string name)
    {
        var result = new StringBuilder();
        int bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxNameBytes) break;
            result.Append(rune.ToString());
        }
        string fitted = result.ToString().Trim();
        return fitted.Length == 0 ? "KeyLink" : fitted;
    }
}
