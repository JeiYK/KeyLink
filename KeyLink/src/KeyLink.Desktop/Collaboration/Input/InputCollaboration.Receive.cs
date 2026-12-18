using System.Diagnostics;
using Google.Protobuf;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Topology;

namespace KeyLink.Desktop.Collaboration.Input;

internal sealed partial class InputCollaboration
{
    public void Receive(PeerChannel channel, Envelope envelope)
    {
        if (!Allowed(channel)) return;
        var peer = ProtocolIds.Encode(channel.PeerId);
        if (envelope.DisplayReport is { } report && report.DeviceId.Equals(peer))
        {
            var displays = report.Displays.Take(16).Where(item => item.DeviceId.Equals(peer)
                && item.DisplayId.Length is > 0 and <= 64 && item.WidthPx is >= 64 and <= 32768 && item.HeightPx is >= 64 and <= 32768
                && Math.Abs(item.OsX) < 100000 && Math.Abs(item.OsY) < 100000)
                .Select(item => new Display(item.DisplayId, new ScreenBounds((int)item.OsX, (int)item.OsY, (int)item.WidthPx, (int)item.HeightPx))).ToArray();
            // Older clients signaled input readiness by including display geometry.
            bool inputReady = displays.Length > 0 && (!report.HasInputReady || report.InputReady);
            bool geometryChanged = !_reports.TryGetValue(channel, out var previous) || !previous.Displays.SequenceEqual(displays);
            if (!geometryChanged && previous!.InputReady == inputReady) return;
            _reports[channel] = new RemoteLayout(displays, inputReady);
            if (_edge?.Channel == channel) _edge = null;
            if (_session is { } previousSession && previousSession.Channel == channel)
            {
                if (!inputReady) End(SessionEndReason.SessionEndTargetPermissionDenied);
                else if (geometryChanged) End(SessionEndReason.SessionEndMappingChanged);
            }
            Changed?.Invoke();
            return;
        }
        if (envelope.SessionGrant is { } grant)
        {
            Accept(channel, grant, peer);
            return;
        }
        if (_session is not { } session || session.Channel != channel) return;
        if (envelope.SessionEnd is { } end && end.SessionId.Equals(session.Id) && end.SenderDeviceId.Equals(peer))
            End(end.Reason, notify: false);
        else if (session.Outgoing && envelope.SessionAccepted is { } accepted && accepted.SessionId.Equals(session.Id)
            && accepted.TargetDeviceId.Equals(peer) && !session.Ready)
        {
            if (!accepted.Accepted)
            {
                End(SessionEndReason.SessionEndTargetPermissionDenied, notify: false, reportEnded: false);
                SessionRejected?.Invoke(accepted.Reason, accepted.Detail, false);
                return;
            }
            LastHandoffMilliseconds = Stopwatch.GetElapsedTime(session.Started).TotalMilliseconds;
            session.Ready = true;
            session.Last = Environment.TickCount64;
            Flush(session);
            Changed?.Invoke();
        }
        else if (envelope.SessionKeepalive is { } keep && keep.SessionId.Equals(session.Id) && keep.LeaseId.Equals(session.Id)
            && keep.InputSourceDeviceId.Equals(session.Outgoing ? _id : peer)
            && keep.ActiveTargetDeviceId.Equals(session.Outgoing ? peer : _id))
        {
            session.Last = Environment.TickCount64;
            if (!session.Outgoing) channel.Send(Keepalive(session));
        }
        else if (!session.Outgoing && envelope.InputBatch is { } batch && batch.SessionId.Equals(session.Id))
            ApplyBatch(session, batch, peer);
        else if (session.Outgoing && session.Ready && envelope.InputResyncRequest is { } request && request.SessionId.Equals(session.Id)
            && request.InputSourceDeviceId.Equals(_id) && request.ResyncId.Length == 16 && request.ResyncGeneration == session.Generation + 1)
        {
            session.Pending.Clear();
            session.Generation = request.ResyncGeneration;
            var response = new InputResyncResponse
            {
                SessionId = session.Id, TargetEpoch = 1, NextSequence = session.Next, CanResume = true,
                ResyncId = request.ResyncId, ResyncGeneration = session.Generation
            };
            response.PressedKeys.AddRange(_keys.Select(KeyId));
            response.PressedButtons.AddRange(_buttons.Select(button => (MouseButton)button));
            if (!channel.Send(new Envelope { InputResyncResponse = response })) End(SessionEndReason.SessionEndResyncFailed);
            else
            {
                session.MovePending = true;
                Flush(session);
            }
        }
        else if (!session.Outgoing && session.ResyncDeadline != 0 && envelope.InputResyncResponse is { } response
            && response.SessionId.Equals(session.Id) && response.ResyncId.Equals(session.Resync)
            && response.ResyncGeneration == session.Generation)
        {
            if (!response.CanResume || response.NextSequence < session.Next || !ValidPressed(response.PressedKeys, response.PressedButtons)
                || !SetPressed(response.PressedKeys, response.PressedButtons))
                End(SessionEndReason.SessionEndResyncFailed);
            else
            {
                session.Next = response.NextSequence;
                session.ResyncDeadline = 0;
            }
        }
    }

    private Envelope Keepalive(Session session) => new()
    {
        SessionKeepalive = new SessionKeepalive
        {
            SessionId = session.Id, LeaseId = session.Id, TargetEpoch = 1,
            InputSourceDeviceId = session.Outgoing ? _id : ProtocolIds.Encode(session.Channel.PeerId),
            ActiveTargetDeviceId = session.Outgoing ? ProtocolIds.Encode(session.Channel.PeerId) : _id, LastSequence = session.Next - 1
        }
    };

    private void Accept(PeerChannel channel, SessionGrant grant, ByteString peer)
    {
        if (grant.SessionId.Length != 16 || !grant.InputSourceDeviceId.Equals(peer)
            || !grant.ActiveTargetDeviceId.Equals(_id) || !grant.LeaseId.Equals(grant.SessionId)
            || grant.FirstSequence != 1 || !double.IsFinite(grant.EntryX) || !double.IsFinite(grant.EntryY)) return;
        var (reason, detail) = TryAccept(channel, grant);
        bool accepted = reason == ErrorCode.Unspecified;
        if (!channel.Send(new Envelope
        {
            SessionAccepted = new SessionAccepted
            {
                SessionId = grant.SessionId, TargetDeviceId = _id, Accepted = accepted, Reason = reason, Detail = detail,
                FirstSequence = 1, TargetEpoch = 1
            }
        }) && accepted) End(SessionEndReason.SessionEndPeerOffline);
        if (accepted) Changed?.Invoke();
        else SessionRejected?.Invoke(reason, detail, true);
    }

    private (ErrorCode Reason, string Detail) TryAccept(PeerChannel channel, SessionGrant grant)
    {
        if (!_native.Available || !_available) return (ErrorCode.TargetPermissionDenied, "");
        if (_screenshotActive) return (ErrorCode.TargetLocked, "screenshot");
        if (_session is not null) return (ErrorCode.TargetBusy, "");
        if (Environment.TickCount64 < _localPriority || _keys.Count != 0 || _buttons.Count != 0)
            return (ErrorCode.TargetBusy, "local-input");
        if (_injectedKeys.Count != 0 || _injectedButtons.Count != 0) return (ErrorCode.TargetBusy, "pending-release");

        var display = _local.FirstOrDefault(item => item.Id == grant.EntryDisplayId);
        if (display is null || grant.EntryX < display.Bounds.X || grant.EntryX >= display.Bounds.Right
            || grant.EntryY < display.Bounds.Y || grant.EntryY >= display.Bounds.Bottom)
            return (ErrorCode.TargetUnavailable, "display-changed");
        if (!ValidPressed(grant.InitialPressedKeys, grant.InitialPressedButtons)) return (ErrorCode.InvalidInputEvent, "");

        var position = new ScreenPoint((int)grant.EntryX, (int)grant.EntryY);
        if (!_native.Move(position)) return (ErrorCode.InternalError, "cursor-move");
        if (!SetPressed(grant.InitialPressedKeys, grant.InitialPressedButtons))
        {
            ReleaseInjected();
            return (ErrorCode.InternalError, "pressed-state");
        }

        _edge = null;
        _session = new Session(channel, grant.SessionId, display, outgoing: false) { Ready = true, Position = position };
        return (ErrorCode.Unspecified, "");
    }

    private void ApplyBatch(Session session, InputBatch batch, ByteString peer)
    {
        if (session.ResyncDeadline != 0 || batch.ResyncGeneration != session.Generation || !batch.LeaseId.Equals(session.Id)
            || !batch.InputSourceDeviceId.Equals(peer) || !batch.ActiveTargetDeviceId.Equals(_id)
            || batch.Events.Count is < 1 or > 64 || batch.LastSequence < session.Next) return;
        bool validSequence = batch.FirstSequence == session.Next && batch.LastSequence == session.Next + (ulong)batch.Events.Count - 1;
        for (int i = 0; validSequence && i < batch.Events.Count; i++) validSequence = batch.Events[i].Sequence == session.Next + (ulong)i;
        if (!validSequence)
        {
            ResyncRequests++;
            ReleaseInjected();
            session.Resync = NewId();
            session.Generation++;
            session.ResyncDeadline = Environment.TickCount64 + 1000;
            if (_injectedKeys.Count != 0 || _injectedButtons.Count != 0 || !session.Channel.Send(new Envelope
            {
                InputResyncRequest = new InputResyncRequest
                {
                    SessionId = session.Id, TargetEpoch = 1, InputSourceDeviceId = peer, ExpectedSequence = session.Next,
                    ReceivedSequence = batch.FirstSequence, ReleasedAll = true, ResyncId = session.Resync,
                    ResyncGeneration = session.Generation
                }
            })) End(SessionEndReason.SessionEndResyncFailed);
            return;
        }
        if (!_native.Available) { End(SessionEndReason.SessionEndLocalLock); return; }
        foreach (var input in batch.Events)
        {
            bool applied = input.EventCase switch
            {
                InputEvent.EventOneofCase.MouseMove => ApplyMove(session, input.MouseMove),
                InputEvent.EventOneofCase.KeyDown => ApplyKey(input.KeyDown.Key, true),
                InputEvent.EventOneofCase.KeyUp => ApplyKey(input.KeyUp.Key, false),
                InputEvent.EventOneofCase.MouseButtonDown => ApplyButton((int)input.MouseButtonDown.Button, true),
                InputEvent.EventOneofCase.MouseButtonUp => ApplyButton((int)input.MouseButtonUp.Button, false),
                InputEvent.EventOneofCase.MouseWheel => _native.Wheel(Math.Clamp(input.MouseWheel.Delta, -2400, 2400), false),
                InputEvent.EventOneofCase.MouseHorizontalWheel => _native.Wheel(Math.Clamp(input.MouseHorizontalWheel.Delta, -2400, 2400), true),
                _ => false
            };
            if (!applied) { End(SessionEndReason.SessionEndInternalError); return; }
            session.Next++;
        }
    }

    private bool ApplyMove(Session session, MouseMove move)
    {
        var display = _local.FirstOrDefault(item => item.Id == move.DisplayId);
        if (display is null) return false;
        var bounds = display.Bounds;
        if (!(move.X >= bounds.X && move.X < bounds.Right && move.Y >= bounds.Y && move.Y < bounds.Bottom)) return false;
        var point = new ScreenPoint((int)move.X, (int)move.Y);
        if (!_native.Move(point)) return false;
        session.Display = display;
        session.Position = point;
        return true;
    }

    private bool ApplyKey(KeyStroke? key, bool down) => key is { UsagePage: 7, UsageId: >= 4 and <= 231 }
        && InjectKey((int)key.UsageId, down);

    private bool InjectKey(int code, bool down)
    {
        if (!down && !_injectedKeys.Contains(code)) return true;
        if (down && !_native.SupportsKey(code)) return true;
        if (!_native.Key(code, down)) return false;
        if (down) _injectedKeys.Add(code);
        else _injectedKeys.Remove(code);
        return true;
    }

    private bool ApplyButton(int code, bool down)
    {
        if (code is < 1 or > 5) return false;
        if (!down && !_injectedButtons.Contains(code)) return true;
        if (!_native.Button(code, down)) return false;
        if (down) _injectedButtons.Add(code);
        else _injectedButtons.Remove(code);
        return true;
    }

    private static bool ValidPressed(IList<HidKeyId> keys, IList<MouseButton> buttons) => keys.Count <= 120 && buttons.Count <= 5
        && keys.All(key => key.UsagePage == 7 && key.UsageId is >= 4 and <= 231)
        && buttons.All(button => (int)button is >= 1 and <= 5);

    private bool SetPressed(IList<HidKeyId> keys, IList<MouseButton> buttons)
    {
        foreach (var key in keys.OrderByDescending(key => key.UsageId >= 224))
            if (!InjectKey((int)key.UsageId, true)) return false;
        foreach (var button in buttons)
            if (!ApplyButton((int)button, true)) return false;
        return true;
    }
}
