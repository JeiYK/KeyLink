using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace KeyLink.Network;

public sealed partial class UdpDiscoveryService
{
    private const int SubnetLifetimeSeconds = 65;
    private const int ProbeBatchSize = 16;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SubnetInterval = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _subnetRefresh = new(0, 1);
    private readonly Task _subnetLoop;
    private volatile SubnetScan? _subnetScan;
    private volatile bool _isSearchingSubnets;

    private sealed record SubnetScan(IPAddress[] Targets, DiscoveryCache Cache);

    public bool IsSearchingSubnets => _isSearchingSubnets;

    public void SetSubnets(IReadOnlyList<DiscoverySubnet> subnets)
    {
        _subnetScan = CreateSubnetScan(subnets);
        RequestRefresh();
    }

    private SubnetScan? CreateSubnetScan(IReadOnlyList<DiscoverySubnet> subnets)
    {
        if (subnets.Count == 0) return null;
        if (subnets.Count > DiscoverySubnet.MaxSubnets || DiscoverySubnet.CountHosts(subnets) > DiscoverySubnet.MaxHosts)
            throw new ArgumentException("Too many discovery subnets or target addresses.", nameof(subnets));

        var targets = subnets.SelectMany(subnet => subnet.HostNumbers()).Distinct().Select(DiscoverySubnet.ToAddress).ToArray();
        var cache = new DiscoveryCache(new Guid(_beacon.DeviceId.Span, bigEndian: true), _beacon.InstanceNonce,
            TimeProvider.System, SubnetLifetimeSeconds);
        return new SubnetScan(targets, cache);
    }

    private async Task DiscoverSubnetsAsync(int port, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // A queued refresh is satisfied by the round about to start.
            _subnetRefresh.Wait(0);
            if (_subnetScan is not { } scan)
            {
                await _subnetRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            _isSearchingSubnets = true;
            try
            {
                await ProbeSubnetsAsync(scan, port, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // A temporary routing or socket failure will be retried on the next round.
            }
            finally
            {
                _isSearchingSubnets = false;
            }
            // Coalesce repeated clicks and keep a minimum gap between scan rounds.
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            await _subnetRefresh.WaitAsync(SubnetInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProbeSubnetsAsync(SubnetScan scan, int port, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        byte[] request = DiscoveryProbe.CreateRequest();
        var probed = new ConcurrentDictionary<IPAddress, byte>();
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receive = ReceiveProbeRepliesAsync(socket, scan.Cache, probed, request, port, round.Token);
        try
        {
            foreach (var batch in scan.Targets.Chunk(ProbeBatchSize))
            {
                if (!ReferenceEquals(_subnetScan, scan)) return;
                foreach (IPAddress address in batch)
                {
                    probed.TryAdd(address, 0);
                    if (!await SendAsync(socket, request, new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false))
                        probed.TryRemove(address, out _);
                }
                await Task.Delay(BatchInterval, cancellationToken).ConfigureAwait(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            round.Cancel();
            try { await receive.ConfigureAwait(false); }
            catch (OperationCanceledException) when (round.IsCancellationRequested) { }
        }
    }

    private static async Task ReceiveProbeRepliesAsync(Socket socket, DiscoveryCache cache,
        ConcurrentDictionary<IPAddress, byte> probed, byte[] request, int port, CancellationToken cancellationToken)
    {
        var bytes = new byte[DiscoveryProbe.RequestSize + 1];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(bytes.AsMemory(), SocketFlags.None, any, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
            {
                continue;
            }

            var endpoint = (IPEndPoint)result.RemoteEndPoint;
            if (endpoint.Port != port || !probed.ContainsKey(endpoint.Address) || !cache.AcceptPacket(endpoint.Address))
                continue;
            if (DiscoveryBeaconCodec.Parse(DiscoveryProbe.ReadReply(bytes.AsSpan(0, result.ReceivedBytes), request)) is { } beacon
                && probed.TryRemove(endpoint.Address, out _))
            {
                cache.Record(beacon, endpoint.Address);
            }
        }
    }
}
