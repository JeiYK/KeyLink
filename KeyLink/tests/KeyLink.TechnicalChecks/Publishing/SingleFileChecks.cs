using System.Diagnostics;
using Microsoft.Data.Sqlite;

internal static class SingleFileChecks
{
    public static async Task RunAsync(string executable)
    {
        string resolvedExecutable = Path.GetFullPath(executable);
        Require(File.Exists(resolvedExecutable), "Published executable must exist.");

        string directory = Directory.CreateTempSubdirectory("keylink-self-contained-").FullName;
        string userProfile = Path.Combine(directory, "user");
        string localAppData = Path.Combine(directory, "local");
        string roamingAppData = Path.Combine(directory, "roaming");
        string temp = Path.Combine(directory, "temp");
        string bundleExtract = Path.Combine(directory, "bundle");
        foreach (string path in new[] { userProfile, localAppData, roamingAppData, temp, bundleExtract })
        {
            Directory.CreateDirectory(path);
        }

        var start = new ProcessStartInfo(resolvedExecutable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        start.Environment.Clear();
        start.Environment["PATH"] = Environment.GetFolderPath(Environment.SpecialFolder.System);
        start.Environment["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["WINDIR"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        start.Environment["USERPROFILE"] = userProfile;
        start.Environment["HOMEDRIVE"] = Path.GetPathRoot(userProfile)!;
        start.Environment["HOMEPATH"] = userProfile[Path.GetPathRoot(userProfile)!.Length..];
        start.Environment["LOCALAPPDATA"] = localAppData;
        start.Environment["APPDATA"] = roamingAppData;
        start.Environment["DOTNET_ROOT"] = Path.Combine(directory, "no-dotnet-runtime");
        start.Environment["DOTNET_ROOT_X64"] = start.Environment["DOTNET_ROOT"];
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = bundleExtract;
        start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        start.Environment["DOTNET_ROLL_FORWARD"] = "Disable";

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Application failed to start.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await WaitForWindowAsync(process, visible: true, timeout.Token);

            string databasePath = Path.Combine(localAppData, "KeyLink", "keylink.db");
            bool identityCreated = false;
            for (int attempt = 0; attempt < 40 && !identityCreated; attempt++)
            {
                if (File.Exists(databasePath))
                {
                    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = databasePath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString());
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "PRAGMA user_version";
                    if (command.ExecuteScalar() is 2L)
                    {
                        command.CommandText = "SELECT id FROM local_device";
                        identityCreated = Guid.TryParse(command.ExecuteScalar() as string, out var id) && id.Version == 7;
                    }
                }
                if (identityCreated) break;
                await Task.Delay(100, timeout.Token);
            }

            Require(identityCreated, "EXE must initialize its local V2 database and UUIDv7 identity.");
            Console.WriteLine("PASS: isolated single EXE started without .NET runtime paths and initialized a local identity.");

            Require(process.CloseMainWindow(), "Main window must accept a close request.");
            await WaitForWindowAsync(process, visible: false, timeout.Token);
            await RunDuplicateAsync();
            await WaitForWindowAsync(process, visible: true, timeout.Token);

            Require(process.CloseMainWindow(), "Restored main window must accept a close request.");
            await WaitForWindowAsync(process, visible: false, timeout.Token);
            string copyDirectory = Directory.CreateDirectory(Path.Combine(directory, "copied-release")).FullName;
            start.FileName = Path.Combine(copyDirectory, "KeyLink-copy.exe");
            File.Copy(resolvedExecutable, start.FileName);
            await RunDuplicateAsync();
            await WaitForWindowAsync(process, visible: true, timeout.Token);

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(timeout.Token);
            using var restarted = Process.Start(start) ?? throw new InvalidOperationException("Application failed to restart.");
            try
            {
                await WaitForWindowAsync(restarted, visible: true, timeout.Token);
            }
            finally
            {
                await StopAsync(restarted);
            }

            Console.WriteLine("PASS: duplicate starts restored the existing tray window, including from a renamed EXE. Restart succeeded after termination.");

            async Task RunDuplicateAsync()
            {
                using var duplicate = Process.Start(start) ?? throw new InvalidOperationException("Duplicate could not be launched.");
                try
                {
                    using var duplicateTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    duplicateTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                    await duplicate.WaitForExitAsync(duplicateTimeout.Token);
                    Require(duplicate.ExitCode == 0, "Duplicate launch must exit successfully.");
                }
                finally
                {
                    await StopAsync(duplicate);
                }
            }
        }
        finally
        {
            await StopAsync(process);
        }

        SqliteConnection.ClearAllPools();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                break;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(250);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                await Task.Delay(250);
            }
        }
    }

    private static async Task WaitForWindowAsync(Process process, bool visible, CancellationToken cancellationToken)
    {
        while (true)
        {
            process.Refresh();
            Require(!process.HasExited, "The original application process must remain running.");
            if ((process.MainWindowHandle != IntPtr.Zero) == visible) return;
            await Task.Delay(100, cancellationToken);
        }
    }

    private static async Task StopAsync(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
