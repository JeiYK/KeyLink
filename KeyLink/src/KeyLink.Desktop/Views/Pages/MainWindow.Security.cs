using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private Control BuildSecurity()
    {
        var heading = PageHeader("安全与配对", "查看设备的信任、配对与跨设备权限。",
            Action("前往设备列表", "devices", () => Navigate(Route.Devices), primary: true));
        var pairing = Notice("security", "设备配对", "在任意一台设备发起请求。双方核对六位配对码后保存信任。",
            Pill(_pairing is null ? "配对未就绪" : "接受配对请求", _theme.AccentSoft, _theme.Accent, dot: true));
        var controls = ListSection("控制模式", Vertical(9, KeyValue("当前控制目标", ControlTarget),
            KeyValue("本机控制权", _input?.Source is { } source ? PeerName(source) : "本机")));
        var protocol = ListSection("配对与加密", Vertical(9, KeyValue("传输协议", "TLS 1.3"),
            KeyValue("配对确认", "双方核对 6 位 SAS"), KeyValue("信任绑定", "设备 ID 与证书指纹")), Pill("协议要求"));
        var header = Across(TableHeading("设备"), TableHeading("输入控制"), TableHeading("剪贴板"),
            TableHeading("文件传输"), TableHeading("自动接收"));
        var identity = Across(Text(_deviceName, 12, _theme.Ink, FontWeight.SemiBold, wrap: true),
            TableHeading("—"), TableHeading("—"), TableHeading("—"), TableHeading("—"));
        var matrix = Vertical(10, identity, Rule());
        foreach (var peer in _trustedPeers)
        {
            matrix.Children.Add(Across(Text(peer.Name, 12, _theme.Ink, FontWeight.SemiBold, wrap: true),
                TableHeading(peer.AllowInput ? "允许" : "关闭"), TableHeading(peer.AllowClipboard ? "允许" : "关闭"),
                TableHeading(peer.AllowFiles ? "允许" : "关闭"), TableHeading(peer.AutoAcceptFiles ? "开启" : "关闭")));
        }
        var permissions = Section("权限矩阵", Rows("Auto,*",
            Frame(header, _theme.Surface, null, new Thickness(11, 5), radius: 7),
            Scroll(new Border { Padding = new Thickness(11, 0), Child = matrix })), Pill($"{_trustedPeers.Length} 台已配对"));
        var trust = ListSection("设备信任", _trustedPeers.Length == 0
            ? Empty("key", "尚未配对其他设备", "可在设备列表中查看局域网内待配对设备。", 92)
            : Vertical(8, _trustedPeers.Select(BuildTrustedDevice).ToArray()));
        return Rows("Auto,Auto,*", heading, pairing, Rows("*,*,*", Across(controls, protocol), permissions, trust));
    }

    private TextBlock TableHeading(string label) => Text(label, 11, _theme.Muted, FontWeight.SemiBold, wrap: true);
}
