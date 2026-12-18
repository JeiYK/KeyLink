using System.IO.Compression;
using System.Text.Json;
using KeyLink.Desktop.Diagnostics;

internal static class DiagnosticChecks
{
    public static void Run()
    {
        var snapshot = new DiagnosticSnapshot("Windows X64", "1.0.0", ".NET 10", "V2 已加载", "监听中",
            45870, 2, 1, new(1, 1, 2, 3, 2.1, 4.8), "控制远端", true, 17, 1, true, 1, false, true, false, 0, 1, false);
        DiagnosticEvent[] events = [new(DateTimeOffset.UtcNow, "input.resync_requested", true)];
        using var stream = new MemoryStream();
        DiagnosticArchive.Write(stream, snapshot, events);
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        Require(archive.Entries.Select(entry => entry.FullName).SequenceEqual(["summary.txt", "diagnostics.json", "events.jsonl"]),
            "Archive must contain only allowlisted diagnostic files.");
        using var metadata = JsonDocument.Parse(archive.GetEntry("diagnostics.json")!.Open());
        var data = metadata.RootElement.GetProperty("snapshot");
        Require(data.GetProperty("connections").GetProperty("reconnects").GetInt32() == 2
            && data.GetProperty("lastHandoffMilliseconds").GetDouble() == 17,
            "Archive must include live diagnostics metrics.");
        using var log = new StreamReader(archive.GetEntry("events.jsonl")!.Open());
        using var line = JsonDocument.Parse(log.ReadLine()!);
        Require(line.RootElement.EnumerateObject().Select(property => property.Name).SequenceEqual(["time", "code", "warning"])
            && line.RootElement.GetProperty("code").GetString() == "input.resync_requested" && log.ReadLine() is null,
            "Exported events must exclude UI text and retain event codes.");

        string folder = Directory.CreateTempSubdirectory("keylink-logs-").FullName;
        try
        {
            using (var writer = new DiagnosticLog(folder, fileSize: 150))
            {
                for (int i = 0; i < 12; i++) writer.Record(new(DateTimeOffset.UtcNow, $"check.event_{i:D2}", false));
            }
            var files = Directory.GetFiles(folder).Order().ToArray();
            Require(files.Length == 5 && files.All(path => new FileInfo(path).Length <= 150)
                && File.ReadAllText(files[0]).Contains("check.event_11", StringComparison.Ordinal)
                && !files.Any(path => File.ReadAllText(path).Contains("check.event_00", StringComparison.Ordinal)),
                "Rolling logs must retain five bounded files and preserve the newest events on exit.");
        }
        finally { Directory.Delete(folder, recursive: true); }

        Console.WriteLine("PASS: diagnostic ZIP allowlist and metrics, event redaction, and bounded rolling logs.");
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
