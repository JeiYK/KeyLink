using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KeyLink.Topology;
using KeyLink.Desktop.Views.Controls;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private Guid? _selectedGroup;
    private TopologyPreview? _layoutCanvas;
    private ScreenGroup[] _consoleGroups = [];
    private TextBlock? _consoleTarget, _consoleConnection, _consoleOnline;

    private void RefreshConsole()
    {
        int online = _connections?.OnlinePeers.Length ?? 0;
        if (_consoleTarget is not null) _consoleTarget.Text = ControlTarget;
        if (_consoleConnection is not null) _consoleConnection.Text = online > 0 ? "已连接" : "尚未连接设备";
        if (_consoleOnline is not null) _consoleOnline.Text = $"{online + 1} 台";
        if (_layoutCanvas?.IsDragging == true) return;
        var groups = LayoutGroups(LocalDisplays());
        if (groups.Length != _consoleGroups.Length || groups.Zip(_consoleGroups).Any(pair => pair.First.Id != pair.Second.Id
            || pair.First.Offset != pair.Second.Offset || pair.First.InputReady != pair.Second.InputReady
            || !pair.First.Screens.SequenceEqual(pair.Second.Screens))) RenderPage();
    }

    private Control BuildConsole()
    {
        int online = _connections?.OnlinePeers.Length ?? 0;
        var heading = PageHeader("控制台", null, Pill("设备屏幕布局", _theme.Surface));
        var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("1.5*,*,0.75*"), ColumnSpacing = 20 };
        summary.Children.Add(Horizontal(11, PlatformTile(OperatingSystem.IsMacOS(), 34), Summary("当前控制目标", ControlTarget, out _consoleTarget)));
        var status = SummaryColumn(Summary("连接状态", online > 0 ? "已连接" : "尚未连接设备", out _consoleConnection));
        Grid.SetColumn(status, 1);
        summary.Children.Add(status);
        var count = SummaryColumn(Summary("在线设备", $"{online + 1} 台", out _consoleOnline));
        Grid.SetColumn(count, 2);
        summary.Children.Add(count);
        var statusBar = Frame(summary, _theme.AccentSoft, _theme.Line, new Thickness(14), radius: 12);

        var displays = LocalDisplays();
        var groups = LayoutGroups(displays);
        _consoleGroups = groups;
        var selected = groups.FirstOrDefault(group => group.Id == _selectedGroup) ?? groups.FirstOrDefault();
        var layout = Pair(BuildLayout(groups, selected?.Id), BuildInspector(selected), "*,318");
        return Rows("Auto,Auto,*", heading, statusBar, layout);
    }

    private ScreenGroup[] LayoutGroups(ScreenBounds[] localScreens)
    {
        if (localScreens.Length == 0) return [];
        var localBounds = DeviceScreenLayout.Bounds(localScreens);
        var groups = new List<ScreenGroup> { new(_node?.Id ?? Guid.Empty, _deviceName, localScreens, default, true) };
        foreach (var peer in _trustedPeers.Where(peer => peer.AllowInput))
        {
            var screens = _input?.RemoteScreens(peer.Id);
            if (screens is not { Length: > 0 }) continue;
            var offset = SavedOffset(peer.Id) ?? DeviceScreenLayout.Adjacent(localBounds, DeviceScreenLayout.Bounds(screens), SideFor(peer.Id));
            groups.Add(new(peer.Id, peer.Name, screens, offset, false, _input?.RemoteInputReady(peer.Id) == true));
        }
        return [.. groups];
    }

    private Control Summary(string label, string value, out TextBlock valueText)
    {
        valueText = Text(value, 17, _theme.Ink, FontWeight.Bold, wrap: true);
        return Vertical(4, Text(label, 11, _theme.Muted), valueText);
    }

    private Control SummaryColumn(Control child) => new Border
    {
        Child = child, BorderBrush = _theme.Line, BorderThickness = new Thickness(1, 0, 0, 0),
        Padding = new Thickness(18, 0, 0, 0)
    };

    private Control BuildLayout(ScreenGroup[] groups, Guid? selected)
    {
        var caption = Text("屏幕布局", 14, _theme.Ink, FontWeight.Bold);
        var canvas = new TopologyPreview(groups, id => { _selectedGroup = id; RenderPage(); },
            (id, offset) =>
            {
                _selectedGroup = id;
                var moved = groups.Single(group => group.Id == id);
                var offsets = moved.Local
                    ? groups.Where(group => !group.Local).ToDictionary(group => group.Id,
                        group => DeviceScreenLayout.Subtract(group.Offset, offset))
                    : new Dictionary<Guid, ScreenPoint> { [id] = offset };
                SaveLayout(offsets);
            }, RefreshConsole) { ClipToBounds = true };
        _layoutCanvas = canvas;
        if (groups.Length == 0)
            canvas.Children.Add(Empty("devices", "正在读取本机显示器", "系统识别显示器后会在这里显示。"));
        for (int index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            var tile = new ScreenGroupTile(group, group.Id == selected, _theme.Accent, _theme.Line);
            ToolTip.SetTip(tile, group.InputReady ? group.Name : $"{group.Name} · 键鼠控制暂不可用");
            AutomationProperties.SetName(tile, $"{group.Name}，{group.Screens.Length} 块屏幕");
            canvas.AddGroup(tile, index);
        }
        var canvasLayer = new Grid { Children = { new TopologyGrid(_theme.Surface, _theme.Line), canvas } };
        var framedCanvas = Frame(canvasLayer, _theme.Surface, _theme.Line, new Thickness(0), radius: 10);
        framedCanvas.ClipToBounds = true;
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 11 };
        layout.Children.Add(caption);
        Grid.SetRow(framedCanvas, 1);
        layout.Children.Add(framedCanvas);
        var footer = Pair(Text("拖动任意一块屏幕可移动整台设备，松手后自动贴靠。", 11, _theme.Muted, wrap: true),
            Pill($"{groups.Sum(group => group.Screens.Length)} 块屏幕"));
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        return Card(layout, 13);
    }

    private Control BuildInspector(ScreenGroup? group)
    {
        var details = Vertical(8, InspectorTitle("选中设备组", "devices"));
        if (group is not null)
        {
            details.Children.Add(Text(group.Name, 13, _theme.Ink, FontWeight.Bold, wrap: true));
            if (!group.Local && !group.InputReady)
                details.Children.Add(Text("对方键鼠控制暂不可用。请在对方 KeyLink 中检查「设置 → 输入与快捷键」。",
                    11, _theme.Muted, wrap: true));
            for (int i = 0; i < group.Screens.Length; i++)
            {
                var screen = group.Screens[i];
                details.Children.Add(KeyValue(i == 0 ? "主屏" : $"扩展屏 {i}", $"{screen.Width} × {screen.Height}"));
            }
            details.Children.Add(Rule());
            details.Children.Add(Text("同一设备的屏幕按系统排列一起移动。松开鼠标后保存并同步位置。",
                11, _theme.Muted, wrap: true));
        }
        return ListSection("检查器", details, Pill(group?.Local == true ? "本机" : "设备组"));
    }

    private Control InspectorTitle(string title, string icon) =>
        Horizontal(6, Glyph(icon, 15), Text(title, 12, _theme.Ink, FontWeight.SemiBold));

    private Control Parameter(string label, string value, double fraction)
    {
        var bar = new Grid
        {
            Height = 4,
            ColumnDefinitions =
            {
                new ColumnDefinition(fraction, GridUnitType.Star),
                new ColumnDefinition(1 - fraction, GridUnitType.Star)
            }
        };
        var track = new Border { Background = _theme.Line, CornerRadius = new CornerRadius(2) };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        bar.Children.Add(new Border { Background = _theme.Accent, CornerRadius = new CornerRadius(2) });
        return Vertical(4, KeyValue(label, value), bar);
    }

    private static string PlatformName => OperatingSystem.IsMacOS() ? "macOS" : "Windows";
}
