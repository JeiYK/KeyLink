using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using KeyLink.Network;

namespace KeyLink.Desktop.Diagnostics;

internal readonly record struct DiagnosticSnapshot(string Platform, string Version, string Runtime,
    string Database, string Discovery, int? PairingPort, int Discovered, long RateLimited,
    ConnectionDiagnostics Connections, string InputMode, bool InputAvailable, double? LastHandoffMilliseconds, int ResyncRequests,
    bool ClipboardEnabled, int ClipboardPeers, bool ClipboardError,
    bool SendingFiles, bool ReceivingFiles, int FileOffers, int CompletedTransfers, bool LogWriteFailed)
{
    public string TransferState => (SendingFiles, ReceivingFiles) switch
    {
        (true, true) => "发送及接收中",
        (true, false) => "发送中",
        (false, true) => "接收中",
        _ => "空闲"
    };

    public string Summary()
    {
        static string Ms(double? value) => value is { } ms ? $"{ms:0.0} ms" : "—";
        return string.Join(Environment.NewLine,
            "KeyLink 诊断摘要",
            $"版本：{Version}",
            $"平台：{Platform} · {Runtime}",
            $"本机数据库：{Database}",
            $"UDP 发现：{Discovery} · 发现 {Discovered} 台 · 限流丢弃 {RateLimited} 条",
            $"TCP 配对端口：{PairingPort?.ToString() ?? "—"}",
            $"可信连接：{Connections.Interactive} 条交互 · {Connections.Bulk} 条批量 · 本次运行重连 {Connections.Reconnects} 次",
            $"交互通道往返：P50 {Ms(Connections.P50Milliseconds)} · P95 {Ms(Connections.P95Milliseconds)} · {Connections.Samples} 个样本",
            $"输入会话：{InputMode} · 本机键鼠{(InputAvailable ? "可用" : "等待授权或解锁")}",
            $"键鼠统计：上次跨屏会话建立 {Ms(LastHandoffMilliseconds)} · 本次运行重同步 {ResyncRequests} 次",
            $"剪贴板：{(ClipboardEnabled ? "启用" : "关闭")} · {ClipboardPeers} 台同步设备 · {(ClipboardError ? "有错误" : "无已知错误")}",
            $"文件传输：{TransferState} · 待接收 {FileOffers} 项 · 本次完成 {CompletedTransfers} 项",
            $"本地日志：{(LogWriteFailed ? "写入异常" : "启用")}");
    }
}

internal readonly record struct DiagnosticEvent(DateTimeOffset Time, string Code, bool Warning);

internal static class DiagnosticArchive
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void Write(Stream destination, DiagnosticSnapshot snapshot, IReadOnlyList<DiagnosticEvent> events)
    {
        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        using (var summary = new StreamWriter(archive.CreateEntry("summary.txt").Open()))
            summary.WriteLine(snapshot.Summary());
        using (var metadata = archive.CreateEntry("diagnostics.json").Open())
            JsonSerializer.Serialize(metadata, new { SchemaVersion = 1, ExportedAt = DateTimeOffset.UtcNow, Snapshot = snapshot }, Json);
        using var log = new StreamWriter(archive.CreateEntry("events.jsonl").Open());
        foreach (var entry in events) log.WriteLine(JsonSerializer.Serialize(entry, Json));
    }
}
