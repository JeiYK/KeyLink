using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using KeyLink.Core;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

public enum DiscoveryStatus { Starting, Listening, NetworkUnavailable }

public sealed partial class UdpDiscoveryService : IAsyncDisposable
{
    public const int DefaultDiscoveryPort = 53535;
    public const int DefaultServicePort = 45870;
    internal static readonly IPAddress MulticastAddress = IPAddress.Parse("239.255.42.99");
    private readonly Socket _socket;
    private readonly DiscoveryBeacon _beacon;
    private volatile HashSet<IPAddress> _localAddresses;
    private readonly DiscoveryCache _cache;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private readonly object _refreshGate = new();
    private readonly HashSet<IPAddress> _memberships = [];
    private readonly Task _sendLoop;
    private readonly Task _receiveLoop;
    private bool _disposed;
    private volatile DiscoveryStatus _sendStatus;
    private volatile bool _receiveFailed;
    private long _rateLimitedPackets;

    public DiscoveryStatus Status => _receiveFailed ? DiscoveryStatus.NetworkUnavailable : _sendStatus;
    public long RateLimitedPackets => Interlocked.Read(ref _rateLimitedPackets);

    public UdpDiscoveryService(LocalNode local, int discoveryPort = DefaultDiscoveryPort, int servicePort = DefaultServicePort,
        IReadOnlyList<DiscoverySubnet>? subnets = null, bool pairingOpen = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(discoveryPort, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(discoveryPort, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(servicePort, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(servicePort, 65535);

        var platform = OperatingSystem.IsWindows() ? Platform.Windows : Platform.Macos;
        var nonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(16));
        _beacon = DiscoveryBeaconCodec.Create(local, nonce, platform, servicePort, pairingOpen);
        _cache = new DiscoveryCache(local.Id, nonce, TimeProvider.System);
        _subnetScan = CreateSubnetScan(subnets ?? []);
        _localAddresses = ReadInterfaceAddresses(out _);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows()) _socket.ExclusiveAddressUse = false;
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            _socket.EnableBroadcast = true;
            _socket.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch
        {
            _socket.Dispose();
            _refresh.Dispose();
            _subnetRefresh.Dispose();
            _stop.Dispose();
            throw;
        }

        _receiveLoop = Task.Run(() => ReceiveAsync(_stop.Token));
        _sendLoop = Task.Run(() => AdvertiseAsync(discoveryPort, _stop.Token));
        _subnetLoop = Task.Run(() => DiscoverSubnetsAsync(discoveryPort, _stop.Token));
    }

    public DiscoveredDevice[] Snapshot()
    {
        var nearby = _cache.Snapshot();
        return _subnetScan is { } scan
            ? nearby.Concat(scan.Cache.Snapshot()).DistinctBy(device => device.Id)
                .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ThenBy(device => device.Id).ToArray()
            : nearby;
    }

    public void RequestRefresh()
    {
        lock (_refreshGate)
        {
            if (_disposed) return;
            if (_refresh.CurrentCount == 0) _refresh.Release();
            if (_subnetRefresh.CurrentCount == 0) _subnetRefresh.Release();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => RequestRefresh();

    public async ValueTask DisposeAsync()
    {
        lock (_refreshGate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _stop.Cancel();
        try
        {
            await Task.WhenAll(_receiveLoop, _sendLoop, _subnetLoop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            _socket.Dispose();
            _stop.Dispose();
            _refresh.Dispose();
            _subnetRefresh.Dispose();
        }
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        var bytes = new byte[DiscoveryBeaconCodec.MaxDatagramBytes + 1];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult result;
            try
            {
                result = await _socket.ReceiveMessageFromAsync(bytes.AsMemory(), SocketFlags.None, any, cancellationToken)
                    .ConfigureAwait(false);
                _receiveFailed = false;
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
            {
                continue;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested) return;
                _receiveFailed = true;
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var endpoint = (IPEndPoint)result.RemoteEndPoint;
            var source = endpoint.Address;
            if (!_cache.AcceptPacket(source))
            {
                Interlocked.Increment(ref _rateLimitedPackets);
                continue;
            }

            if (DiscoveryProbe.IsRequest(bytes.AsSpan(0, result.ReceivedBytes)))
            {
                if (DiscoverySubnet.IsPrivateAddress(source)
                    && result.PacketInformation.Address is { } destination && _localAddresses.Contains(destination)
                    && DiscoveryProbe.CreateReply(bytes.AsSpan(0, result.ReceivedBytes), CurrentBeaconBytes()) is { } reply)
                {
                    await SendAsync(_socket, reply, endpoint, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (DiscoveryBeaconCodec.Parse(bytes.AsSpan(0, result.ReceivedBytes)) is { } beacon)
            {
                _cache.Record(beacon, source);
            }
        }
    }

    private async Task AdvertiseAsync(int port, CancellationToken cancellationToken)
    {
        var broadcast = new IPEndPoint(IPAddress.Broadcast, port);
        var multicast = new IPEndPoint(MulticastAddress, port);

        while (!cancellationToken.IsCancellationRequested)
        {
            _localAddresses = ReadInterfaceAddresses(out var addresses);
            UpdateMemberships(addresses);
            bool sent = false;
            byte[] bytes = CurrentBeaconBytes();
            foreach (IPAddress address in addresses)
            {
                try
                {
                    _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    sent |= await SendAsync(_socket, bytes, multicast, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // An interface can disappear between enumeration and the send.
                }
            }
            sent |= await SendAsync(_socket, bytes, broadcast, cancellationToken).ConfigureAwait(false);
            _sendStatus = sent ? DiscoveryStatus.Listening : DiscoveryStatus.NetworkUnavailable;
            await _refresh.WaitAsync(Random.Shared.Next(1800, 2201), cancellationToken).ConfigureAwait(false);
        }
    }

    private byte[] CurrentBeaconBytes()
    {
        var beacon = _beacon.Clone();
        beacon.SentAtUnixMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return beacon.ToByteArray();
    }

    private static async Task<bool> SendAsync(Socket socket, byte[] bytes, IPEndPoint destination, CancellationToken cancellationToken)
    {
        try
        {
            return await socket.SendToAsync(bytes.AsMemory(), SocketFlags.None, destination, cancellationToken).ConfigureAwait(false) == bytes.Length;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private void UpdateMemberships(HashSet<IPAddress> addresses)
    {
        foreach (IPAddress address in _memberships.Except(addresses).ToArray())
        {
            ChangeMembership(SocketOptionName.DropMembership, address);
            _memberships.Remove(address);
        }

        foreach (IPAddress address in addresses)
        {
            if (!_memberships.Contains(address) && ChangeMembership(SocketOptionName.AddMembership, address))
            {
                _memberships.Add(address);
            }
        }
    }

    private bool ChangeMembership(SocketOptionName operation, IPAddress address)
    {
        try
        {
            _socket.SetSocketOption(SocketOptionLevel.IP, operation, new MulticastOption(MulticastAddress, address));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static HashSet<IPAddress> ReadInterfaceAddresses(out HashSet<IPAddress> multicast)
    {
        multicast = [];
        var local = new HashSet<IPAddress>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var info in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (info.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    local.Add(info.Address);
                    if (adapter.SupportsMulticast) multicast.Add(info.Address);
                }
            }
        }
        catch (NetworkInformationException) { }
        return local;
    }
}
