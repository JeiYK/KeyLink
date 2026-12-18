using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KeyLink.Core;
using Microsoft.Data.Sqlite;
using KeyLink.Desktop.Collaboration.Clipboard;
using KeyLink.Desktop.Views.Controls;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private bool _clipboardEnabled;
    private ClipboardTypes _clipboardTypes = ClipboardTypes.All;

    private void ToggleClipboard()
    {
        _clipboardEnabled = !_clipboardEnabled;
        if (!TrySavePreferences(_discoverySubnets))
        {
            _clipboardEnabled = !_clipboardEnabled;
            ShowMessage("无法保存剪贴板设置。");
            return;
        }
        _clipboardSync?.SetEnabled(_clipboardEnabled);
        if (_route == Route.Settings) RenderPage();
    }

    private Control BuildClipboard()
    {
        var sync = _clipboardSync;
        int count = sync?.Records.Count ?? 0;
        var heading = PageHeader("剪贴板", "跨设备同步文本、图片与文件清单。",
            Pill(_clipboardEnabled ? "同步已启用" : "同步未启用", _clipboardEnabled ? SuccessSurface : WarningSurface,
                _clipboardEnabled ? SuccessInk : WarningInk, dot: true));

        var session = Vertical(7,
            Pair(Horizontal(7, new Border { Width = 3, Height = 13, CornerRadius = new CornerRadius(2), Background = _theme.Accent },
                Text("本次记录", 14, _theme.Ink, FontWeight.Bold), Pill($"{count} 条")),
                Action("清空本次记录", "trash", count > 0 ? () => ConfirmClearClipboard(sync!) : null)),
            Text($"最多 {ClipboardCollaboration.HistoryLimit} 条 · 仅内存 · 退出即清", 11, _theme.Muted));
        if (!_clipboardEnabled)
            session.Children.Add(Frame(Text("剪贴板同步已暂停，已有记录仍可复制。", 11, WarningInk, wrap: true),
                WarningSurface, null, new Thickness(9, 6), 8));
        session.Children.Add(Rule());
        var list = count == 0
            ? Empty("clipboard", "本次记录为空", "开启剪贴板同步后，复制文本、图片或文件。", 225)
            : Vertical(7, sync!.Records.Select(record => BuildClipboardRecord(sync, record)).ToArray());
        var records = Card(Rows("Auto,*", session, Scroll(list)), 13);

        var toggle = ClipboardSwitch("剪贴板同步总开关", _clipboardEnabled, sync is not null, _ =>
        {
            ToggleClipboard();
            return _clipboardEnabled;
        });
        bool editable = sync is not null && _clipboardEnabled;
        var policy = Vertical(9,
            Pair(Vertical(4, Text("剪贴板同步", 12, _theme.Ink, FontWeight.SemiBold),
                Text(!_clipboardEnabled ? "已暂停" : sync is { ConnectedCount: > 0 }
                    ? $"{sync.ConnectedCount} 台设备可同步" : "等待已配对设备启用同步", 11, _theme.Muted, wrap: true)), toggle),
            Rule(), Text("同步类型", 11, _theme.Muted, FontWeight.SemiBold),
            ClipboardTypeRow("文本", ClipboardTypes.Text, editable),
            ClipboardTypeRow("图片", ClipboardTypes.Image, editable),
            ClipboardTypeRow("文件清单", ClipboardTypes.Files, editable),
            Rule(), Text("设备允许", 11, _theme.Muted, FontWeight.SemiBold));
        if (_trustedPeers.Length == 0)
            policy.Children.Add(Text("暂无已配对设备。", 11, _theme.Muted));
        foreach (var peer in _trustedPeers)
            policy.Children.Add(Pair(Horizontal(6, PlatformTile(peer.IsMac, 21),
                Text(peer.Name, 11, _theme.Ink, wrap: true)),
                ClipboardSwitch($"允许 {peer.Name} 同步剪贴板", peer.AllowClipboard, editable && _databasePath is not null,
                    value => SetClipboardPermission(peer, value))));
        policy.Children.Add(Text("远端文件先同步清单，接收完成后即可复制实际文件。", 11, _theme.Muted, wrap: true));
        if (sync?.LastError is { } error)
            policy.Children.Add(Text(error, 11, WarningInk, wrap: true));
        if (sync?.TransferStatus is { } status)
            policy.Children.Add(Text(status, 11, _theme.Muted, wrap: true));
        var side = ListSection("同步策略", policy,
            Pill(_clipboardEnabled ? "已开启" : "已关闭", _clipboardEnabled ? SuccessSurface : _theme.Surface,
                _clipboardEnabled ? SuccessInk : _theme.Muted));
        var body = Pair(records, side, "3*,2*");
        body.ColumnDefinitions[1].MaxWidth = 280;
        return Rows("Auto,*", heading, body);
    }

    private Control ClipboardTypeRow(string name, ClipboardTypes type, bool editable) =>
        Pair(Text(name, 11, _theme.Ink), ClipboardSwitch($"同步{name}", _clipboardTypes.HasFlag(type), editable, value =>
        {
            var previous = _clipboardTypes;
            _clipboardTypes = value ? previous | type : previous & ~type;
            if (TrySavePreferences(_discoverySubnets))
                _clipboardSync?.SetAllowedTypes(_clipboardTypes);
            else
            {
                _clipboardTypes = previous;
                ShowMessage("无法保存剪贴板设置。");
            }
            return _clipboardTypes.HasFlag(type);
        }));

    private static ToggleSwitch ClipboardSwitch(string name, bool enabled, bool editable, Func<bool, bool> change)
    {
        var toggle = new ToggleSwitch { IsChecked = enabled, IsEnabled = editable, OnContent = null, OffContent = null };
        Avalonia.Automation.AutomationProperties.SetName(toggle, name);
        bool updating = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (updating) return;
            updating = true;
            try { toggle.IsChecked = change(toggle.IsChecked == true); }
            finally { updating = false; }
        };
        return toggle;
    }

    private bool SetClipboardPermission(TrustedPeer peer, bool allowed)
    {
        if (_databasePath is null || peer.AllowClipboard == allowed) return peer.AllowClipboard;
        try
        {
            new KeyLink.Storage.NodeStore(_databasePath).SetPeerClipboardPermission(peer.Id, peer.Fingerprint, allowed);
            _trustedPeers = _trustedPeers.Select(item => item.Id == peer.Id ? item with { AllowClipboard = allowed } : item).ToArray();
            _connections?.Update(_trustedPeers, _visibleDevices);
            _clipboardSync?.ConnectionsChanged();
            return allowed;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage("无法保存该设备的剪贴板权限。");
            return peer.AllowClipboard;
        }
    }

    private Control BuildClipboardRecord(ClipboardCollaboration sync, ClipboardCollaboration.ClipRecord record)
    {
        var content = record.Content!;
        string kind;
        Border icon;
        Control preview;
        Control? detail = null;
        Button action;
        if (content.FileList is { } files)
        {
            kind = "文件";
            icon = Tile("folder", 32, WarningSurface, WarningInk);
            preview = ClipboardText(record, 2);
            detail = Text($"{files.Entries.Count} 个文件", 11, _theme.Muted);
        }
        else if (content.Text is not null)
        {
            kind = "文本";
            var letter = Text("T", 13, _theme.Ink, FontWeight.Bold);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            icon = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = _theme.Surface,
                Child = letter };
            preview = ClipboardText(record, 3);
        }
        else
        {
            kind = "图片";
            icon = Tile("image", 32, _theme.AccentSoft, _theme.Accent);
            preview = new ClipboardImagePreview(record, _theme.Surface, _theme.Line, _theme.Muted);
        }
        if (content.FileList is { } list && record.Paths is null)
        {
            var offer = sync.Offers.FirstOrDefault(item => item.Channel.PeerId == record.Peer
                && item.List.OfferId == list.OfferId);
            action = Action("接收文件", "download", offer is null || sync.ReceivingFiles ? null : () => ReceiveClipboardFiles(offer),
                primary: true, unavailable: offer is null ? "清单已失效，请让对方重新复制。"
                    : sync.ReceivingFiles ? "正在接收文件。" : null);
        }
        else
        {
            action = Action("复制本机", "copy", async () =>
            {
                if (await sync.CopyToLocalAsync(record)) ShowMessage("已复制到本机剪贴板");
            });
        }

        var origin = Text(record.Peer is { } peer ? PeerName(peer) : "本机", 11, _theme.Muted);
        origin.TextTrimming = TextTrimming.CharacterEllipsis;
        var title = Pair(Text(kind, 12, _theme.Ink, FontWeight.Bold), origin, "Auto,*");
        var header = Pair(title, Text($"{record.Time:HH:mm:ss}", 10, _theme.Muted));
        var foot = Pair(detail ?? new Border(), action);
        icon.VerticalAlignment = VerticalAlignment.Top;
        return Frame(Pair(icon, Vertical(6, header, preview, foot), "Auto,*"),
            _clipboardEnabled ? Brushes.White : _theme.Surface, _theme.Line, new Thickness(10, 9), 12);
    }

    private Control ClipboardText(ClipboardCollaboration.ClipRecord record, int lines)
    {
        var preview = new ClipboardTextPreview(record, lines)
        {
            FontSize = 12, Foreground = _theme.Ink, TextWrapping = TextWrapping.Wrap, MaxLines = lines, ClipToBounds = true
        };
        return Frame(preview, _theme.Surface, _theme.Line, new Thickness(8, 6), 8);
    }

    private async void ConfirmClearClipboard(ClipboardCollaboration sync)
    {
        if (await ConfirmAsync("清空本次记录", "清空本次记录？",
            "清空后无法恢复，系统剪贴板中的内容仍可粘贴。", "清空", "trash", 380))
        {
            sync.ClearRecords();
            ShowMessage("已清空本次记录");
        }
    }
}
