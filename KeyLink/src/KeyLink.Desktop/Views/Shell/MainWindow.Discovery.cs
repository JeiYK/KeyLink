using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia.Threading;
using KeyLink.Network;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private UdpDiscoveryService? _discovery;
    private DispatcherTimer? _discoveryTimer;
    private DiscoveredDevice[] _visibleDevices = [];
    private DiscoverySubnet[] _discoverySubnets = [];
    private DiscoveryStatus _discoveryStatus = DiscoveryStatus.Starting;
    private bool _searchingSubnets;
    private long _rateLimitedPackets;
    private bool _discoveryBindFailed;

    private void InitializeDiscovery()
    {
        try
        {
            NetworkChange.NetworkAddressChanged += OnLocalAddressChanged;
        }
        catch (Exception error) when (error is SocketException or NetworkInformationException)
        {
            AddDiagnostic("network.monitor_failed", "网络", "系统未能监视本机网络地址变化。", warning: true);
        }
        StartDiscovery();
    }

    private async Task StopDiscoveryAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnLocalAddressChanged;
        _discoveryTimer?.Stop();
        if (_discovery is { } discovery) await discovery.DisposeAsync();
    }

    private bool StartDiscovery()
    {
        if (_discovery is not null) return true;
        if (_node is null) return false;
        try
        {
            _discovery = new UdpDiscoveryService(_node, servicePort: _pairing?.Port ?? UdpDiscoveryService.DefaultServicePort,
                subnets: _discoverySubnets, pairingOpen: _pairing is not null);
            _discoveryBindFailed = false;
            _discoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _discoveryTimer.Tick += (_, _) => UpdateDiscoveryState();
            _discoveryTimer.Start();
            return true;
        }
        catch (Exception error) when (error is SocketException or NetworkInformationException)
        {
            _discoveryBindFailed = true;
            AddDiagnostic("discovery.bind_failed", "设备发现", "无法启动 UDP 发现，请检查 UDP 53535 是否被占用。", warning: true);
            return false;
        }
    }

    private void UpdateDiscoveryState()
    {
        if (_discovery is not { } discovery) return;
        var status = discovery.Status;
        var devices = discovery.Snapshot();
        var dropped = discovery.RateLimitedPackets;
        bool searching = discovery.IsSearchingSubnets;
        bool searchChanged = searching != _searchingSubnets;
        bool statusChanged = status != _discoveryStatus;
        bool devicesChanged = !devices.SequenceEqual(_visibleDevices);
        if (statusChanged)
        {
            AddDiagnostic(status == DiscoveryStatus.Listening ? "discovery.ready" : "discovery.unavailable", "设备发现",
                status == DiscoveryStatus.Listening ? "UDP 53535 开始监听。" : "局域网发现暂时不可用。",
                warning: status == DiscoveryStatus.NetworkUnavailable);
        }
        if (devicesChanged || statusChanged || searchChanged || dropped != _rateLimitedPackets)
        {
            if (devicesChanged && devices.Length != _visibleDevices.Length)
                AddDiagnostic("discovery.count_changed", "设备发现", $"当前发现 {devices.Length} 台设备。");
            _discoveryStatus = status;
            _visibleDevices = devices;
            if (devicesChanged) _pairing?.Connections?.Update(_trustedPeers, devices);
            _rateLimitedPackets = dropped;
            _searchingSubnets = searching;
            if (devicesChanged) UpdateDiscoveryBadge();
            if (devicesChanged || statusChanged || searchChanged) UpdateDiscoverySection();
        }
    }

    private void RefreshDiscovery()
    {
        if (!StartDiscovery())
        {
            UpdateDiscoverySection();
            ShowMessage(DiscoveryDetail);
            return;
        }
        _discovery!.RequestRefresh();
        AddDiagnostic("discovery.refresh_requested", "设备发现", "已手动请求刷新。");
        ShowMessage("已请求刷新，发现的设备会自动显示。");
    }

    private string DiscoveryStatusText => (_discoveryBindFailed, _discoveryStatus, _storeError) switch
    {
        (_, _, not null) => "等待数据库恢复",
        (true, _, _) => "启动失败",
        (_, DiscoveryStatus.Listening, _) => "监听中",
        (_, DiscoveryStatus.NetworkUnavailable, _) => "网络不可用",
        _ => "启动中"
    };

    private string DiscoveryDetail => (_discoveryBindFailed, _discoveryStatus, _storeError) switch
    {
        (_, _, not null) => "恢复本机数据库后，设备发现将自动启动。",
        (true, _, _) => "请检查 UDP 53535 是否被占用，然后点击「刷新发现」。",
        (_, DiscoveryStatus.Listening, _) when _searchingSubnets => "正在查找已配置网段。请在另一台设备上打开新版 KeyLink。",
        (_, DiscoveryStatus.Listening, _) when _discoverySubnets.Length > 0 => "请确认对方也在运行新版 KeyLink，且两边允许 UDP 53535 发现请求和回复。",
        (_, DiscoveryStatus.Listening, _) => "请在同一网段的另一台设备上打开 KeyLink。跨网段时可在下方添加搜索网段。",
        (_, DiscoveryStatus.NetworkUnavailable, _) => "请检查本机网络连接和 UDP 53535 的防火墙设置。",
        _ => "正在启动局域网发现…"
    };

    private void OnLocalAddressChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        var address = GetLocalAddress();
        if (address == _localIp) return;
        _localIp = address;
        UpdateLocalCard();
        if (_route is Route.Console or Route.Devices) RenderPage();
    });

    private static string GetLocalAddress()
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                    && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(adapter => adapter.GetIPProperties())
                .OrderByDescending(properties => properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any)))
                .SelectMany(properties => properties.UnicastAddresses)
                .Select(unicast => unicast.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                .Select(address => address.ToString())
                .ToArray();
            return addresses.FirstOrDefault(address => !address.StartsWith("169.254.", StringComparison.Ordinal))
                ?? addresses.FirstOrDefault()
                ?? "无可用地址";
        }
        catch (NetworkInformationException)
        {
            return "无可用地址";
        }
    }
}
