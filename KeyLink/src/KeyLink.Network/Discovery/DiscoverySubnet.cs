using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace KeyLink.Network;

public sealed record DiscoverySubnet
{
    public const int MaxSubnets = 8;
    public const int MaxHosts = 2048;
    private readonly uint _network;
    private readonly uint _size;

    private DiscoverySubnet(uint network, int prefix)
    {
        _network = network;
        _size = 1u << (32 - prefix);
        Cidr = $"{ToAddress(_network)}/{prefix}";
    }

    public string Cidr { get; }

    public static bool TryParse(string? text, [NotNullWhen(true)] out DiscoverySubnet? subnet)
    {
        subnet = null;
        if (text?.Trim().Split('/') is not [var address, var length]
            || length.Length != 2 || !length.All(char.IsAsciiDigit)
            || !int.TryParse(length, out int prefix) || prefix is < 22 or > 32)
            return false;

        string[] octets = address.Split('.');
        if (octets.Length != 4) return false;
        uint value = 0;
        foreach (string octet in octets)
        {
            if (octet.Length is < 1 or > 3 || !octet.All(char.IsAsciiDigit) || !byte.TryParse(octet, out byte part))
                return false;
            value = (value << 8) | part;
        }

        uint mask = uint.MaxValue << (32 - prefix);
        uint network = value & mask;
        if (!IsPrivateAddress(network)) return false;
        subnet = new DiscoverySubnet(network, prefix);
        return true;
    }

    internal static bool IsPrivateAddress(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    private static bool IsPrivateAddress(uint address) =>
        (address >> 24) == 10 || (address >> 20) == 0xAC1 || (address >> 16) == 0xC0A8;

    public static int CountHosts(IEnumerable<DiscoverySubnet> subnets) =>
        subnets.SelectMany(subnet => subnet.HostNumbers()).Distinct().Take(MaxHosts + 1).Count();

    internal IEnumerable<uint> HostNumbers()
    {
        for (uint host = FirstHost; host <= LastHost; host++) yield return host;
    }

    private uint FirstHost => _size <= 2 ? _network : _network + 1;
    private uint LastHost => _network + _size - (_size <= 2 ? 1u : 2u);

    internal static IPAddress ToAddress(uint host) =>
        new(new byte[] { (byte)(host >> 24), (byte)(host >> 16), (byte)(host >> 8), (byte)host });
}
