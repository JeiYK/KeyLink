using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KeyLink.Desktop.Collaboration.Clipboard;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private bool _pickingFileFolder;

    private async void ReceiveClipboardFiles(ClipboardCollaboration.RemoteOffer offer)
    {
        if (_pickingFileFolder) return;
        _pickingFileFolder = true;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择接收文件的位置" });
            foreach (var folder in folders)
            {
                using (folder)
                    if (folder.TryGetLocalPath() is { } path) _clipboardSync?.RequestFiles(offer, path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowMessage("无法打开接收目录，请选择本机可写目录。");
        }
        finally { _pickingFileFolder = false; }
    }

    private Control BuildTransfer()
    {
        var sync = _clipboardSync;
        var heading = PageHeader("文件传输", "在资源管理器或 Finder 复制文件后，到对方设备接收。");
        var metrics = Across(
            Metric("待接收清单", "clock", $"{sync?.Offers.Count ?? 0}", "从已配对设备复制"),
            Metric("已完成", "check", $"{sync?.CompletedTransfers ?? 0}", "本次运行"),
            Metric("同步设备", "link", $"{sync?.ConnectedCount ?? 0}", "双方已启用剪贴板同步"));
        var tasks = Vertical(11);
        if (sync?.SendProgress is not null) tasks.Children.Add(BuildTransferProgress(sync, outgoing: true));
        if (sync?.ReceiveProgress is not null) tasks.Children.Add(BuildTransferProgress(sync, outgoing: false));
        tasks.Children.Add(Text(sync?.TransferStatus ?? "暂无文件传输。", 12, _theme.Muted, wrap: true));
        var active = ListSection("传输状态", tasks);
        var incoming = ListSection("接收规则", Vertical(9, KeyValue("接收确认", "逐次确认"),
            KeyValue("完整性校验", "SHA-256"), Rule(),
            Text("校验通过后，在选中目录内创建一个 KeyLink 子目录。", 11, _theme.Muted, wrap: true)));
        var statuses = Pair(active, incoming, "2*,*");
        var transfers = sync is { Offers.Count: > 0 } ? Rows("*,*", BuildFileOffers(sync), statuses) : (Control)statuses;
        return Rows("Auto,Auto,*", heading, metrics, transfers);
    }

    private Control BuildTransferProgress(ClipboardCollaboration sync, bool outgoing)
    {
        var stage = Text("", 12, _theme.Ink, wrap: true);
        var file = Text("", 11, _theme.Muted, wrap: true);
        var stats = Text("", 11, _theme.Muted, wrap: true);
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 8, Foreground = _theme.Accent };
        var cancel = Action(outgoing ? "取消发送" : "取消接收", "close", outgoing ? sync.CancelSending : sync.CancelReceiving);
        var card = Frame(Vertical(8, Pair(stage, cancel), file, bar, stats), _theme.Surface, _theme.Line,
            new Thickness(10), radius: 8);
        void Refresh()
        {
            var progress = outgoing ? sync.SendProgress : sync.ReceiveProgress;
            if (progress is not { } current) return;
            stage.Text = $"{(outgoing ? "发送给" : "接收自")} {PeerName(current.Peer)} · "
                + (current.Paused ? "等待连接恢复" : current.Finalizing ? "等待校验结果" : current.Started == 0 ? "准备文件" : "传输中");
            file.Text = $"第 {current.FileNumber} / {current.FileCount} 个文件 · {current.File}";
            bar.IsIndeterminate = current.Started == 0;
            bar.Value = current.TotalBytes == 0 ? (current.Finalizing ? 100 : 0) : current.Bytes * 100d / current.TotalBytes;
            double seconds = Math.Max(0, Environment.TickCount64 - current.Started) / 1000d;
            double speed = !current.Paused && current.Started != 0 && seconds >= 0.25 && !current.Finalizing
                ? (current.Bytes - current.StartingBytes) / seconds : 0;
            string remaining = speed > 0 ? FormatTransferDuration((current.TotalBytes - current.Bytes) / speed) : "—";
            stats.Text = $"{FormatTransferBytes(current.Bytes)} / {FormatTransferBytes(current.TotalBytes)} · "
                + $"{(speed > 0 ? $"{FormatTransferBytes(speed)}/秒" : "—")} · 剩余 {remaining}";
            cancel.IsEnabled = !outgoing || sync.CanCancelSend;
        }
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => Refresh();
        card.AttachedToVisualTree += (_, _) => timer.Start();
        card.DetachedFromVisualTree += (_, _) => timer.Stop();
        Refresh();
        return card;
    }

    private static string FormatTransferBytes(double bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824:0.##} GiB",
        >= 1048576 => $"{bytes / 1048576:0.##} MiB",
        >= 1024 => $"{bytes / 1024:0.##} KiB",
        _ => $"{bytes:0} B"
    };

    private static string FormatTransferDuration(double seconds) => seconds switch
    {
        >= 3600 => $"约 {Math.Ceiling(seconds / 3600):0} 小时",
        >= 60 => $"约 {Math.Ceiling(seconds / 60):0} 分钟",
        _ => $"约 {Math.Ceiling(seconds):0} 秒"
    };

    private Control BuildFileOffers(ClipboardCollaboration sync) => ListSection("待接收文件", Vertical(8,
        sync.Offers.Select(offer =>
            Pair(Vertical(4, Text($"{PeerName(offer.Channel.PeerId)} · {offer.List.TotalCount} 个文件 · {FormatTransferBytes(offer.List.TotalSizeBytes)}", 12, _theme.Ink),
                Text(string.Join("、", offer.List.Entries.Take(3).Select(entry => entry.Name))
                    + (offer.List.TotalCount > 3 ? " 等" : ""), 11, _theme.Muted, wrap: true)),
                Action("接收文件", "transfer", sync.ReceivingFiles ? null : () => ReceiveClipboardFiles(offer), primary: true,
                    unavailable: sync.ReceivingFiles ? "等待当前接收任务完成。" : null))).ToArray()));
}
