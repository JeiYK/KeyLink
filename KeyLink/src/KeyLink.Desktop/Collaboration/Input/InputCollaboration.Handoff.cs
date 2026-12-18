using Avalonia.Threading;
using KeyLink.Protocol.V2;
using KeyLink.Topology;

namespace KeyLink.Desktop.Collaboration.Input;

internal sealed partial class InputCollaboration
{
    private void DetectEdge(PhysicalInput input)
    {
        var point = new ScreenPoint(input.X, input.Y);
        var display = _local.FirstOrDefault(item => item.Bounds.Contains(point));
        if (display is null) { _edge = null; return; }
        if (_edge is { } pending && pending.Local == display && DeviceScreenLayout.OnEdge(display.Bounds, point, pending.Side)
            && Outward(pending.Side, input.Dx, input.Dy) >= 0) return;
        _edge = FindPortal(display, point, input.Dx, input.Dy);
        if (_edge is null || _edgeQueued) return;
        _edgeQueued = true;
        Dispatcher.UIThread.Post(BeginAtEdge, DispatcherPriority.Input);
    }

    private void BeginAtEdge()
    {
        _edgeQueued = false;
        var portal = _edge;
        _edge = null;
        if (portal is null || _disposed || !_available || _screenshotActive || _session is not null || !Allowed(portal.Channel)
            || Environment.TickCount64 < _cooldown) return;
        var cursor = _native.Cursor;
        if (DeviceScreenLayout.OnEdge(portal.Local.Bounds, cursor, portal.Side)) Begin(portal, cursor);
    }

    private Portal? FindPortal(Display local, ScreenPoint point, int dx, int dy)
    {
        Portal? nearest = null;
        int best = int.MaxValue;
        foreach (var side in DeviceScreenLayout.Sides)
        {
            if (!DeviceScreenLayout.OnEdge(local.Bounds, point, side) || Outward(side, dx, dy) <= 0
                // Windows can report the same point when outward movement is clipped at the edge.
                && !(dx == 0 && dy == 0 && Distance(local.Bounds, point, side) == 0)) continue;
            int along = DeviceScreenLayout.Along(point, side);
            if (DeviceScreenLayout.Covered(_local.Select(item => item.Bounds), local.Bounds, side, along)) continue;
            foreach (var (channel, report) in _reports)
            {
                if (!report.InputReady || !Allowed(channel)) continue;
                var displays = report.Displays;
                var offset = _offset(channel.PeerId) ?? DeviceScreenLayout.Adjacent(
                    DeviceScreenLayout.Bounds(_local.Select(item => item.Bounds)),
                    DeviceScreenLayout.Bounds(displays.Select(item => item.Bounds)), _side(channel.PeerId));
                foreach (var remote in displays)
                {
                    var bounds = DeviceScreenLayout.Translate(remote.Bounds, offset);
                    if (!DeviceScreenLayout.TryGetContact(local.Bounds, bounds, side, along, out int contact)) continue;
                    int distance = Math.Abs(along - contact) + DeviceScreenLayout.Gap(local.Bounds, bounds, side);
                    if (distance > best || distance == best && nearest is not null && channel.PeerId.CompareTo(nearest.Channel.PeerId) >= 0
                        || DeviceScreenLayout.Covered(displays.Select(item => DeviceScreenLayout.Translate(item.Bounds, offset)),
                            bounds, DeviceScreenLayout.Opposite(side), contact)) continue;
                    best = distance;
                    nearest = new Portal(channel, local, remote, side, offset);
                }
            }
        }
        return nearest;
    }

    private void Begin(Portal portal, ScreenPoint cursor)
    {
        var remote = portal.Remote;
        var source = portal.Local.Bounds;
        int along = DeviceScreenLayout.Along(cursor, portal.Side);
        int mapped = CrossingPosition == CrossingPositionMode.Proportional
            ? DeviceScreenLayout.MapAlong(source, remote.Bounds, portal.Side, along)
            : along - DeviceScreenLayout.Along(portal.Offset, portal.Side);
        var entry = DeviceScreenLayout.OnScreen(remote.Bounds, Opposite(portal.Side), mapped, DeviceScreenLayout.EntryInset);
        var session = new Session(portal.Channel, NewId(), remote, outgoing: true)
        {
            Position = entry, Crossing = portal,
            ReturnPosition = DeviceScreenLayout.OnScreen(source, portal.Side, along, DeviceScreenLayout.EntryInset)
        };
        var grant = new SessionGrant
        {
            SessionId = session.Id, LeaseId = session.Id, InputSourceDeviceId = _id,
            ActiveTargetDeviceId = ProtocolIds.Encode(portal.Channel.PeerId), FirstSequence = 1, TargetEpoch = 1,
            EntryDisplayId = remote.Id, EntryX = entry.X, EntryY = entry.Y, WarpCursor = true,
            SessionTtlMs = 2200, KeepaliveIntervalMs = 450
        };
        grant.InitialPressedKeys.AddRange(_keys.Select(KeyId));
        grant.InitialPressedButtons.AddRange(_buttons.Select(button => (MouseButton)button));
        if (!portal.Channel.Send(new Envelope { SessionGrant = grant })) return;
        _session = session;
        foreach (var key in _keys) if (_native.Key(key, false)) _releasedKeys.Add(key);
        foreach (var button in _buttons) if (_native.Button(button, false)) _releasedButtons.Add(button);
        if (!_native.Move(new ScreenPoint(source.X + source.Width / 2, source.Y + source.Height / 2)))
            End(SessionEndReason.SessionEndInternalError);
    }

    private static HidKeyId KeyId(int key) => new() { UsagePage = 7, UsageId = (uint)key };

    private void MoveRemote(Session session, int dx, int dy)
    {
        if (dx == 0 && dy == 0 || session.Crossing is not { } portal || !_reports.TryGetValue(session.Channel, out var report)) return;
        var displays = report.Displays;
        var current = session.Display.Bounds;
        int x = session.Position.X + Math.Clamp(dx, -10000, 10000);
        int y = session.Position.Y + Math.Clamp(dy, -10000, 10000);
        var next = new ScreenPoint(x, y);
        if (!current.Contains(next))
        {
            foreach (var display in displays)
            {
                if (!display.Bounds.Contains(next)) continue;
                session.Display = display;
                current = display.Bounds;
                break;
            }
        }
        var point = new ScreenPoint(Math.Clamp(x, current.X, current.Right - 1), Math.Clamp(y, current.Y, current.Bottom - 1));
        if (session.Ready && !current.Contains(next) && TryReturnToLocal(session, portal, displays, point, next)) return;
        if (point == session.Position) return;
        session.Position = point;
        session.MovePending = true;
    }

    private bool TryReturnToLocal(Session session, Portal portal, Display[] remote, ScreenPoint point, ScreenPoint next)
    {
        var current = session.Display.Bounds;
        var world = DeviceScreenLayout.Translate(current, portal.Offset);
        foreach (var side in DeviceScreenLayout.Sides)
        {
            if (Distance(current, next, side) >= 0 || !DeviceScreenLayout.OnEdge(current, point, side)) continue;
            int along = DeviceScreenLayout.Along(point, side);
            if (DeviceScreenLayout.Covered(remote.Select(item => item.Bounds), current, side, along)) continue;
            int worldAlong = DeviceScreenLayout.Along(DeviceScreenLayout.Add(point, portal.Offset), side);
            var targetSide = Opposite(side);
            Display? target = null;
            int best = int.MaxValue;
            foreach (var display in _local)
            {
                if (!DeviceScreenLayout.TryGetContact(world, display.Bounds, side, worldAlong, out int contact)
                    || DeviceScreenLayout.Covered(_local.Select(item => item.Bounds), display.Bounds, targetSide, contact)) continue;
                int distance = Math.Abs(worldAlong - contact) + DeviceScreenLayout.Gap(world, display.Bounds, side);
                if (distance >= best) continue;
                best = distance;
                target = display;
            }
            if (target is null) continue;
            int mapped = CrossingPosition == CrossingPositionMode.Proportional
                ? DeviceScreenLayout.MapAlong(current, target.Bounds, side, along)
                : worldAlong;
            session.ReturnPosition = DeviceScreenLayout.OnScreen(target.Bounds, targetSide, mapped, DeviceScreenLayout.EntryInset);
            End(SessionEndReason.SessionEndReturnLocal, refreshLater: true);
            return true;
        }
        return false;
    }

    private static int Distance(ScreenBounds b, ScreenPoint p, ScreenSide side) => side switch
    {
        ScreenSide.Left => p.X - b.X, ScreenSide.Right => b.Right - 1 - p.X,
        ScreenSide.Top => p.Y - b.Y, _ => b.Bottom - 1 - p.Y
    };
    private static ScreenSide Opposite(ScreenSide side) => DeviceScreenLayout.Opposite(side);
    private static int Outward(ScreenSide side, int dx, int dy) => side switch
    {
        ScreenSide.Left => -dx, ScreenSide.Right => dx, ScreenSide.Top => -dy, _ => dy
    };
}
