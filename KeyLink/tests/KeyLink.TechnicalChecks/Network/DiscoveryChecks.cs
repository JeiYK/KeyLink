using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Network;
using KeyLink.Protocol.V2;

internal static class DiscoveryChecks
{
    internal static async Task RunAsync()
    {
        CheckWireFormat();
        CheckCache();
        CheckSubnets();
        await CheckLoopbackAsync();
        Console.WriteLine("PASS: discovery protobuf, validation, source limits, stale expiry, and UDP loopback.");
    }

    private static void CheckSubnets()
    {
        var subnet = ParseSubnet("192.168.2.76/24");
        Require(subnet.Cidr == "192.168.2.0/24" && DiscoverySubnet.CountHosts([subnet]) == 254
            && DiscoverySubnet.CountHosts([subnet, ParseSubnet("192.168.2.76/32")]) == 254,
            "Subnets must normalize host bits, exclude reserved endpoints and deduplicate targets.");
        Require(DiscoverySubnet.CountHosts([ParseSubnet("10.8.0.0/31")]) == 2
            && DiscoverySubnet.CountHosts([ParseSubnet("172.16.16.0/22"), ParseSubnet("172.16.20.0/22"),
                ParseSubnet("172.16.24.0/22")]) > DiscoverySubnet.MaxHosts, "Small networks and the total target limit must be recognized.");
        foreach (var invalid in new[] { "192.168.2.0/20", "8.8.8.8/32", "127.0.0.1/32", "192.168.999.1/24", "192.168.2/24" })
            Require(!DiscoverySubnet.TryParse(invalid, out _), $"Unsupported subnet was accepted: {invalid}.");

        var request = DiscoveryProbe.CreateRequest();
        var reply = DiscoveryProbe.CreateReply(request, MakeBeacon(new LocalNode(Guid.CreateVersion7(), new string('设', 21))).ToByteArray());
        Require(DiscoveryProbe.IsRequest(request) && reply is not null && reply.Length <= request.Length
            && DiscoveryBeaconCodec.Parse(DiscoveryProbe.ReadReply(reply, request)) is not null
            && DiscoveryProbe.ReadReply(reply, DiscoveryProbe.CreateRequest()).IsEmpty, "Only a matching probe may be accepted.");
    }

    private static void CheckWireFormat()
    {
        var id = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
        var node = new LocalNode(id, new string('设', 20) + "😀X");
        var beacon = MakeBeacon(node);
        Require(beacon.DeviceId.Span.SequenceEqual(Convert.FromHexString("00112233445546778899AABBCCDDEEFF")),
            "Discovery IDs must use RFC network byte order.");
        Require(Encoding.UTF8.GetByteCount(beacon.DeviceName) == 64 && beacon.DeviceName.EndsWith("😀"),
            "Names must be truncated at a UTF-8 character boundary.");

        byte[] wire = [.. beacon.ToByteArray(), 0xA0, 0x06, 0x01];
        Require(DiscoveryBeaconCodec.Parse(wire)?.DeviceName == beacon.DeviceName,
            "Unknown protobuf fields must be accepted.");
        Require(DiscoveryBeaconCodec.Parse([0x08, 0x80]) is null, "Truncated protobuf must be discarded.");
        Require(DiscoveryBeaconCodec.Parse(new byte[1201]) is null, "Datagrams over 1200 bytes must be discarded.");
        beacon.ProtocolMajor = 1;
        Require(DiscoveryBeaconCodec.Parse(beacon.ToByteArray()) is null, "Incompatible protocols must be discarded.");
        beacon.ProtocolMajor = 2;
        beacon.ServicePort = 65536;
        Require(DiscoveryBeaconCodec.Parse(beacon.ToByteArray()) is null, "Invalid TCP ports must be discarded.");
        beacon.ServicePort = 45870;
        beacon.DeviceName = new string('设', 22);
        Require(DiscoveryBeaconCodec.Parse(beacon.ToByteArray()) is null, "Names over 64 UTF-8 bytes must be discarded.");
    }

    private static void CheckCache()
    {
        var clock = new TestClock();
        var local = new LocalNode(Guid.CreateVersion7(), "Local");
        var remote = new LocalNode(Guid.CreateVersion7(), "Remote");
        ByteString nonce = MakeNonce();
        var cache = new DiscoveryCache(local.Id, nonce, clock);
        var source = IPAddress.Parse("192.0.2.10");
        var otherSource = IPAddress.Parse("192.0.2.11");
        var beacon = MakeBeacon(remote);
        cache.Record(MakeBeacon(local), source);
        var ownInstance = beacon.Clone();
        ownInstance.InstanceNonce = nonce;
        cache.Record(ownInstance, source);
        Require(cache.Snapshot().Length == 0, "Local identity or instance nonce must suppress the datagram.");

        cache.Record(beacon, source);
        Require(cache.Snapshot() is [{ Address: var firstAddress }] && firstAddress.Equals(source),
            "Discovery address must come from the UDP packet.");
        beacon.SentAtUnixMs++;
        beacon.DeviceName = "Updated";
        cache.Record(beacon, otherSource);
        Require(cache.Snapshot() is [{ Name: "Updated", Address: var updatedAddress }] && updatedAddress.Equals(otherSource),
            "Newer information must replace the same device instead of duplicating it.");
        clock.Advance(7000);
        cache.Record(beacon, source);
        beacon.SentAtUnixMs--;
        cache.Record(beacon, source);
        clock.Advance(1000);
        Require(cache.Snapshot().Length == 0, "Duplicate and stale packets must not extend the eight-second lifetime.");

        for (int i = 0; i < 20; i++) Require(cache.AcceptPacket(source), "The first 20 packets per source must be accepted.");
        Require(!cache.AcceptPacket(source) && cache.AcceptPacket(otherSource), "Rate limiting must be scoped to the source IP.");
        clock.Advance(1000);
        Require(cache.AcceptPacket(source), "The UDP rate limit must reset after one second.");
    }

    private static async Task CheckLoopbackAsync()
    {
        int port = FindAvailablePort();
        var local = new LocalNode(Guid.CreateVersion7(), "Local Check");
        var remote = new LocalNode(Guid.CreateVersion7(), "Remote Check");
        await using var service = new UdpDiscoveryService(local, port);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);
        await client.SendToAsync(new byte[1400], endpoint);
        await client.SendToAsync(MakeBeacon(local).ToByteArray(), endpoint);
        await client.SendToAsync(MakeBeacon(remote).ToByteArray(), endpoint);
        await WaitUntilAsync(() => service.Snapshot().Any(device => device.Id == remote.Id), 3000);
        Require(service.Snapshot() is [{ Id: var id, Address: var source, PairingOpen: false }]
            && id == remote.Id && source.Equals(IPAddress.Loopback),
            "The listener must continue after oversized input and ignore its own IDs.");
    }

    internal static async Task RunLanAsync()
    {
        int port = FindAvailablePort();
        var left = new LocalNode(Guid.CreateVersion7(), "KeyLink Discovery Check A");
        var right = new LocalNode(Guid.CreateVersion7(), "KeyLink Discovery Check B");
        await using var a = new UdpDiscoveryService(left, port);
        await using (var b = new UdpDiscoveryService(right, port))
        {
            a.RequestRefresh();
            b.RequestRefresh();
            await WaitUntilAsync(() => a.Snapshot().Any(device => device.Id == right.Id)
                && b.Snapshot().Any(device => device.Id == left.Id), 6000);
        }

        await WaitUntilAsync(() => a.Snapshot().All(device => device.Id != right.Id), 9500);
        Console.WriteLine("PASS: two local instances discovered each other over IPv4 LAN discovery, then removed the stopped instance.");
    }

    internal static async Task RunSubnetAsync()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(item => item.Address).First(DiscoverySubnet.IsPrivateAddress);
        var local = new LocalNode(Guid.CreateVersion7(), "Subnet check");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        int servicePort = FindAvailablePort();
        await using var service = new UdpDiscoveryService(local, servicePort);
        using (var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            client.Bind(new IPEndPoint(address, 0));
            byte[] request = DiscoveryProbe.CreateRequest();
            await client.SendToAsync(request, SocketFlags.None, new IPEndPoint(address, servicePort), timeout.Token);
            var reply = new byte[DiscoveryProbe.RequestSize];
            var received = await client.ReceiveFromAsync(reply.AsMemory(), new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            Require(DiscoveryBeaconCodec.Parse(DiscoveryProbe.ReadReply(reply.AsSpan(0, received.ReceivedBytes), request))
                is { DeviceName: "Subnet check" }, "A KeyLink instance must reply even with an empty subnet list.");
        }

        int port = FindAvailablePort();
        await using var searcher = new UdpDiscoveryService(local, port);
        using var responder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) responder.ExclusiveAddressUse = false;
        responder.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        responder.Bind(new IPEndPoint(address, port));

        searcher.SetSubnets([ParseSubnet($"{address}/32")]);
        var bytes = new byte[DiscoveryProbe.RequestSize + 1];
        SocketReceiveFromResult result;
        do
        {
            result = await responder.ReceiveFromAsync(bytes.AsMemory(), new IPEndPoint(IPAddress.Any, 0), timeout.Token);
        }
        while (!DiscoveryProbe.IsRequest(bytes.AsSpan(0, result.ReceivedBytes)));
        var remote = new LocalNode(Guid.CreateVersion7(), "Subnet responder");
        byte[] beacon = MakeBeacon(remote).ToByteArray();
        byte[] wrongReply = DiscoveryProbe.CreateReply(DiscoveryProbe.CreateRequest(), beacon)!;
        await responder.SendToAsync(wrongReply, SocketFlags.None, result.RemoteEndPoint, timeout.Token);
        await Task.Delay(120, timeout.Token);
        Require(searcher.Snapshot().All(device => device.Id != remote.Id), "A mismatched token must not populate the list.");
        byte[] correctReply = DiscoveryProbe.CreateReply(bytes, beacon)!;
        await responder.SendToAsync(correctReply, SocketFlags.None, result.RemoteEndPoint, timeout.Token);
        await WaitUntilAsync(() => searcher.Snapshot().Any(device => device.Id == remote.Id && device.Address.Equals(address)), 3000);
        searcher.SetSubnets([]);
        Require(searcher.Snapshot().All(device => device.Id != remote.Id), "Removing the subnet must clear its results.");
        Console.WriteLine("PASS: configured unicast search, reply validation, source address, and subnet removal.");
    }

    private static DiscoverySubnet ParseSubnet(string cidr) => DiscoverySubnet.TryParse(cidr, out var subnet)
        ? subnet : throw new InvalidOperationException($"Invalid test subnet: {cidr}.");

    private static int FindAvailablePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static DiscoveryBeacon MakeBeacon(LocalNode node)
    {
        var beacon = DiscoveryBeaconCodec.Create(node, MakeNonce(), Platform.Windows, UdpDiscoveryService.DefaultServicePort);
        beacon.SentAtUnixMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return beacon;
    }

    private static ByteString MakeNonce() => ByteString.CopyFrom(Guid.NewGuid().ToByteArray());

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        while (!condition()) await Task.Delay(30, timeout.Token);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _milliseconds;
        internal void Advance(int milliseconds) => _milliseconds += milliseconds;
    }
}
