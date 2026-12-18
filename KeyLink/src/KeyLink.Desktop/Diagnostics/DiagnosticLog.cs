using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace KeyLink.Desktop.Diagnostics;

internal sealed class DiagnosticLog : IDisposable
{
    private const int FileCount = 5;
    private readonly Channel<DiagnosticEvent> _entries = Channel.CreateBounded<DiagnosticEvent>(new BoundedChannelOptions(128)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _writer;
    private volatile bool _writeFailed;

    public DiagnosticLog(string directory, int fileSize = 10 * 1024 * 1024) =>
        _writer = Task.Run(() => WriteAsync(directory, fileSize));

    public bool WriteFailed => _writeFailed;

    public void Record(DiagnosticEvent entry) => _entries.Writer.TryWrite(entry);

    private async Task WriteAsync(string directory, int fileSize)
    {
        string LogPath(int index) => Path.Combine(directory, $"keylink-{index}.jsonl");
        string current = LogPath(0);
        await foreach (var entry in _entries.Reader.ReadAllAsync())
        {
            try
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
                else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                byte[] line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, DiagnosticArchive.Json) + "\n");
                var info = new FileInfo(current);
                if (info.Exists && info.Length + line.Length > fileSize)
                {
                    for (int i = FileCount - 1; i > 0; i--)
                    {
                        string previous = LogPath(i - 1);
                        if (File.Exists(previous)) File.Move(previous, LogPath(i), overwrite: true);
                    }
                }

                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var file = new FileStream(current, options)) await file.WriteAsync(line);
                _writeFailed = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _writeFailed = true;
            }
        }
    }

    public void Dispose()
    {
        _entries.Writer.TryComplete();
        _writer.GetAwaiter().GetResult();
    }
}
