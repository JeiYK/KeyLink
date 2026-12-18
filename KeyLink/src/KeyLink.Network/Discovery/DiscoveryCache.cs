using System.Net;
using Google.Protobuf;
using KeyLink.Protocol.V2;

namespace KeyLink.Network;

internal sealed class DiscoveryCache(Guid localId, ByteString localNonce, TimeProvider clock,
    int lifetimeSeconds = DiscoveryBeaconCodec.LifetimeSeconds)
{
    private readonly TimeSpan _lifetime = TimeSpan.FromSeconds(lifetimeSeconds);
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(1);
    private const int MaxDevices = 256;
    private const int MaxSources = 1024;
    private const int RateLimit = 20;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _devices = [];
    private readonly Dictionary<IPAddress, RateEntry> _sources = [];

    private sealed record Entry(DiscoveredDevice Device, ulong SentAt, long ReceivedAt);
    private readonly record struct RateEntry(long StartedAt, int Count);

    internal bool AcceptPacket(IPAddress address)
    {
        lock (_gate)
        {
            long now = clock.GetTimestamp();
            if (_sources.TryGetValue(address, out var rate) && clock.GetElapsedTime(rate.StartedAt, now) < RateWindow)
            {
                if (rate.Count >= RateLimit) return false;
                _sources[address] = rate with { Count = rate.Count + 1 };
                return true;
            }

            if (_sources.Count >= MaxSources)
            {
                foreach (var source in _sources.ToArray())
                {
                    if (clock.GetElapsedTime(source.Value.StartedAt, now) >= RateWindow) _sources.Remove(source.Key);
                }
                if (_sources.Count >= MaxSources) return false;
            }

            _sources[address] = new RateEntry(now, 1);
            return true;
        }
    }

    internal void Record(DiscoveryBeacon beacon, IPAddress address)
    {
        var id = new Guid(beacon.DeviceId.Span, bigEndian: true);
        if (id == Guid.Empty || id == localId || beacon.InstanceNonce.Equals(localNonce)) return;

        lock (_gate)
        {
            long now = clock.GetTimestamp();
            if (_devices.TryGetValue(id, out var previous) && clock.GetElapsedTime(previous.ReceivedAt, now) < _lifetime)
            {
                if (beacon.SentAtUnixMs <= previous.SentAt) return;
            }
            else if (_devices.Count >= MaxDevices)
            {
                RemoveExpired(now);
                if (_devices.Count >= MaxDevices) return;
            }

            var device = new DiscoveredDevice(id, beacon.DeviceName, beacon.Platform, address, (int)beacon.ServicePort, beacon.PairingOpen);
            _devices[id] = new Entry(device, beacon.SentAtUnixMs, now);
        }
    }

    internal DiscoveredDevice[] Snapshot()
    {
        lock (_gate)
        {
            RemoveExpired(clock.GetTimestamp());
            return _devices.Values.Select(entry => entry.Device)
                .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(device => device.Id)
                .ToArray();
        }
    }

    private void RemoveExpired(long now)
    {
        foreach (var entry in _devices.ToArray())
        {
            if (clock.GetElapsedTime(entry.Value.ReceivedAt, now) >= _lifetime) _devices.Remove(entry.Key);
        }
    }
}
