using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace KeyLink.Desktop.Platform.Application;

internal sealed class SingleInstance : IDisposable
{
    private static readonly byte[] Acknowledgment = [1];
    private readonly Mutex? _mutex;
    private readonly string? _lockPath;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;
    private bool _ownsMutex;
    private FileStream? _instanceLock;

    public SingleInstance(string dataDirectory)
    {
        string scope = Path.GetFullPath(dataDirectory);
        if (OperatingSystem.IsWindows()) scope = scope.ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..32];
        string name = $"KeyLink-{hash}";

        if (OperatingSystem.IsWindows())
            _mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentSessionOnly = false }, out _);
        else
            _lockPath = Path.Combine(scope, "instance.lock");
        // macOS limits Unix socket paths, and launchers can supply different temporary directories.
        _pipeName = OperatingSystem.IsWindows() ? name : $"/tmp/{name}.sock";
    }

    public bool TryAcquire()
    {
        if (_lockPath is not null) Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!timeout.IsCancellationRequested)
        {
            if (TryLock()) return true;
            if (RequestActivationAsync(timeout.Token).GetAwaiter().GetResult()) return false;
            if (!timeout.IsCancellationRequested) Thread.Sleep(50);
        }

        return false;
    }

    private bool TryLock()
    {
        if (_mutex is not null)
        {
            try { return _ownsMutex = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return _ownsMutex = true; }
        }

        // The Unix named mutex is process-local. FileShare.None takes a cross-process lock.
        // Keep the file in place after closing so concurrent instances always lock the same inode.
        try
        {
            _instanceLock = new FileStream(_lockPath!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    public void Listen(Action activate)
    {
        var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _listener = ListenAsync(pipe, activate, _stop.Token);
    }

    private async Task<bool> RequestActivationAsync(CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(150, cancellationToken).ConfigureAwait(false);
            byte[] response = new byte[1];
            return await pipe.ReadAsync(response, cancellationToken).ConfigureAwait(false) == 1 &&
                response[0] == Acknowledgment[0];
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Action activate, CancellationToken cancellationToken)
    {
        using (pipe)
        {
            byte[] buffer = new byte[1];
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested) return;
                    activate();
                    // Disconnecting on Windows discards unread data. Give the client time to read and close.
                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    exchange.CancelAfter(500);
                    await pipe.WriteAsync(Acknowledgment, exchange.Token).ConfigureAwait(false);
                    await pipe.ReadAsync(buffer, exchange.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Either the client did not close promptly, or the application is exiting.
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A client can exit or be rejected before receiving the acknowledgment.
                }
                finally
                {
                    if (pipe.IsConnected) pipe.Disconnect();
                }
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _stop.Cancel();
            _listener?.GetAwaiter().GetResult();
        }
        finally
        {
            _stop.Dispose();
            if (_ownsMutex) _mutex!.ReleaseMutex();
            _mutex?.Dispose();
            _instanceLock?.Dispose();
        }
    }
}
