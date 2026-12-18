using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Views.Themes;
using KeyLink.Desktop.Platform.Input;
using KeyLink.Desktop.Platform.Screenshots;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private enum SettingsSection { General, Input, Topology, Clipboard, Files, Security, Diagnostics, About }

    private sealed record SettingsItem(SettingsSection Section, string Title, string Description, string Icon);

    private static readonly SettingsItem[] SettingsItems =
    [
        new(SettingsSection.General, "通用", "外观与本机偏好", "settings"),
        new(SettingsSection.Input, "输入与快捷键", "控制目标、键盘与鼠标", "keyboard"),
        new(SettingsSection.Topology, "屏幕与跨屏", "屏幕布局与跨屏落点", "devices"),
        new(SettingsSection.Clipboard, "剪贴板", "同步范围与隐私", "clipboard"),
        new(SettingsSection.Files, "文件传输", "接收确认与校验", "transfer"),
        new(SettingsSection.Security, "安全与权限", "设备信任与配对", "security"),
        new(SettingsSection.Diagnostics, "诊断与日志", "运行事件与脱敏摘要", "diagnostics"),
        new(SettingsSection.About, "关于与重置", "应用与运行时信息", "info")
    ];

    private SettingsSection _settingsSection;
    private TextBlock? _macInputStatus;

    private Control BuildSettings()
    {
        var heading = PageHeader("设置", "外观偏好保存在本机。跨设备设置在协同组建立后可用。");
        var nav = Vertical(4);
        foreach (var item in SettingsItems)
        {
            bool chosen = _settingsSection == item.Section;
            var itemText = Vertical(3, Text(item.Title, 12, _theme.Ink, FontWeight.Bold),
                Text(item.Description, 10, _theme.Muted, wrap: true));
            var button = new Button
            {
                Content = Horizontal(8, Glyph(item.Icon, 16, chosen ? _theme.Accent : _theme.Muted), itemText),
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(9, 8), CornerRadius = new CornerRadius(7),
                Background = chosen ? _theme.AccentSoft : Brushes.Transparent,
                BorderBrush = chosen ? _theme.Line : Brushes.Transparent, BorderThickness = new Thickness(1)
            };
            AutomationProperties.SetName(button, item.Title);
            AutomationProperties.SetAutomationId(button, $"Settings{item.Section}");
            button.Click += (_, _) =>
            {
                _settingsSection = item.Section;
                RenderPage();
            };
            nav.Children.Add(button);
        }

        var active = SettingsItems.First(item => item.Section == _settingsSection);
        var caption = Vertical(3, Text(active.Title, 18, _theme.Ink, FontWeight.Bold), Text(active.Description, 12, _theme.Muted));
        var details = active.Section switch
        {
            SettingsSection.General => BuildThemeSettings(),
            SettingsSection.Input => ListSection("键鼠控制", Vertical(10,
                KeyValue("切换设备", "鼠标触边自动跨屏"),
                BuildInputPermissionStatus(),
                Rule(), BuildScreenshotSetting())),
            SettingsSection.Topology => ListSection("屏幕布局与跨屏", Vertical(10,
                KeyValue("允许左右 / 上下跨屏", "开启 / 开启"),
                KeyValue("屏幕布局", "松手后按方位自动贴靠"),
                KeyValue("跨屏触发", "朝相邻边缘移动时触发"),
                BuildCrossingPositionSetting(),
                Rule(), Action("查看屏幕布局", "devices", () => Navigate(Route.Console)))),
            SettingsSection.Clipboard => ListSection("剪贴板同步", Vertical(10,
                KeyValue("同步状态", _clipboardEnabled ? "已启用" : "未启用"), KeyValue("类型", "文本、图片、文件清单"),
                KeyValue("历史记录", "最近 20 条 · 仅保存在内存"),
                Action("查看剪贴板", "clipboard", () => Navigate(Route.Clipboard)))),
            SettingsSection.Files => ListSection("文件接收", Vertical(10,
                KeyValue("接收确认", "默认逐次确认"), KeyValue("分块完整性校验", "SHA-256"),
                KeyValue("接收入口", "复制文件后在对方设备上接收"), Action("查看传输", "transfer", () => Navigate(Route.Transfer)))),
            SettingsSection.Security => ListSection("信任与连接", Vertical(10,
                KeyValue("协议要求", "TLS 1.3"), KeyValue("配对流程", "双方核对 6 位 SAS"),
                KeyValue("已配对设备", $"{_trustedPeers.Length} 台"), Action("查看安全与配对", "security", () => Navigate(Route.Security)))),
            SettingsSection.Diagnostics => ListSection("日志与诊断", Vertical(10,
                KeyValue("本地日志", "最多 5 个文件，每个 10 MiB"),
                KeyValue("日志目录", _databasePath is null ? "—" : Path.Combine(Path.GetDirectoryName(_databasePath)!, "logs")),
                KeyValue("诊断摘要", "仅包含脱敏状态"),
                Action("打开诊断", "diagnostics", () => Navigate(Route.Diagnostics)))),
            _ => ListSection("关于 KeyLink", Vertical(10,
                KeyValue("平台", $"{PlatformName} {RuntimeInformation.OSArchitecture}"),
                KeyValue("运行时", RuntimeInformation.FrameworkDescription),
                KeyValue("界面框架", "Avalonia UI"),
                Rule(), Action("恢复默认主题", "refresh", () =>
                {
                    if (ReferenceEquals(_theme, ClientTheme.All[0])) ShowMessage("当前已使用默认白蓝主题。");
                    else SelectTheme(ClientTheme.All[0]);
                })))
        };
        var navigation = Card(Scroll(nav), 7);
        return Rows("Auto,*", heading, Pair(navigation, Rows("Auto,*", caption, details), "199,*"));
    }

    private Control BuildInputPermissionStatus()
    {
        if (!OperatingSystem.IsMacOS())
            return Vertical(7, KeyValue("系统输入", _input?.Available == true ? "可用" : "等待授权或解锁"),
                Text("目标电脑操作本机键鼠时，会接回控制。", 12, _theme.Muted, wrap: true));

        _macInputStatus = Text(MacInputStatusText(), 12, _theme.Ink, wrap: true);
        return Vertical(7, Text("系统输入权限", 12, _theme.Ink, FontWeight.SemiBold), _macInputStatus,
            Horizontal(8, Action("请求辅助功能", "keyboard", MacInput.RequestAccessibility),
                Action("请求输入监控", "keyboard", MacInput.RequestInputMonitoring)),
            Horizontal(8, Action("打开辅助功能设置", "settings", async () => await OpenMacPermissionSettings(MacInput.AccessibilitySettings)),
                Action("打开输入监控设置", "settings", async () => await OpenMacPermissionSettings(MacInput.InputMonitoringSettings))),
            Text("请在系统设置中开启 KeyLink。授权后如系统要求重启，请从菜单栏退出 KeyLink 并重新打开。",
                11, _theme.Muted, wrap: true));
    }

    private string MacInputStatusText() => MacInput.ReadinessText(_macInput?.Status ?? MacInput.CheckPermissions());

    private void InitializeMacInputPermissions()
    {
        if (!OperatingSystem.IsMacOS() || MacInput.CheckPermissions() is not { } missing) return;

        _settingsSection = SettingsSection.Input;
        Navigate(Route.Settings);
        if (missing == MacInput.Readiness.InputMonitoring)
        {
            MacInput.RequestInputMonitoring();
            return;
        }

        if (missing == MacInput.Readiness.Permissions) Activated += RequestRemainingMacInputPermission;
        MacInput.RequestAccessibility();
    }

    private void RequestRemainingMacInputPermission(object? sender, EventArgs args)
    {
        var missing = MacInput.CheckPermissions();
        if (missing is MacInput.Readiness.Accessibility or MacInput.Readiness.Permissions) return;

        Activated -= RequestRemainingMacInputPermission;
        if (missing == MacInput.Readiness.InputMonitoring) MacInput.RequestInputMonitoring();
    }

    private async Task OpenMacPermissionSettings(Uri page)
    {
        if (!await Launcher.LaunchUriAsync(page) && !_closing)
            ShowMessage("请打开 macOS「系统设置 → 隐私与安全性」为 KeyLink 授权。");
    }

    private Control BuildCrossingPositionSetting()
    {
        var selection = SettingsComboBox(["按当前坐标", "按屏幕比例"], (int)_crossingPosition);
        AutomationProperties.SetName(selection, "跨屏落点");
        AutomationProperties.SetAutomationId(selection, "CrossingPosition");
        selection.SelectionChanged += (_, _) =>
        {
            if (selection.SelectedIndex >= 0) SelectCrossingPosition((CrossingPositionMode)selection.SelectedIndex);
        };
        return Vertical(5, Pair(Text("跨屏落点", 12, _theme.Ink), selection),
            Text("按当前坐标依照屏幕布局对齐落点，按屏幕比例则保留光标在边缘上的相对位置。", 11, _theme.Muted, wrap: true));
    }

    private Control BuildScreenshotSetting()
    {
        var shortcuts = Enum.GetValues<ScreenshotShortcut>();
        var selection = SettingsComboBox(shortcuts.Select(value => value.Label(OperatingSystem.IsMacOS())), (int)_screenshotShortcut);
        AutomationProperties.SetName(selection, "截图快捷键");
        AutomationProperties.SetAutomationId(selection, "ScreenshotShortcut");
        selection.SelectionChanged += (_, _) =>
        {
            if (selection.SelectedIndex >= 0) SelectScreenshotShortcut(shortcuts[selection.SelectedIndex], selection);
        };
        return Vertical(5, Pair(Text("截图快捷键", 12, _theme.Ink), selection),
            Text("也可从托盘打开截图。点完成后，截图会复制到系统剪贴板。", 11, _theme.Muted, wrap: true));
    }

    private ComboBox SettingsComboBox(IEnumerable<string> options, int current)
    {
        var selection = new ComboBox
        {
            ItemsSource = options,
            SelectedIndex = current,
            MinWidth = 136,
            MinHeight = 32,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 6, 0, 6),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Background = Brushes.White,
            BorderBrush = _theme.Line,
            Foreground = _theme.Ink,
            Resources =
            {
                ["ComboBoxBackgroundPointerOver"] = _theme.Surface,
                ["ComboBoxBorderBrushPointerOver"] = _theme.Accent,
                ["ComboBoxBackgroundPressed"] = _theme.AccentSoft,
                ["ComboBoxBorderBrushPressed"] = _theme.Accent,
                ["ComboBoxBackgroundUnfocused"] = _theme.Surface,
                ["ComboBoxBackgroundBorderBrushFocused"] = _theme.Accent,
                ["ComboBoxForegroundFocused"] = _theme.Ink,
                ["ComboBoxForegroundFocusedPressed"] = _theme.Ink,
                ["ComboBoxDropDownGlyphForeground"] = _theme.Accent,
                ["ComboBoxDropDownGlyphForegroundFocused"] = _theme.Accent,
                ["ComboBoxDropDownGlyphForegroundFocusedPressed"] = _theme.Accent,
                ["ComboBoxDropDownBackground"] = Brushes.White,
                ["ComboBoxDropDownBorderBrush"] = _theme.Line,
                ["ComboBoxDropdownBorderThickness"] = new Thickness(1),
                ["ComboBoxDropdownBorderPadding"] = new Thickness(4),
                ["OverlayCornerRadius"] = new CornerRadius(8),
                ["ComboBoxItemForeground"] = _theme.Ink,
                ["ComboBoxItemBackgroundPointerOver"] = _theme.Surface,
                ["ComboBoxItemForegroundPointerOver"] = _theme.Ink,
                ["ComboBoxItemBackgroundPressed"] = _theme.AccentSoft,
                ["ComboBoxItemForegroundPressed"] = _theme.Accent,
                ["ComboBoxItemBackgroundSelected"] = _theme.AccentSoft,
                ["ComboBoxItemForegroundSelected"] = _theme.Accent,
                ["ComboBoxItemBackgroundSelectedPointerOver"] = _theme.AccentSoft,
                ["ComboBoxItemForegroundSelectedPointerOver"] = _theme.Accent,
                ["ComboBoxItemBackgroundSelectedPressed"] = _theme.AccentSoft,
                ["ComboBoxItemForegroundSelectedPressed"] = _theme.Accent
            }
        };
        selection.Styles.Add(new Style(selector => selector.OfType<ComboBoxItem>())
        {
            Setters = { new Setter(ComboBoxItem.CornerRadiusProperty, new CornerRadius(6)) }
        });
        return selection;
    }

    private Control BuildThemeSettings()
    {
        var choices = ClientTheme.All.Select(ThemeChoice).ToArray();
        var grid = Vertical(10, Across(choices[..3]), Across(choices[3..]));
        return ListSection("界面主题", grid, Pill($"当前：{_theme.Name}", _theme.AccentSoft, _theme.Accent));
    }

    private Control ThemeChoice(ClientTheme choice)
    {
        var palette = new Grid { RowDefinitions = new RowDefinitions("8,*"),
            ColumnDefinitions = new ColumnDefinitions("0.75*,1.35*,0.35*"), Height = 35 };
        var header = new Border { Background = choice.Header, CornerRadius = new CornerRadius(5, 5, 0, 0) };
        var sidebar = new Border { Background = choice.Sidebar, CornerRadius = new CornerRadius(0, 0, 0, 5) };
        var body = new Border { Background = choice.Page };
        var accent = new Border { Background = choice.Accent, CornerRadius = new CornerRadius(0, 0, 5, 0) };
        Grid.SetColumnSpan(header, 3);
        Grid.SetRow(sidebar, 1);
        Grid.SetRow(body, 1);
        Grid.SetRow(accent, 1);
        Grid.SetColumn(body, 1);
        Grid.SetColumn(accent, 2);
        palette.Children.AddRange([header, sidebar, body, accent]);
        var active = ReferenceEquals(_theme, choice);
        var label = Text(choice.Name, 12, _theme.Ink, FontWeight.SemiBold);
        Control contents = active ? Pair(label, Glyph("check", 14)) : label;
        var button = new Button
        {
            Content = Vertical(7, palette, contents), Padding = new Thickness(8), CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = active ? _theme.AccentSoft : Brushes.White, BorderBrush = active ? _theme.Accent : _theme.Line,
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetName(button, choice.Name);
        button.Click += (_, _) => SelectTheme(choice);
        return button;
    }
}
