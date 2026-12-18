using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KeyLink.Network;
using KeyLink.Protocol.V2;
using KeyLink.Desktop.Diagnostics;
using KeyLink.Desktop.Platform.Input;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private const int DiagnosticCapacity = 64;
    private readonly List<DiagnosticEntry> _events = [];
    private sealed record DiagnosticEntry(DateTimeOffset Time, string Code, string Source, string Message, bool Warning);

    private void AddDiagnostic(string code, string source, string message, bool warning = false)
    {
        if (_events.Count == DiagnosticCapacity) _events.RemoveAt(0);
        var entry = new DiagnosticEntry(DateTimeOffset.UtcNow, code, source, message, warning);
        _events.Add(entry);
        _diagnosticLog?.Record(new DiagnosticEvent(entry.Time, entry.Code, entry.Warning));
        _diagnosticEventsVersion++;
    }

    private sealed record DiagnosticView(ContentControl Metrics, ContentControl Connections, ContentControl Latency, StackPanel Events);

    private DiagnosticView? _diagnosticsBody;
    private bool _warningsOnly;
    private bool _exportingDiagnostics;
    private long _diagnosticEventsVersion, _renderedDiagnosticEventsVersion;
    private (string Code, long Time) _lastInputRejection;
    private readonly DispatcherTimer _diagnosticTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DiagnosticLog? _diagnosticLog;
    private DiagnosticSnapshot? _lastDiagnostics;

    private DiagnosticSnapshot CaptureDiagnostics()
    {
        var input = _input;
        var sync = _clipboardSync;
        return new DiagnosticSnapshot(
            $"{PlatformName} {RuntimeInformation.OSArchitecture}",
            typeof(App).Assembly.GetName().Version?.ToString() ?? "—",
            RuntimeInformation.FrameworkDescription,
            _storeError is not null ? "异常" : _node is null ? "启动中" : "V2 已加载",
            DiscoveryStatusText, _pairing?.Port, _visibleDevices.Length, _rateLimitedPackets,
            _connections?.GetDiagnostics() ?? default,
            input?.Recovering == true ? "重同步中" : input?.Preparing == true ? "建立中" :
                input?.Target is not null ? "控制远端" : input?.Source is not null ? "接收远程输入" : "本机",
            input?.Available == true, input?.LastHandoffMilliseconds, input?.ResyncRequests ?? 0,
            _clipboardEnabled, sync?.ConnectedCount ?? 0, sync?.LastError is not null,
            sync?.SendingFiles == true, sync?.ReceivingFiles == true, sync?.Offers.Count ?? 0, sync?.CompletedTransfers ?? 0,
            _diagnosticLog?.WriteFailed == true);
    }

    private void RefreshDiagnosticState(bool force = false)
    {
        if (_closing) return;
        if (_route == Route.Settings && _settingsSection == SettingsSection.Input && _macInputStatus is { } status)
            status.Text = MacInputStatusText();
        var snapshot = CaptureDiagnostics();
        if (_lastDiagnostics is { } previous)
        {
            if (snapshot.Connections.Interactive != previous.Connections.Interactive)
                AddDiagnostic("connection.count_changed", "可信连接", $"交互通道已连接 {snapshot.Connections.Interactive} 台设备。",
                    warning: snapshot.Connections.Interactive < previous.Connections.Interactive);
            if (snapshot.Connections.Reconnects != previous.Connections.Reconnects)
                AddDiagnostic("connection.reconnected", "可信连接", $"本次运行成功重连 {snapshot.Connections.Reconnects} 次。");
            if (snapshot.InputMode != previous.InputMode)
                AddDiagnostic("input.state_changed", "键鼠", $"输入状态：{snapshot.InputMode}。");
            if (snapshot.ResyncRequests != previous.ResyncRequests)
                AddDiagnostic("input.resync_requested", "键鼠", $"本次运行已请求 {snapshot.ResyncRequests} 次输入重同步。", warning: true);
            if (snapshot.CompletedTransfers != previous.CompletedTransfers)
                AddDiagnostic("transfer.completed", "文件传输", $"本次运行已完成 {snapshot.CompletedTransfers} 项传输。");
        }

        bool changed = _lastDiagnostics != snapshot || _renderedDiagnosticEventsVersion != _diagnosticEventsVersion;
        _lastDiagnostics = snapshot;
        if (_diagnosticsBody is { } view && (force || changed))
        {
            UpdateDiagnosticsPage(view, snapshot);
            if (force || _renderedDiagnosticEventsVersion != _diagnosticEventsVersion) PopulateEvents(view.Events);
            _renderedDiagnosticEventsVersion = _diagnosticEventsVersion;
        }
    }

    private void RecordInputEnded(SessionEndReason reason)
    {
        if (_closing) return;
        bool warning = reason is not (SessionEndReason.SessionEndReturnLocal or SessionEndReason.SessionEndLocalPreempt
            or SessionEndReason.SessionEndMappingChanged or SessionEndReason.SessionEndAppExit);
        var detail = reason switch
        {
            SessionEndReason.SessionEndReturnLocal => "鼠标已回到本机。",
            SessionEndReason.SessionEndLocalPreempt => "目标设备已用本机键鼠接回控制。",
            SessionEndReason.SessionEndMappingChanged => "屏幕布局已变化，结束旧输入会话。",
            SessionEndReason.SessionEndLeaseExpired or SessionEndReason.SessionEndPeerOffline => "连接失效，已结束远程输入会话。",
            SessionEndReason.SessionEndResyncTimeout or SessionEndReason.SessionEndResyncFailed => "输入重同步失败，已结束远程输入会话。",
            SessionEndReason.SessionEndTargetPermissionDenied => "目标设备的键鼠输入当前不可用。",
            _ => $"远程输入会话已结束（原因 {(int)reason}）。"
        };
        AddDiagnostic($"input.ended.{(int)reason}", "键鼠", detail, warning);
    }

    private void RecordInputRejected(ErrorCode reason, string detail, bool local)
    {
        if (_closing) return;
        // Only display known reason identifiers. Never copy unrecognized peer text into diagnostics.
        var (code, message) = (reason, detail) switch
        {
            (ErrorCode.TargetPermissionDenied, _) when local && _macInput?.Status is { } status && status != MacInput.Readiness.Ready
                => ("system-input", MacInput.ReadinessText(status) + "。"),
            (ErrorCode.TargetPermissionDenied, _) => ("system-input", "系统键鼠输入尚未就绪，请查看接收端的输入权限。"),
            (ErrorCode.TargetLocked, "screenshot") => ("screenshot", "接收端正在截图，请完成或退出截图后重试。"),
            (ErrorCode.TargetBusy, "local-input") => ("local-input", "接收端正在使用本机键鼠，松开按键和鼠标按钮后稍等再试。"),
            (ErrorCode.TargetBusy, "pending-release") => ("pending-release", "接收端正在释放上一次会话的按键，请稍后重试。"),
            (ErrorCode.TargetBusy, _) => ("busy", "接收端已有输入会话，请结束后重试。"),
            (ErrorCode.TargetUnavailable, "display-changed") => ("display-changed", "跨屏落点与接收端屏幕布局不符，请检查控制台布局。"),
            (ErrorCode.InternalError, "cursor-move") => ("cursor-move", "接收端系统未能移动鼠标到跨屏落点。"),
            (ErrorCode.InternalError, "pressed-state") => ("pressed-state", "接收端未能应用跨屏时按住的键或鼠标按钮。"),
            (ErrorCode.InvalidInputEvent, _) => ("invalid-input", "接收端收到了无效的按键或鼠标按钮状态。"),
            _ => ("unspecified", "接收端未提供详细原因。")
        };
        var prefix = local ? "本机拒绝了远程输入。" : "目标设备拒绝了输入会话。";
        var eventCode = $"input.rejected.{(local ? "local" : "remote")}.{code}";
        long now = Environment.TickCount64;
        if (_lastInputRejection.Code == eventCode && now - _lastInputRejection.Time < 2000) return;
        _lastInputRejection = (eventCode, now);
        AddDiagnostic(eventCode, "键鼠", prefix + message, warning: true);
    }

    private Control BuildDiagnostics()
    {
        var heading = PageHeader("诊断", "查看连接、会话、设备发现和本次运行事件。",
            Action("复制诊断摘要", "copy", async () => await CopyDiagnosticsAsync()),
            Action("导出诊断包", "download", async () => await ExportDiagnosticsAsync(), primary: true));
        var view = new DiagnosticView(
            new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch },
            new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch },
            new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch }, Vertical(8));
        _diagnosticsBody = view;
        var details = Across(ListSection("连接与会话", view.Connections), ListSection("交互通道往返", view.Latency));
        RefreshDiagnosticState(force: true);
        return Rows("Auto,Auto,*,*", heading, view.Metrics, details, BuildDiagnosticEvents(view.Events));
    }

    private void UpdateDiagnosticsPage(DiagnosticView view, DiagnosticSnapshot snapshot)
    {
        bool discoveryReady = _discoveryStatus == DiscoveryStatus.Listening;
        string health = _storeError is not null ? "数据库异常" : _node is null ? "启动中" :
            discoveryReady ? "本机正常" : "发现未就绪";
        var stats = snapshot.Connections;
        static string Milliseconds(double? value) => value?.ToString("0.0") ?? "—";
        view.Metrics.Content = Across(
            Metric("整体状态", "diagnostics", health, "本机运行情况"),
            Metric("交互连接", "link", $"{stats.Interactive} 台", $"本次运行重连 {stats.Reconnects} 次"),
            Metric("输入会话", "mouse", snapshot.InputMode, snapshot.InputAvailable ? "本机键鼠可用" : "等待授权或解锁"),
            Metric("剪贴板同步", "clipboard", $"{snapshot.ClipboardPeers} 台", snapshot.ClipboardEnabled ? "本机已启用" : "本机已关闭"));

        var connections = Vertical(0);
        if (_storeError is not null)
            connections.Children.Add(Notice("info", "本机数据库", _storeError));
        if (snapshot.LogWriteFailed)
            connections.Children.Add(Notice("info", "本地日志", "无法写入本地日志，请检查数据目录和磁盘空间。"));

        connections.Children.AddRange([
            ConnectionRow("link", "可信连接", $"TCP {snapshot.PairingPort?.ToString() ?? "—"} · {stats.Interactive} 条交互通道 · {stats.Bulk} 条批量通道",
                stats.Interactive > 0 ? "已连接" : "未连接", stats.Interactive > 0),
            Rule(), ConnectionRow("clipboard", "剪贴板", _clipboardSync?.LastError ?? $"{snapshot.ClipboardPeers} 台设备允许双向同步",
                snapshot.ClipboardError ? "有错误" : snapshot.ClipboardEnabled ? "已启用" : "已关闭"),
            Rule(), ConnectionRow("transfer", "文件传输", $"待接收清单 {snapshot.FileOffers} 项 · 本次完成 {snapshot.CompletedTransfers} 项",
                snapshot.TransferState, snapshot.SendingFiles || snapshot.ReceivingFiles),
            Rule(), ConnectionRow("radar", "发现服务", $"UDP 53535 · 发现 {snapshot.Discovered} 台 · 限流丢弃 {snapshot.RateLimited} 条",
                DiscoveryStatusText, discoveryReady)]);
        view.Connections.Content = connections;
        view.Latency.Content = Vertical(11,
            Across(Metric("P50", "mouse", Milliseconds(stats.P50Milliseconds), "ms"),
                Metric("P95", "mouse", Milliseconds(stats.P95Milliseconds), "ms")),
            Text(stats.Samples == 0 ? "连接可信设备后开始采样。" : $"当前连接包含 {stats.Samples} 个心跳往返样本。",
                11, _theme.Muted, wrap: true),
            Rule(), KeyValue("上次跨屏会话建立", $"{Milliseconds(snapshot.LastHandoffMilliseconds)} ms"),
            KeyValue("本次运行重同步", $"{snapshot.ResyncRequests} 次"));
    }

    private Control BuildDiagnosticEvents(StackPanel list)
    {
        var filter = new CheckBox { Content = "仅显示警告", IsChecked = _warningsOnly };
        AutomationProperties.SetName(filter, "仅显示警告");
        filter.IsCheckedChanged += (_, _) =>
        {
            _warningsOnly = filter.IsChecked == true;
            PopulateEvents(list);
        };
        var heading = EventColumns(TableHeading("时间"), TableHeading("级别"), TableHeading("来源"), TableHeading("事件"));
        return Section("运行日志", Rows("Auto,*", Frame(heading, _theme.Surface, null, new Thickness(8, 5), radius: 6),
            Scroll(new Border { Padding = new Thickness(8, 0), Child = list })), filter);
    }

    private void PopulateEvents(StackPanel list)
    {
        list.Children.Clear();
        foreach (var entry in _events.Where(item => !_warningsOnly || item.Warning).Reverse())
        {
            list.Children.Add(EventColumns(Text(entry.Time.ToLocalTime().ToString("HH:mm:ss"), 11, _theme.Muted),
                Text(entry.Warning ? "警告" : "信息", 11, entry.Warning ? WarningInk : _theme.Muted, FontWeight.SemiBold),
                Text(entry.Source, 11, _theme.Ink, wrap: true),
                Text(entry.Message, 11, _theme.Muted, wrap: true)));
        }
        if (list.Children.Count == 0)
            list.Children.Add(Empty("diagnostics", _warningsOnly ? "没有警告事件" : "暂无运行事件", "符合条件的本次运行事件会列在这里。", 90));
    }

    private static Grid EventColumns(Control time, Control level, Control source, Control message)
    {
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("78,64,105,*"), ColumnSpacing = 9 };
        Grid.SetColumn(level, 1);
        Grid.SetColumn(source, 2);
        Grid.SetColumn(message, 3);
        columns.Children.AddRange([time, level, source, message]);
        return columns;
    }

    private Control ConnectionRow(string icon, string label, string detail, string state, bool success = false)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9 };
        content.Children.Add(Tile(icon, 31, _theme.AccentSoft, _theme.Accent));
        var text = Vertical(4, Text(label, 12, _theme.Ink, FontWeight.Bold), Text(detail, 11, _theme.Muted, wrap: true));
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        var row = Pair(content, Pill(state, success ? SuccessSurface : _theme.Surface, success ? SuccessInk : _theme.Muted, dot: true));
        row.Margin = new Thickness(0, 8);
        return row;
    }

    private async Task CopyDiagnosticsAsync()
    {
        if (Clipboard is not { } clipboard)
        {
            ShowMessage("当前系统剪贴板不可用。");
            return;
        }
        string summary = CaptureDiagnostics().Summary();
        try
        {
            await clipboard.SetTextAsync(summary);
            ShowMessage("已复制脱敏的诊断摘要。");
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotSupportedException)
        {
            ShowMessage("无法写入系统剪贴板，请再试一次。");
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        if (_exportingDiagnostics) return;
        _exportingDiagnostics = true;
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存脱敏诊断包", SuggestedFileName = $"KeyLink-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
                DefaultExtension = "zip", FileTypeChoices = [new FilePickerFileType("ZIP 文件") { Patterns = ["*.zip"] }],
                ShowOverwritePrompt = true
            });
            if (file is null || _closing) return;
            var snapshot = CaptureDiagnostics();
            var events = _events.Select(entry => new DiagnosticEvent(entry.Time, entry.Code, entry.Warning)).ToArray();
            using var output = await file.OpenWriteAsync();
            if (output.CanSeek) output.SetLength(0);
            await Task.Run(() => DiagnosticArchive.Write(output, snapshot, events));
            await output.FlushAsync();
            if (!_closing) ShowMessage("已保存脱敏诊断包。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ExternalException)
        {
            if (!_closing) ShowMessage("诊断包保存失败，请选择可写目录后重试。");
        }
        finally { _exportingDiagnostics = false; }
    }
}
