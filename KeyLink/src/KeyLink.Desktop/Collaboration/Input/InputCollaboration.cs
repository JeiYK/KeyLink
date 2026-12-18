using System.Diagnostics;
using Avalonia.Threading;
using Google.Protobuf;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Topology;

namespace KeyLink.Desktop.Collaboration.Input;

internal enum CrossingPositionMode { Coordinates, Proportional }

internal sealed partial class InputCollaboration : IDisposable
{
    private sealed record Display(string Id, ScreenBounds Bounds);
    private sealed record RemoteLayout(Display[] Displays, bool InputReady);
    private sealed record Portal(PeerChannel Channel, Display Local, Display Remote, ScreenSide Side, ScreenPoint Offset);
    private sealed class Session(PeerChannel channel, ByteString id, Display display, bool outgoing)
    {
        public PeerChannel Channel { get; } = channel;
        public ByteString Id { get; } = id;
        public Display Display { get; set; } = display;
        public Portal? Crossing;
        public bool MovePending;
        public long LastFlush;
        public bool Outgoing { get; } = outgoing;
        public bool Ready;
        public ScreenPoint Position;
        public ScreenPoint ReturnPosition;
        public long Last = Environment.TickCount64;
        public readonly long Started = Stopwatch.GetTimestamp();
        public ulong Next = 1;
        public ulong Generation;
        public ByteString Resync = ByteString.Empty;
        public long ResyncDeadline;
        public readonly List<InputEvent> Pending = [];
    }

    private readonly ByteString _id;
    private readonly TrustedConnections _connections;
    private readonly INativeInput _native;
    private readonly Func<ScreenBounds[]> _screens;
    private readonly Func<Guid, ScreenSide> _side;
    private readonly Func<Guid, ScreenPoint?> _offset;
    private readonly Dictionary<PeerChannel, RemoteLayout> _reports = [];
    private readonly HashSet<int> _keys = [], _buttons = [], _injectedKeys = [], _injectedButtons = [];
    private readonly HashSet<int> _releasedKeys = [], _releasedButtons = [];
    private Display[] _local = [];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(8) };
    private Session? _session;
    private Portal? _edge;
    private bool _edgeQueued;
    private ScreenPoint? _restoreCursor;
    private long _cooldown, _localPriority, _nextReport, _nextAvailability;
    private bool _available, _disposed, _screenshotActive;

    internal Func<IReadOnlySet<int>, bool>? TryScreenshotShortcut { get; set; }

    public event Action? Changed;
    public event Action<SessionEndReason>? SessionEnded;
    public event Action<ErrorCode, string, bool>? SessionRejected;
    public Guid? Target => _session is { Outgoing: true, Ready: true } session ? session.Channel.PeerId : null;
    public Guid? Source => _session is { Outgoing: false } session ? session.Channel.PeerId : null;
    public bool Available => _available;
    internal CrossingPositionMode CrossingPosition { get; set; } = CrossingPositionMode.Coordinates;
    internal bool Preparing => _session is { Ready: false };
    internal bool Recovering => _session is { ResyncDeadline: > 0 };
    internal double? LastHandoffMilliseconds { get; private set; }
    internal int ResyncRequests { get; private set; }

    public InputCollaboration(Guid id, TrustedConnections connections, INativeInput native,
        Func<ScreenBounds[]> screens, Func<Guid, ScreenSide> side, Func<Guid, ScreenPoint?>? offset = null)
    {
        _id = ProtocolIds.Encode(id);
        _connections = connections;
        _native = native;
        _screens = screens;
        _side = side;
        _offset = offset ?? (_ => null);
        RefreshDisplays();
        _native.Enable(Capture);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private static ByteString NewId() => ProtocolIds.Encode(Guid.NewGuid());
    private void RefreshDisplays() => _local = _screens().Take(16)
        .Where(rect => rect.Width >= 64 && rect.Height >= 64).Select((rect, i) => new Display(i.ToString(), rect)).ToArray();
    public ScreenBounds? RemoteDisplay(Guid peer) => _connections.GetChannel(peer) is { } channel
        && _reports.TryGetValue(channel, out var report) && report.Displays.Length > 0 ? report.Displays[0].Bounds : null;
    public ScreenBounds[] RemoteScreens(Guid peer) => _connections.GetChannel(peer) is { } channel
        && _reports.TryGetValue(channel, out var report) ? report.Displays.Select(display => display.Bounds).ToArray() : [];
    public bool? RemoteInputReady(Guid peer) => _connections.GetChannel(peer) is { } channel
        && _reports.TryGetValue(channel, out var report) ? report.InputReady : null;

    public void DisplaysChanged()
    {
        RefreshDisplays();
        End(SessionEndReason.SessionEndMappingChanged);
        _edge = null;
        _nextReport = 0;
    }

    public void ConnectionsChanged()
    {
        foreach (var channel in _reports.Keys.Where(channel => !channel.IsOpen).ToArray()) _reports.Remove(channel);
        if (_session is { } session && !Allowed(session.Channel)) End(SessionEndReason.SessionEndPeerOffline);
        _nextReport = 0;
    }

    public void SetScreenshotActive(bool active)
    {
        _screenshotActive = active;
        _edge = null;
        if (active) End(SessionEndReason.SessionEndReturnLocal);
        else _cooldown = Environment.TickCount64 + 250;
    }

    private bool Allowed(PeerChannel channel) => channel.IsOpen
        && _connections.GetChannel(channel.PeerId) == channel
        && _connections.GetPeer(channel.PeerId)?.AllowInput == true;

    private bool Capture(PhysicalInput input)
    {
        long now = Environment.TickCount64;
        if (!_available || _disposed) return false;
        if (_session is { Outgoing: false })
        {
            _localPriority = now + 900;
            End(SessionEndReason.SessionEndLocalPreempt, refreshLater: true);
        }
        if (input.Code != 0)
        {
            switch (input.Kind)
            {
                case InputKind.KeyDown: _keys.Add(input.Code); break;
                case InputKind.KeyUp: _keys.Remove(input.Code); break;
                case InputKind.ButtonDown: _buttons.Add(input.Code); break;
                case InputKind.ButtonUp: _buttons.Remove(input.Code); break;
            }
        }
        if (_screenshotActive) return false;
        if (_session is { Outgoing: true } session)
        {
            // The native hook can consume the key before the OS dispatches the global shortcut.
            if (input is { Kind: InputKind.KeyDown, Code: 20 } && TryScreenshotShortcut?.Invoke(_keys) == true)
                return true;
            if (input.Kind == InputKind.Move)
            {
                MoveRemote(session, input.Dx, input.Dy);
                if (_session == session && Stopwatch.GetElapsedTime(session.LastFlush).TotalMilliseconds >= 7)
                    Flush(session);
                return true;
            }
            if (Translate(input, session.Position) is { } e)
            {
                QueueMovement(session);
                session.Pending.Add(e);
                Flush(session);
            }
            return true;
        }
        if (input.Kind != InputKind.Move) { _localPriority = now + 450; return false; }
        if (now >= _cooldown && _reports.Count > 0) DetectEdge(input);
        return false;
    }

    private void Tick()
    {
        long now = Environment.TickCount64;
        if (now >= _nextAvailability)
        {
            _nextAvailability = now + 250;
            bool available = _native.Available;
            if (available != _available)
            {
                _available = available;
                if (!available)
                {
                    End(SessionEndReason.SessionEndLocalLock);
                    _edge = null;
                    _keys.Clear();
                    _buttons.Clear();
                    _releasedKeys.Clear();
                    _releasedButtons.Clear();
                }
                _nextReport = 0;
                Changed?.Invoke();
            }
        }
        if (_available)
        {
            if (_session is not { Outgoing: false }) ReleaseInjected();
            RestoreLocalInput();
        }
        if (now >= _nextReport)
        {
            _nextReport = now + 2500;
            SendReports();
        }
        if (_session is { } session)
        {
            if (!_available || !Allowed(session.Channel) || now - session.Last >= (session.Ready ? 2200 : 1000))
                End(SessionEndReason.SessionEndLeaseExpired);
            else if (session.ResyncDeadline != 0 && now >= session.ResyncDeadline)
                End(SessionEndReason.SessionEndResyncTimeout);
            else if (session.Outgoing)
            {
                Flush(session);
                if (ReferenceEquals(_session, session) && session.Ready && now >= _lastKeepalive + 450)
                {
                    _lastKeepalive = now;
                    if (!session.Channel.Send(Keepalive(session))) End(SessionEndReason.SessionEndPeerOffline);
                }
            }
        }
    }

    private long _lastKeepalive;

    private void SendReports()
    {
        var report = new DisplayReport { DeviceId = _id, InputReady = _available && _local.Length > 0 };
        report.Displays.AddRange(_local.Select(item => new DeviceDisplay
        {
            DeviceId = _id, DisplayId = item.Id, WidthPx = (uint)item.Bounds.Width, HeightPx = (uint)item.Bounds.Height,
            OsX = item.Bounds.X, OsY = item.Bounds.Y, Scale = 1
        }));
        foreach (var peer in _connections.OnlinePeers)
            _connections.GetChannel(peer)?.Send(new Envelope { DisplayReport = report });
    }

    private static InputEvent? Translate(PhysicalInput input, ScreenPoint point)
    {
        var stroke = new KeyStroke { UsagePage = 7, UsageId = (uint)Math.Max(0, input.Code) };
        return input.Kind switch
        {
            InputKind.KeyDown when input.Code != 0 => new() { KeyDown = new() { Key = stroke } },
            InputKind.KeyUp when input.Code != 0 => new() { KeyUp = new() { Key = stroke } },
            InputKind.ButtonDown when input.Code is >= 1 and <= 5 => new() { MouseButtonDown = new() { Button = (MouseButton)input.Code } },
            InputKind.ButtonUp when input.Code is >= 1 and <= 5 => new() { MouseButtonUp = new() { Button = (MouseButton)input.Code } },
            InputKind.Wheel => new() { MouseWheel = new() { Delta = input.Code, X = point.X, Y = point.Y } },
            InputKind.HorizontalWheel => new() { MouseHorizontalWheel = new() { Delta = input.Code, X = point.X, Y = point.Y } },
            _ => null
        };
    }

    private static InputEvent Movement(Session session) => new()
    {
        MouseMove = new MouseMove { DisplayId = session.Display.Id, X = session.Position.X, Y = session.Position.Y }
    };

    private static void QueueMovement(Session session)
    {
        if (!session.MovePending) return;
        session.MovePending = false;
        session.Pending.Add(Movement(session));
    }

    private void Flush(Session session)
    {
        if (session.Pending.Count + (session.MovePending ? 1 : 0) > 64)
        {
            End(SessionEndReason.SessionEndInternalError, refreshLater: true);
            return;
        }
        // The receiver applies movement only after accepting the grant on this ordered channel.
        // Wait for the acknowledgment before sending any buffered non-movement input.
        if ((!session.Ready && session.Pending.Count != 0) || (session.Pending.Count == 0 && !session.MovePending)) return;
        if (session.Pending.Count != 0) QueueMovement(session);
        session.LastFlush = Stopwatch.GetTimestamp();
        var batch = new InputBatch
        {
            SessionId = session.Id, LeaseId = session.Id, TargetEpoch = 1,
            InputSourceDeviceId = _id, ActiveTargetDeviceId = ProtocolIds.Encode(session.Channel.PeerId),
            FirstSequence = session.Next, ResyncGeneration = session.Generation
        };
        ulong next = session.Next;
        if (session.Pending.Count == 0)
        {
            var move = Movement(session);
            move.Sequence = next;
            batch.Events.Add(move);
            batch.LastSequence = next;
            if (session.Channel.TrySendMovement(new Envelope { InputBatch = batch }))
            {
                session.Next++;
                session.MovePending = false;
            }
            return;
        }
        foreach (var input in session.Pending)
        {
            input.Sequence = next++;
            batch.Events.Add(input);
        }
        batch.LastSequence = next - 1;
        session.Next = next;
        session.Pending.Clear();
        if (!session.Channel.Send(new Envelope { InputBatch = batch })) End(SessionEndReason.SessionEndPeerOffline, refreshLater: true);
    }

    private void End(SessionEndReason reason, bool notify = true, bool refreshLater = false, bool reportEnded = true)
    {
        if (_session is not { } session) return;
        _session = null;
        _cooldown = Environment.TickCount64 + (reason == SessionEndReason.SessionEndReturnLocal ? 80 : 250);
        if (notify && !session.Channel.Send(new Envelope
        {
            SessionEnd = new SessionEnd { SessionId = session.Id, SenderDeviceId = _id, TargetEpoch = 1, Reason = reason }
        })) session.Channel.Abort();
        if (session.Outgoing)
        {
            _restoreCursor = session.ReturnPosition;
            if (refreshLater) Dispatcher.UIThread.Post(RestoreLocalInput, DispatcherPriority.Input);
            else RestoreLocalInput();
        }
        else ReleaseInjected();
        void NotifyEnded()
        {
            if (reportEnded) SessionEnded?.Invoke(reason);
            Changed?.Invoke();
        }
        if (refreshLater) Dispatcher.UIThread.Post(NotifyEnded);
        else NotifyEnded();
    }

    private void ReleaseInjected()
    {
        foreach (var button in _injectedButtons.ToArray()) ApplyButton(button, false);
        foreach (var key in _injectedKeys.OrderBy(key => key >= 224).ToArray()) InjectKey(key, false);
    }

    private void RestoreLocalInput()
    {
        if (!_available || _restoreCursor is not { } restore) return;
        _restoreCursor = null;
        _native.Move(restore);
        RestoreLocalPressed();
    }

    private void RestoreLocalPressed()
    {
        foreach (var key in _releasedKeys.Where(_keys.Contains).OrderByDescending(key => key >= 224)) _native.Key(key, true);
        foreach (var button in _releasedButtons.Where(_buttons.Contains)) _native.Button(button, true);
        _releasedKeys.Clear();
        _releasedButtons.Clear();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        End(SessionEndReason.SessionEndAppExit);
        ReleaseInjected();
        _native.Dispose();
    }
}
