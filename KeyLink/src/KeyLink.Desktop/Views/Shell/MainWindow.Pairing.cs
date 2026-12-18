using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KeyLink.Core;
using KeyLink.Network;
using KeyLink.Storage;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private PairingService? _pairing;
    private TrustedPeer[] _trustedPeers = [];
    private PairingDialog? _incomingPairing;
    private string? _pairingError;
    private bool _outgoingPairing;

    private async Task StartPairingAsync(LocalNode node, string databasePath)
    {
        try
        {
            var store = new NodeStore(databasePath);
            _trustedPeers = await Task.Run(store.ListTrustedPeers);
            if (_closing) return;
            var service = await Task.Run(() =>
            {
                var identity = PairingIdentity.Load(node, create => PairingKeyStore.LoadOrCreate(databasePath, node.Id, create));
                try
                {
                    return new PairingService(identity, store.FindPeer, store.SavePairedPeer, AskIncomingPairingAsync,
                        outcome => Dispatcher.UIThread.InvokeAsync(() => FinishIncomingPairingAsync(outcome)),
                        enableCollaboration: true, revokePeer: store.RevokePeer);
                }
                catch { identity.Dispose(); throw; }
            });
            if (_closing)
            {
                await service.DisposeAsync();
                return;
            }
            _pairing = service;
            service.TrustRevoked += id => Dispatcher.UIThread.Post(async () =>
            {
                if (_closing) return;
                _clipboardSync?.PeerTrustRevoked(id);
                AddDiagnostic("pairing.revoked", "设备配对", "设备信任已撤销，再次连接需要重新配对。");
                await RefreshTrustAsync();
            });
            StartCollaboration(node, service.Connections!, Path.Combine(Path.GetDirectoryName(databasePath)!, "transfers"));
            AddDiagnostic("pairing.listening", "设备配对", $"TCP {service.Port} 已启动配对监听。");
        }
        catch (Exception error) when (error is SocketException or CryptographicException or IOException
            or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException
            or PlatformNotSupportedException or Org.BouncyCastle.Security.GeneralSecurityException)
        {
            _pairingError = error is SocketException
                ? "无法启动配对监听。请检查 TCP 45870 是否被占用，然后重启 KeyLink。"
                : "无法读取配对凭据或信任记录。请检查本机数据目录和系统凭据库。";
            AddDiagnostic("pairing.start_failed", "设备配对", _pairingError, warning: true);
        }
    }

    private async void StartPairing(DiscoveredDevice device)
    {
        if (_pairing is not { } service || _closing || _incomingPairing is not null || _outgoingPairing) return;
        _outgoingPairing = true;
        using var stop = new CancellationTokenSource();
        var dialog = new PairingDialog(this);
        dialog.Progress("正在发起配对", $"正在连接 {device.Name}。请在对方的 KeyLink 中接受请求。",
            () => stop.Cancel());
        dialog.Window.Closed += (_, _) => stop.Cancel();
        _ = dialog.Window.ShowDialog(this);

        PairingOutcome outcome;
        try
        {
            outcome = await service.PairAsync(device,
                (prompt, token) => Dispatcher.UIThread.InvokeAsync(() => dialog.AskAsync(prompt, token)), stop.Token);
        }
        finally
        {
            dialog.Close();
            _outgoingPairing = false;
        }
        if (!_closing) await ShowPairingResultAsync(outcome);
    }

    private Task<bool> AskIncomingPairingAsync(PairingPrompt prompt, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_closing || token.IsCancellationRequested) return Task.FromResult(false);
            if (_incomingPairing is null)
            {
                RestoreFromTray();
                _incomingPairing = new PairingDialog(this);
                var decision = _incomingPairing.AskAsync(prompt, token);
                _ = _incomingPairing.Window.ShowDialog(this);
                _incomingPairing.Window.Activate();
                return decision;
            }
            return _incomingPairing.AskAsync(prompt, token);
        });

    private async Task FinishIncomingPairingAsync(PairingOutcome outcome)
    {
        _incomingPairing?.Close();
        _incomingPairing = null;
        if (!_closing) await ShowPairingResultAsync(outcome);
    }

    private async Task ShowPairingResultAsync(PairingOutcome outcome)
    {
        string message = outcome switch
        {
            PairingOutcome.Success => "配对成功。双方已保存设备信任。",
            PairingOutcome.Rejected => "配对请求已拒绝。",
            PairingOutcome.Cancelled => "配对已取消。",
            PairingOutcome.Busy => "设备正在处理另一项配对，请稍后重试。",
            PairingOutcome.RateLimited => "配对尝试过于频繁，请等待几分钟后重试。",
            PairingOutcome.TimedOut => "配对超时。请确认两边在线，并及时核对配对码。",
            PairingOutcome.IdentityMismatch => "设备证书与发现或信任记录不一致，配对已停止。",
            PairingOutcome.CodeMismatch => "双方的配对确认信息不一致，配对已停止。",
            PairingOutcome.StorageError => "无法保存设备信任。请检查两边的数据目录后重试。",
            PairingOutcome.NetworkError => "配对连接中断或无法建立。请检查双方的 TCP 45870 是否可达。",
            _ => "对方未完成配对协议。请确认两边都使用最新版 KeyLink。"
        };
        AddDiagnostic($"pairing.{outcome}", "设备配对", message, warning: outcome != PairingOutcome.Success);
        await RefreshTrustAsync();
        if (!_closing) ShowMessage(message);
    }

    private async Task RefreshTrustAsync()
    {
        if (_databasePath is null) return;
        try
        {
            var peers = await Task.Run(new NodeStore(_databasePath).ListTrustedPeers);
            if (_closing) return;
            _trustedPeers = peers;
            _pairing?.Connections?.Update(_trustedPeers, _visibleDevices);
            UpdateDiscoveryBadge();
            if (_route is Route.Devices or Route.Security or Route.Clipboard) RenderPage();
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException
            or FormatException or UnauthorizedAccessException or InvalidOperationException)
        {
            AddDiagnostic("pairing.refresh_failed", "设备配对", "无法刷新本机信任列表。", warning: true);
        }
    }

    private async void RevokeTrust(TrustedPeer peer)
    {
        if (_pairing is not { } service || _outgoingPairing || _incomingPairing is not null) return;
        if (!await ConfirmAsync("撤销设备信任", "撤销双方信任？",
            $"撤销后将断开与 {peer.Name} 的协同连接。再次连接时，两台设备都需要重新确认配对。",
            "撤销信任", "key", 500)) return;

        try
        {
            var confirmed = await Task.Run(() => service.RevokeTrustAsync(peer));
            if (_closing) return;
            await RefreshTrustAsync();
            ShowMessage(confirmed ? "双方已撤销信任，连接已断开。"
                : "本机已撤销信任。对方使用新版并再次尝试连接时会同步撤销。");
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closing) ShowMessage("无法保存本机信任变更。");
        }
    }

    private DiscoveredDevice[] UnpairedDevices =>
        _visibleDevices.Where(device => !_trustedPeers.Any(peer => peer.Id == device.Id)).ToArray();
}
