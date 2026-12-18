using Avalonia.Controls;
using Avalonia.Threading;
using KeyLink.Core;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Topology;
using KeyLink.Desktop.Collaboration.Clipboard;
using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Collaboration.Topology;
using KeyLink.Desktop.Platform.Clipboard;
using KeyLink.Desktop.Platform.Displays;
using KeyLink.Desktop.Platform.Input;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private Dictionary<Guid, ScreenSide> _inputSides = [];
    private Dictionary<Guid, SharedPlacement> _placements = [];
    private InputCollaboration? _input;
    private MacInput? _macInput;
    private ClipboardCollaboration? _clipboardSync;
    private WindowsClipboardListener? _clipboardListener;
    private TrustedConnections? _connections;

    private ScreenBounds[] LocalDisplays() => Design.IsDesignMode
        ? [new(0, 0, 2560, 1440), new(-1920, 180, 1920, 1080)]
        : DesktopDisplays.Read(Screens);

    private ScreenSide SideFor(Guid id) => _inputSides.TryGetValue(id, out var side) ? side
        : _node is { } node && node.Id.CompareTo(id) < 0 ? ScreenSide.Right : ScreenSide.Left;

    private static string SideLabel(ScreenSide side) => side switch
    {
        ScreenSide.Left => "左侧", ScreenSide.Right => "右侧", ScreenSide.Top => "上侧", _ => "下侧"
    };

    private string PeerName(Guid id) => _connections?.GetPeer(id)?.Name ?? "对方设备";
    private string ControlTarget => _input?.Target is { } target ? PeerName(target) : "本机";
    private ScreenPoint? SavedOffset(Guid id) => _placements.TryGetValue(id, out var placement) ? new(placement.X, placement.Y) : null;

    private void SaveLayout(IReadOnlyDictionary<Guid, ScreenPoint> offsets)
    {
        if (_node is not { } node) return;
        var before = new Dictionary<Guid, SharedPlacement>(_placements);
        foreach (var (id, offset) in offsets)
        {
            if (!SharedPlacement.ValidCoordinate(offset.X) || !SharedPlacement.ValidCoordinate(offset.Y)) continue;
            var previous = _placements.GetValueOrDefault(id);
            if (previous is not null && previous.X == offset.X && previous.Y == offset.Y) continue;
            _placements[id] = new(offset.X, offset.Y, (previous?.Revision ?? 0) + 1, node.Id);
        }
        if (!TrySavePreferences(_discoverySubnets))
        {
            _placements.Clear();
            foreach (var pair in before) _placements.Add(pair.Key, pair.Value);
            ShowMessage("无法保存屏幕布局。");
        }
        else
        {
            _input?.DisplaysChanged();
            BroadcastLayout();
        }
        RenderPage();
    }

    private void BroadcastLayout()
    {
        if (_node is not { } node || _connections is null) return;
        foreach (var (id, placement) in _placements)
        {
            if (placement.Editor != node.Id || _connections.GetChannel(id) is not { } channel) continue;
            var message = new Envelope { TopologyUpdateRequest = placement.Write(id) };
            if (!channel.Send(message)) _ = QueueLayoutAsync(channel, message);
        }
    }

    private static async Task QueueLayoutAsync(PeerChannel channel, Envelope message)
    {
        try { await channel.QueueAsync(message, CancellationToken.None); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The stored revision is sent again when the peer reconnects.
        }
    }

    private void ReceiveLayout(PeerChannel channel, TopologyUpdateRequest request)
    {
        if (_node is not { } node || _connections?.GetPeer(channel.PeerId)?.AllowInput != true) return;
        var previous = _placements.GetValueOrDefault(channel.PeerId);
        if (SharedPlacement.Read(channel.PeerId, node.Id, request, previous) is not { } placement) return;
        _placements[channel.PeerId] = placement;
        if (!TrySavePreferences(_discoverySubnets)) ShowMessage("已同步布局，本机暂时无法保存。");
        _input?.DisplaysChanged();
        if (_route == Route.Console) RefreshConsole();
    }

    private void StartCollaboration(LocalNode node, TrustedConnections connections, string transferDirectory)
    {
        _connections = connections;
        connections.Update(_trustedPeers, _visibleDevices);
        if (OperatingSystem.IsMacOS()) _macInput = new MacInput();
        INativeInput native = (INativeInput?)_macInput ?? new WindowsInput();
        _input = new InputCollaboration(node.Id, connections, native, LocalDisplays, SideFor, SavedOffset)
        {
            CrossingPosition = _crossingPosition,
            TryScreenshotShortcut = StartScreenshotFromRemoteControl
        };
        if (_screenshotCapture is not null) _input.SetScreenshotActive(true);
        _input.SessionEnded += RecordInputEnded;
        _input.SessionRejected += RecordInputRejected;
        _input.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            if (_route == Route.Console) RefreshConsole();
            else if (_route == Route.Security) RenderPage();
        }, DispatcherPriority.Background);
        if (Clipboard is { } clipboard)
        {
            _clipboardSync = new ClipboardCollaboration(node.Id, connections, new SystemClipboardPort(clipboard, StorageProvider),
                _clipboardEnabled, transferDirectory);
            _clipboardSync.SetAllowedTypes(_clipboardTypes);
            if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle)
                _clipboardListener = new WindowsClipboardListener(handle.Handle, _clipboardSync.NotifySystemChange);
            string? lastError = null;
            _clipboardSync.Changed += () =>
            {
                if (_closing) return;
                var error = _clipboardSync.LastError;
                if (error != lastError && error is not null)
                    AddDiagnostic("clipboard.sync_warning", "剪贴板", error, warning: true);
                lastError = error;
                if (_route is Route.Clipboard or Route.Transfer) RenderPage();
            };
        }
        connections.Received += ReceiveCollaborationAsync;
        connections.Changed += CollaborationConnectionsChanged;
    }

    private void CollaborationConnectionsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        _input?.ConnectionsChanged();
        _clipboardSync?.ConnectionsChanged();
        BroadcastLayout();
        if (_route == Route.Console) RefreshConsole();
        else if (_route is Route.Devices or Route.Security) RenderPage();
    });

    private Task ReceiveCollaborationAsync(PeerChannel channel, Envelope message, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_closing || token.IsCancellationRequested || _connections?.GetChannel(channel.PeerId, channel.Kind) != channel) return;
            if (channel.Kind == ConnectionKind.Interactive)
            {
                if (message.TopologyUpdateRequest is { } request) ReceiveLayout(channel, request);
                else _input?.Receive(channel, message);
            }
            else if (_clipboardSync is { } sync) await sync.ReceiveAsync(channel, message, token);
        }, channel.Kind == ConnectionKind.Interactive ? DispatcherPriority.Input : DispatcherPriority.Background);

    private void StopCollaboration()
    {
        if (_connections is { } connections)
        {
            connections.Received -= ReceiveCollaborationAsync;
            connections.Changed -= CollaborationConnectionsChanged;
        }
        _input?.Dispose();
        _clipboardListener?.Dispose();
        _clipboardSync?.Dispose();
    }
}
