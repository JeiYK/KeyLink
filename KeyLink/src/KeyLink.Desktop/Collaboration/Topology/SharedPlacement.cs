using KeyLink.Protocol.V2;

namespace KeyLink.Desktop.Collaboration.Topology;

internal sealed record SharedPlacement(int X, int Y, ulong Revision, Guid Editor)
{
    public TopologyUpdateRequest Write(Guid peer)
    {
        var origin = ProtocolIds.Encode(Editor);
        var layout = new TopologyLayout { Revision = Revision, UpdatedBy = origin };
        layout.Placements.Add(new DevicePlacement { DeviceId = origin });
        layout.Placements.Add(new DevicePlacement { DeviceId = ProtocolIds.Encode(peer), X = X, Y = Y });
        return new TopologyUpdateRequest { RequestedBy = origin, RequestId = ProtocolIds.Encode(Guid.NewGuid()), Layout = layout };
    }

    public static SharedPlacement? Read(Guid sender, Guid local, TopologyUpdateRequest request, SharedPlacement? previous)
    {
        var peer = ProtocolIds.Encode(sender);
        var target = ProtocolIds.Encode(local);
        if (!request.RequestedBy.Equals(peer) || request.Layout is not { } layout || !layout.UpdatedBy.Equals(peer)
            || layout.Revision is 0 or > long.MaxValue || layout.Placements.Count != 2) return null;
        var origin = layout.Placements.FirstOrDefault(item => item.DeviceId.Equals(peer));
        var destination = layout.Placements.FirstOrDefault(item => item.DeviceId.Equals(target));
        if (origin is not { X: 0, Y: 0 } || destination is null || !ValidCoordinate(destination.X) || !ValidCoordinate(destination.Y)) return null;
        if (previous is not null && (previous.Revision > layout.Revision
            || previous.Revision == layout.Revision && previous.Editor.CompareTo(sender) >= 0)) return null;
        return new(-(int)destination.X, -(int)destination.Y, layout.Revision, sender);
    }

    public static bool ValidCoordinate(double value) => Math.Abs(value) <= 262144 && value == Math.Truncate(value);
}
