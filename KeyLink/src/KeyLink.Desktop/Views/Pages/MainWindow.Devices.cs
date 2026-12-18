using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using KeyLink.Core;
using KeyLink.Network;
using ProtocolPlatform = KeyLink.Protocol.V2.Platform;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private StackPanel? _discoveryList;
    private ContentControl? _discoveryBanner;
    private TextBlock? _discoveryCount;

    private Control BuildDevices()
    {
        var heading = PageHeader("设备列表", "选择发现的设备即可发起配对。",
            Action("刷新发现", "radar", _node is null ? null : RefreshDiscovery, unavailable: _node is null ? "等待本机身份初始化。" : null));
        _discoveryBanner = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var summaries = LocalDisplays().Select(display => $"{display.Width} × {display.Height}").ToArray();
        var description = $"{PlatformName}  ·  {_localIp}";
        if (summaries.Length > 0) description += $"  ·  {string.Join(" / ", summaries)}";
        _discoveryList = Vertical(9);
        var local = DeviceIdentity(_deviceName, description, OperatingSystem.IsMacOS(),
            Pill("本机", _theme.AccentSoft, _theme.Accent));
        var identity = Text(_node is { } node ? $"设备 ID  {node.Id:D}" : _storeError ?? "正在读取设备身份…",
            11, _theme.Muted, wrap: true);
        var trustedRows = Vertical(9, Frame(Vertical(10, local, Rule(), identity), _theme.Surface,
            _theme.Line, new Thickness(12), radius: 9));
        foreach (var peer in _trustedPeers) trustedRows.Children.Add(BuildTrustedDevice(peer));
        if (_trustedPeers.Length == 0) trustedRows.Children.Add(Text("尚未配对其他设备。", 12, _theme.Muted));
        var trusted = ListSection("可信设备", trustedRows, Pill($"{_trustedPeers.Length} 台已配对"));
        var count = Pill("");
        _discoveryCount = (TextBlock)count.Child!;
        var discovered = ListSection("发现的设备", _discoveryList, count);
        var status = Vertical(8, _discoveryBanner);
        if (_pairingError is { } pairingError)
            status.Children.Add(Notice("info", "配对暂不可用", pairingError, Pill("检查本机", WarningSurface, WarningInk)));
        var lists = Rows("3*,2*", Across(trusted, discovered), BuildDiscoverySubnets());
        UpdateDiscoverySection();
        return Rows("Auto,Auto,*", heading, status, lists);
    }

    private void UpdateDiscoverySection()
    {
        if (_discoveryList is not { } results || _discoveryBanner is null || _discoveryCount is null) return;
        string detail = _discoverySubnets.Length == 0
            ? "自动发现同网段设备。"
            : $"同网段自动发现 · {_discoverySubnets.Length} 个搜索网段{(_searchingSubnets ? "正在查找" : "已配置")}。";
        _discoveryBanner.Content = Notice("radar", "局域网发现", detail,
            Pill(DiscoveryStatusText, _discoveryStatus == DiscoveryStatus.Listening ? SuccessSurface : WarningSurface,
                _discoveryStatus == DiscoveryStatus.Listening ? SuccessInk : WarningInk, dot: true));
        results.Children.Clear();
        var unpaired = UnpairedDevices;
        _discoveryCount.Text = $"{unpaired.Length} 台";
        if (unpaired.Length == 0)
        {
            string title = _discoveryStatus == DiscoveryStatus.Listening ? "暂未发现待配对设备" : DiscoveryStatusText;
            results.Children.Add(Empty("radar", title, DiscoveryDetail));
        }
        foreach (var device in unpaired)
        {
            bool isMac = device.Platform == ProtocolPlatform.Macos;
            bool available = _pairing is not null && device.PairingOpen;
            var pair = Action("配对", "key", available ? () => StartPairing(device) : null, primary: true,
                unavailable: available ? null : _pairingError ?? "该设备未开放配对。请确认对方已运行最新版 KeyLink。");
            AutomationProperties.SetName(pair, $"配对 {device.Name}");
            AutomationProperties.SetAutomationId(pair, $"PairDevice-{device.Id:D}");
            var identity = DeviceIdentity(device.Name, $"{(isMac ? "macOS" : "Windows")}  ·  {device.Address}", isMac,
                Pill("未配对", WarningSurface, WarningInk));
            var row = Pair(identity, pair);
            results.Children.Add(Frame(row, _theme.Surface, _theme.Line, new Thickness(12, 10), radius: 8));
        }
        if (unpaired.Length > 0)
            results.Children.Add(Text("对方收到请求后可直接接受，再到两台设备上核对配对码。", 11, _theme.Muted, wrap: true));
    }

    private Control BuildTrustedDevice(TrustedPeer peer)
    {
        var platform = peer.IsMac ? "macOS" : "Windows";
        var info = DeviceIdentity(peer.Name, peer.Address is null ? platform : $"{platform}  ·  {peer.Address}", peer.IsMac,
            _connections?.GetChannel(peer.Id) is not null ? Pill("在线", SuccessSurface, SuccessInk)
                : Pill("已配对 · 离线", _theme.Surface, _theme.Muted));
        var revoke = Action("撤销信任", "close", () => RevokeTrust(peer));
        AutomationProperties.SetName(revoke, $"撤销与 {peer.Name} 的双方信任");
        return Frame(Pair(info, revoke), _theme.Surface, _theme.Line, new Thickness(12, 10), radius: 8);
    }

    private Control BuildDiscoverySubnets()
    {
        var input = new TextBox { Watermark = "例如 192.168.2.0/24", MaxLength = 24 };
        AutomationProperties.SetName(input, "搜索网段");
        AutomationProperties.SetAutomationId(input, "DiscoverySubnetInput");
        var feedback = Text("", 11, WarningInk, wrap: true);
        feedback.IsVisible = false;
        var rows = Vertical(6);

        void SetFeedback(string? message)
        {
            feedback.Text = message;
            feedback.IsVisible = message is not null;
        }

        void UpdateRows()
        {
            rows.Children.Clear();
            foreach (var subnet in _discoverySubnets)
            {
                var remove = Action("移除", "close", () =>
                {
                    var updated = _discoverySubnets.Where(item => item != subnet).ToArray();
                    if (!SaveDiscoverySubnets(updated))
                    {
                        SetFeedback("未能保存，请检查本机设置目录后重试。");
                        return;
                    }
                    UpdateRows();
                    SetFeedback(null);
                    input.Focus();
                });
                AutomationProperties.SetName(remove, $"移除 {subnet.Cidr}");
                rows.Children.Add(Frame(Pair(Text(subnet.Cidr, 12, _theme.Ink, FontWeight.SemiBold), remove),
                    _theme.Surface, _theme.Line, new Thickness(10, 5), radius: 8));
            }
        }

        void AddSubnet()
        {
            if (!DiscoverySubnet.TryParse(input.Text, out var subnet))
                SetFeedback("请输入私有 IPv4 网段，前缀长度可用 /22 到 /32。");
            else if (_discoverySubnets.Contains(subnet))
                SetFeedback($"{subnet.Cidr} 已在搜索列表中。");
            else if (_discoverySubnets.Length >= DiscoverySubnet.MaxSubnets)
                SetFeedback($"最多可保存 {DiscoverySubnet.MaxSubnets} 个搜索网段。");
            else
            {
                DiscoverySubnet[] updated = [.. _discoverySubnets, subnet];
                if (DiscoverySubnet.CountHosts(updated) > DiscoverySubnet.MaxHosts)
                    SetFeedback($"搜索地址合计不能超过 {DiscoverySubnet.MaxHosts:N0} 个。");
                else if (!SaveDiscoverySubnets(updated))
                    SetFeedback("未能保存，请检查本机设置目录后重试。");
                else
                {
                    input.Clear();
                    SetFeedback(null);
                    UpdateRows();
                }
            }
            input.Focus();
        }

        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            AddSubnet();
        };
        var add = Action("添加网段", "radar", AddSubnet);
        AutomationProperties.SetAutomationId(add, "AddDiscoverySubnet");
        UpdateRows();
        return Section("搜索网段", Rows("Auto,*", Vertical(6,
            Text("添加要查找的网段。启动和刷新发现时，KeyLink 会搜索这些网段。", 11, _theme.Muted, wrap: true),
            Pair(input, add, "*,Auto"), feedback), Scroll(rows)));
    }

    private bool SaveDiscoverySubnets(DiscoverySubnet[] subnets)
    {
        if (!TrySavePreferences(subnets)) return false;
        _discoverySubnets = subnets;
        if (_discovery is { } discovery)
        {
            discovery.SetSubnets(subnets);
            UpdateDiscoveryState();
        }
        UpdateDiscoverySection();
        ShowMessage("搜索网段已保存。");
        return true;
    }

    private Control DeviceIdentity(string name, string detail, bool isMac, Control state)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(PlatformTile(isMac, 42));
        var title = Text(name, 15, _theme.Ink, FontWeight.Bold);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(title, name);
        var text = Vertical(4, title, Text(detail, 11, _theme.Muted, wrap: true));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        state.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(state, 2);
        grid.Children.Add(state);
        return grid;
    }
}
