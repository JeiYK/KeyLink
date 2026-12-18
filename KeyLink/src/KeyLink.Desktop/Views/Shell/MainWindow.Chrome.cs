using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.VisualTree;
using KeyLink.Desktop.Views.Controls;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private enum Route { Console, Devices, Clipboard, Transfer, Security, Diagnostics, Settings }

    private sealed record NavigationItem(Route Route, string Id, string Label, string Icon);

    private static readonly NavigationItem[] Navigation =
    [
        new(Route.Console, "NavConsole", "控制台", "overview"),
        new(Route.Devices, "NavDevices", "设备列表", "devices"),
        new(Route.Clipboard, "NavClipboard", "剪贴板", "clipboard"),
        new(Route.Transfer, "NavTransfer", "文件传输", "transfer"),
        new(Route.Security, "NavSecurity", "安全与配对", "security"),
        new(Route.Diagnostics, "NavDiagnostics", "诊断", "diagnostics"),
        new(Route.Settings, "NavSettings", "设置", "settings")
    ];

    private static readonly IBrush WarningInk = SolidColorBrush.Parse("#95430A");
    private static readonly IBrush WarningSurface = SolidColorBrush.Parse("#FBF1E2");
    private static readonly IBrush SuccessInk = SolidColorBrush.Parse("#15803D");
    private static readonly IBrush SuccessSurface = SolidColorBrush.Parse("#EAF6EE");

    private Border? _discoveryBadge;
    private Button? _selectedNavButton;

    private void InitializeWindowChrome()
    {
        if (OperatingSystem.IsWindows() && !Design.IsDesignMode)
        {
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaToDecorationsHint = true;
        }
        if (!Design.IsDesignMode) InitializeWindowResize();

        var maximize = this.FindControl<Button>("MaximizeButton")!;
        PropertyChanged += (_, change) =>
        {
            if (change.Property != WindowStateProperty) return;

            bool maximized = WindowState == WindowState.Maximized;
            maximize.Classes.Set("restore", maximized);
            AutomationProperties.SetName(maximize, maximized ? "还原窗口" : "最大化窗口");
            ToolTip.SetTip(maximize, maximized ? "还原" : "最大化");
        };
    }

    private void TitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        e.Handled = true;
        if (e.ClickCount == 2)
        {
            ToggleWindowMaximized();
        }
        else
        {
            BeginMoveDrag(e);
        }
    }

    private void MinimizeWindow(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void ToggleWindowMaximized(object? sender, RoutedEventArgs e) => ToggleWindowMaximized();

    private void ToggleWindowMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow(object? sender, RoutedEventArgs e) => Close();

    internal void RestoreFromTray()
    {
        if (_closing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        (OwnedWindows.LastOrDefault(window => window.IsVisible) ?? this).Activate();
    }

    private void ApplyTheme()
    {
        Resources["PageBrush"] = _theme.Page;
        Resources["HeaderBrush"] = _theme.Header;
        Resources["SidebarBrush"] = _theme.Sidebar;
        Resources["SidebarLineBrush"] = _theme.SidebarLine;
        Resources["SidebarCardBrush"] = _theme.SidebarCard;
        Resources["SidebarActiveBrush"] = _theme.SidebarActive;
        Resources["SurfaceBrush"] = _theme.Surface;
        Resources["LineBrush"] = _theme.Line;
        Resources["InkBrush"] = _theme.Ink;
        ApplyWindowControlColors(this);
        BuildChrome();
        RenderPage();
    }

    private void ApplyWindowControlColors(Window window)
    {
        window.Resources["WindowControlInkBrush"] = _theme.Muted;
        window.Resources["WindowControlHoverBrush"] = _theme.Surface;
        window.Resources["WindowControlHoverInkBrush"] = _theme.Ink;
        window.Resources["WindowControlDangerBrush"] = _theme.Danger;
        window.Resources["WindowControlFocusBrush"] = _theme.Accent;
    }

    private void BuildChrome()
    {
        var hotkeys = Action("快捷键", "keyboard", () =>
        {
            _settingsSection = SettingsSection.Input;
            Navigate(Route.Settings);
        });
        hotkeys.Background = _theme.Surface;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        top.Children.Add(Horizontal(13, Glyph("group", 17, _theme.SidebarAccent),
            Text("KeyLink 协同组", 13, _theme.SidebarInk, FontWeight.SemiBold),
            new Border { Width = 1, Height = 17, Background = _theme.SidebarLine },
            Horizontal(6, Dot(_theme.SidebarMuted), Text("仅本机", 12, _theme.SidebarMuted)),
            Text("1 台在线", 12, _theme.SidebarMuted)));
        Grid.SetColumn(hotkeys, 1);
        top.Children.Add(hotkeys);
        this.FindControl<ContentControl>("TopBarHost")!.Content = top;
        UpdateNavigation();
        UpdateLocalCard();
    }

    private void UpdateNavigation()
    {
        var stack = Vertical(2, Text("协同组", 11, _theme.SidebarMuted, margin: new Thickness(6, 0, 0, 5)),
            Frame(Horizontal(9, Tile("group", 32, _theme.SidebarActive, _theme.SidebarAccent),
                Vertical(3, Text("KeyLink 协同组", 13, _theme.SidebarInk, FontWeight.Bold),
                    Horizontal(6, Dot(_theme.SidebarMuted), Text("尚未连接其他设备", 10, _theme.SidebarMuted)))),
                _theme.SidebarCard, _theme.SidebarLine, new Thickness(9), radius: 12));
        foreach (var item in Navigation)
        {
            if (item.Route is Route.Console or Route.Security)
            {
                string label = item.Route == Route.Console ? "工作台" : "协同管理";
                stack.Children.Add(Text(label, 10, _theme.SidebarMuted, FontWeight.SemiBold,
                    margin: new Thickness(10, 14, 0, 4)));
            }

            bool selected = item.Route == _route;
            var ink = selected ? _theme.SidebarInk : _theme.SidebarMuted;
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            content.Children.Add(Horizontal(10, Glyph(item.Icon, 17, selected ? _theme.SidebarAccent : ink),
                Text(item.Label, 13, ink, selected ? FontWeight.SemiBold : FontWeight.Normal)));
            if (item.Route == Route.Devices)
            {
                _discoveryBadge = Frame(Text("", 10, WarningInk, FontWeight.SemiBold), WarningSurface,
                    null, new Thickness(5, 1), radius: 5);
                _discoveryBadge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(_discoveryBadge, 1);
                content.Children.Add(_discoveryBadge);
            }
            var button = new Button
            {
                Content = content,
                Background = selected ? _theme.SidebarActive : Brushes.Transparent,
                BorderBrush = selected ? _theme.SidebarLine : Brushes.Transparent,
                BorderThickness = new Thickness(1)
            };
            button.Classes.Add("nav");
            if (selected) button.Classes.Add("active");
            AutomationProperties.SetName(button, item.Label);
            AutomationProperties.SetAutomationId(button, item.Id);
            button.Click += (_, _) =>
            {
                bool keepFocus = button.IsFocused;
                Navigate(item.Route);
                if (keepFocus) _selectedNavButton?.Focus();
            };

            if (selected)
            {
                _selectedNavButton = button;
                var indicator = new Border
                {
                    Width = 2, Height = 18, Background = _theme.SidebarAccent, CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
                };
                stack.Children.Add(new Grid { Children = { button, indicator } });
            }
            else stack.Children.Add(button);
        }
        this.FindControl<ContentControl>("NavigationHost")!.Content = stack;
        UpdateDiscoveryBadge();
    }

    private void UpdateDiscoveryBadge()
    {
        if (_discoveryBadge is null) return;
        int count = UnpairedDevices.Length;
        _discoveryBadge.IsVisible = count > 0;
        ((TextBlock)_discoveryBadge.Child!).Text = count.ToString();
        AutomationProperties.SetName(_discoveryBadge, $"发现 {count} 台待配对设备");
    }

    private void UpdateLocalCard()
    {
        var local = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        local.Children.Add(Tile("devices", 30, _theme.SidebarActive, _theme.SidebarAccent));
        var name = Text(_deviceName, 12, _theme.SidebarInk, FontWeight.Bold);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(name, _deviceName);
        var address = Text(_localIp, 10, _theme.SidebarMuted);
        address.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(address, _localIp);
        var tag = Text("本机", 10, _theme.SidebarMuted);
        var identity = Vertical(3, name, Pair(address, tag));
        Grid.SetColumn(identity, 1);
        local.Children.Add(identity);
        this.FindControl<ContentControl>("LocalHost")!.Content =
            Frame(local, _theme.SidebarCard, _theme.SidebarLine, new Thickness(8, 9), radius: 10);
    }

    private void Navigate(Route route)
    {
        if (_route != route)
        {
            _route = route;
            UpdateNavigation();
        }
        RenderPage();
    }

    private void RenderPage()
    {
        _discoveryList = null;
        _discoveryBanner = null;
        _discoveryCount = null;
        _diagnosticsBody = null;
        _pageHost.Content = _route switch
        {
            Route.Devices => BuildDevices(),
            Route.Clipboard => BuildClipboard(),
            Route.Transfer => BuildTransfer(),
            Route.Security => BuildSecurity(),
            Route.Diagnostics => BuildDiagnostics(),
            Route.Settings => BuildSettings(),
            _ => BuildConsole()
        };
    }

    private Grid PageHeader(string title, string? description, params Control[] actions)
    {
        var heading = Text(title, 25, _theme.Ink, FontWeight.Bold);
        var intro = description is null ? Vertical(4, heading) : Vertical(4, heading, Text(description, 12, _theme.Muted, wrap: true));
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12,
            Margin = new Thickness(0, 2, 0, 3), MinHeight = description is null ? 42 : 52
        };
        intro.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(intro);
        var buttons = Horizontal(8, actions);
        Grid.SetColumn(buttons, 1);
        row.Children.Add(buttons);
        return row;
    }

    private Button Action(string label, string icon, Action? invoke = null, bool primary = false, string? unavailable = null)
    {
        bool emphasized = primary && invoke is not null;
        var foreground = invoke is null ? _theme.Muted : emphasized ? Brushes.White : _theme.Ink;
        var button = new Button
        {
            Content = Horizontal(6, Glyph(icon, 14, foreground), Text(label, 12, foreground, FontWeight.SemiBold)),
            Background = emphasized ? _theme.Accent : Brushes.White,
            Foreground = foreground,
            BorderBrush = emphasized ? _theme.Accent : _theme.Line,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(8),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            IsEnabled = invoke is not null,
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("action");
        if (emphasized)
        {
            button.Resources["ButtonBackgroundPointerOver"] = _theme.AccentHover;
            button.Resources["ButtonBorderBrushPointerOver"] = _theme.AccentHover;
            button.Resources["ButtonForegroundPointerOver"] = foreground;
            button.Resources["ButtonBackgroundPressed"] = _theme.AccentPressed;
            button.Resources["ButtonBorderBrushPressed"] = _theme.AccentPressed;
            button.Resources["ButtonForegroundPressed"] = foreground;
        }
        AutomationProperties.SetName(button, label);
        if (invoke is not null) button.Click += (_, _) => invoke();
        if (unavailable is not null)
        {
            ToolTip.SetTip(button, unavailable);
            ToolTip.SetShowOnDisabled(button, true);
            AutomationProperties.SetHelpText(button, unavailable);
        }
        return button;
    }

    private Control Section(string title, Control body, Control? aside = null)
    {
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        top.Children.Add(Horizontal(7,
            new Border { Width = 3, Height = 13, CornerRadius = new CornerRadius(2), Background = _theme.Accent },
            Text(title, 14, _theme.Ink, FontWeight.Bold)));
        if (aside is not null)
        {
            Grid.SetColumn(aside, 1);
            top.Children.Add(aside);
        }
        return Card(Rows("Auto,Auto,*", top, Rule(), body), 15);
    }

    private Control ListSection(string title, Control list, Control? aside = null) => Section(title, Scroll(list), aside);

    private Control Notice(string icon, string title, string message, Control? aside = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        row.Children.Add(Tile(icon, 30, _theme.AccentSoft, _theme.Accent));
        var content = Vertical(3, Text(title, 12, _theme.Ink, FontWeight.Bold), Text(message, 11, _theme.Muted, wrap: true));
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        if (aside is not null)
        {
            Grid.SetColumn(aside, 2);
            row.Children.Add(aside);
        }
        return Frame(row, _theme.Surface, _theme.Line, new Thickness(12, 9), radius: 9);
    }

    private Control Empty(string icon, string title, string description, double height = 118)
    {
        var message = Text(description, 12, _theme.Muted, wrap: true);
        message.TextAlignment = TextAlignment.Center;
        message.MaxWidth = 410;
        var inner = Vertical(7, Tile(icon, 34, _theme.AccentSoft, _theme.Accent),
            Text(title, 13, _theme.Ink, FontWeight.SemiBold), message);
        foreach (var child in inner.Children) child.HorizontalAlignment = HorizontalAlignment.Center;
        inner.VerticalAlignment = VerticalAlignment.Center;
        inner.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { MinHeight = height, Padding = new Thickness(12), Child = inner };
    }

    private Control Metric(string title, string icon, string value, string detail)
    {
        var iconRow = Horizontal(7, Glyph(icon, 15, _theme.Accent), Text(title, 12, _theme.Muted, FontWeight.SemiBold));
        return Card(Vertical(7, iconRow, Text(value, 21, _theme.Ink, FontWeight.Bold, wrap: true),
            Text(detail, 11, _theme.Muted, wrap: true)), 14);
    }

    private Control KeyValue(string label, string value) => Pair(
        Text(label, 12, _theme.Ink, wrap: true), Text(value, 12, _theme.Muted, FontWeight.SemiBold, wrap: true));

    private Border Pill(string label, IBrush? background = null, IBrush? color = null, bool dot = false)
    {
        var labelText = Text(label, 11, color ?? _theme.Muted, FontWeight.SemiBold);
        return Frame(dot ? Horizontal(5, Dot(color ?? _theme.Muted), labelText) : labelText,
            background ?? _theme.Surface, null, new Thickness(7, 3), radius: 6);
    }

    private Border Card(Control child, double padding = 15) =>
        Frame(child, Brushes.White, _theme.Line, new Thickness(padding), radius: 12);

    private Border Rule() => new() { Height = 1, Background = _theme.Line, Opacity = 0.65 };

    private Border PlatformTile(bool isMac, double size) => Tile(isMac ? "mac" : "windows", size, _theme.Surface, _theme.Ink);

    private Border Tile(string icon, double size, IBrush background, IBrush ink) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.26),
        Background = background, Child = Glyph(icon, size * 0.5, ink)
    };

    private UiGlyph Glyph(string name, double size, IBrush? ink = null) => new(name, ink ?? _theme.Accent, size)
    {
        Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    private static Border Dot(IBrush ink) => new()
    {
        Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = ink,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Border Frame(Control child, IBrush background, IBrush? line, Thickness padding, double radius) => new()
    {
        Child = child, Background = background, BorderBrush = line,
        BorderThickness = new Thickness(line is null ? 0 : 1), Padding = padding, CornerRadius = new CornerRadius(radius)
    };

    private static TextBlock Text(string value, double size, IBrush color, FontWeight? weight = null,
        bool wrap = false, Thickness margin = default) => new()
    {
        Text = value, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeight.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = margin,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static StackPanel Horizontal(double spacing, params Control[] children)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.AddRange(children);
        return stack;
    }

    private static StackPanel Vertical(double spacing, params Control[] children)
    {
        var stack = new StackPanel { Spacing = spacing };
        stack.Children.AddRange(children);
        return stack;
    }

    private static Grid Rows(string sizes, params Control[] children)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions(sizes), RowSpacing = 10 };
        for (int index = 0; index < children.Length; index++)
        {
            Grid.SetRow(children[index], index);
            grid.Children.Add(children[index]);
        }
        return grid;
    }

    private static Grid Pair(Control main, Control aside, string columns = "*,Auto")
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 10 };
        Grid.SetColumn(aside, 1);
        row.Children.Add(main);
        row.Children.Add(aside);
        return row;
    }

    private static Grid Across(params Control[] children)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(',', children.Select(_ => "*"))),
            ColumnSpacing = 10
        };
        for (int index = 0; index < children.Length; index++)
        {
            Grid.SetColumn(children[index], index);
            grid.Children.Add(children[index]);
        }
        return grid;
    }

    private static ScrollViewer Scroll(Control body) => new()
    {
        Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
}
