using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace KeyLink.Storage;

public sealed partial class NodeStore
{
    private static (long Version, Guid? LegacyId) InspectDatabase(SqliteCommand command)
    {
        command.CommandText = "PRAGMA user_version";
        long version = (long)command.ExecuteScalar()!;
        if (version > DatabaseVersion || version < 0)
        {
            throw new InvalidOperationException($"Unsupported KeyLink database version: {version}.");
        }

        command.CommandText = "PRAGMA application_id";
        long applicationId = (long)command.ExecuteScalar()!;
        if (version == DatabaseVersion && applicationId == ApplicationId)
        {
            ReadLocalNode(command);
            command.CommandText = "SELECT MAX(version) FROM schema_migrations";
            if (command.ExecuteScalar() is long latest && latest == DatabaseVersion)
            {
                return (version, null);
            }
        }
        else if (applicationId == 0)
        {
            command.CommandText = "SELECT name, type FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'";
            using (var objects = command.ExecuteReader())
            {
                if (version == 0 && !objects.Read())
                {
                    return (version, null);
                }
                if (version != 1 || !objects.Read()
                    || objects.GetString(0) != "LocalIdentity" || objects.GetString(1) != "table" || objects.Read())
                {
                    throw new InvalidOperationException("Unknown KeyLink database structure.");
                }
            }

            command.CommandText = "SELECT name, type, pk FROM pragma_table_info('LocalIdentity') ORDER BY cid";
            using (var columns = command.ExecuteReader())
            {
                if (!columns.Read() || columns.GetString(0) != "Singleton" || columns.GetString(1) != "INTEGER"
                    || columns.GetInt64(2) != 1 || !columns.Read() || columns.GetString(0) != "DeviceId"
                    || columns.GetString(1) != "TEXT" || columns.GetInt64(2) != 0 || columns.Read())
                {
                    throw new InvalidOperationException("Unknown KeyLink legacy identity structure.");
                }
            }

            command.CommandText = "SELECT Singleton, DeviceId FROM LocalIdentity";
            using var identity = command.ExecuteReader();
            if (identity.Read() && identity.GetInt64(0) == 1 && !identity.IsDBNull(1)
                && Guid.TryParseExact(identity.GetString(1), "D", out var deviceId) && deviceId.Version == 4
                && (deviceId.Variant & 0b1100) == 0b1000 && !identity.Read())
            {
                return (version, deviceId);
            }

            throw new InvalidOperationException("The KeyLink database has an invalid legacy identity.");
        }

        throw new InvalidOperationException("The KeyLink database has an unknown application ID or migration history.");
    }

    private static void CheckIntegrity(SqliteCommand command, string pragma)
    {
        command.CommandText = pragma;
        if (!string.Equals((string?)command.ExecuteScalar(), "ok", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The KeyLink database failed its integrity check.");
        }
    }

    private static void InstallSchema(SqliteCommand command, Guid deviceId)
    {
        var assembly = typeof(NodeStore).Assembly;
        using var schema = assembly.GetManifestResourceStream("KeyLink.Storage.schema-v2.sql")
            ?? throw new InvalidOperationException("The embedded KeyLink database schema is missing.");
        using var stream = new MemoryStream();
        schema.CopyTo(stream);
        byte[] ddl = stream.ToArray();
        command.CommandText = Encoding.UTF8.GetString(ddl);
        command.ExecuteNonQuery();

        var deviceName = new StringBuilder();
        int nameByteCount = 0;
        foreach (var rune in Environment.MachineName.EnumerateRunes())
        {
            if (nameByteCount + rune.Utf8SequenceLength > 64) break;
            deviceName.Append(rune.ToString());
            nameByteCount += rune.Utf8SequenceLength;
        }

        command.CommandText = """
            INSERT INTO local_device (id, name, platform, os_version, app_version, created_at, updated_at)
            VALUES ($id, $name, $platform, $os, $app, $now, $now);
            INSERT INTO schema_migrations (version, applied_at, checksum, app_version)
            VALUES ($version, $now, $checksum, $app);
            """;
        command.Parameters.AddWithValue("$id", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$name", deviceName.Length > 0 ? deviceName.ToString() : "KeyLink");
        command.Parameters.AddWithValue("$platform", OperatingSystem.IsMacOS() ? "macos" : "windows");
        command.Parameters.AddWithValue("$os", RuntimeInformation.OSDescription);
        command.Parameters.AddWithValue("$app", assembly.GetName().Version!.ToString(3));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$version", DatabaseVersion);
        command.Parameters.AddWithValue("$checksum", Convert.ToHexStringLower(SHA256.HashData(ddl)));
        command.ExecuteNonQuery();
        command.Parameters.Clear();
    }

    private static void BackUpLegacyDatabase(string fullPath)
    {
        string parent = Path.GetDirectoryName(fullPath)!;
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff'Z'", CultureInfo.InvariantCulture);
        string backupDirectory = Path.Combine(parent, $"backup-v1-{timestamp}-{Guid.NewGuid():N}");
        string stagingDirectory = backupDirectory + ".tmp";
        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(stagingDirectory, PrivateDirectory);
        }
        else
        {
            Directory.CreateDirectory(stagingDirectory);
        }

        string copyPath = Path.Combine(stagingDirectory, Path.GetFileName(fullPath));
        try
        {
            using (var source = OpenConnection(fullPath, SqliteOpenMode.ReadOnly))
            using (var destination = OpenConnection(copyPath))
            {
                source.BackupDatabase(destination);
                using var command = destination.CreateCommand();
                command.CommandText = "PRAGMA journal_mode = DELETE";
                if (!string.Equals((string?)command.ExecuteScalar(), "delete", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Could not finalize the standalone KeyLink database backup.");
                }
                CheckIntegrity(command, "PRAGMA integrity_check");
            }

            if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(copyPath, PrivateFile);
            string checksum;
            using (var backup = File.OpenRead(copyPath))
            {
                checksum = Convert.ToHexStringLower(SHA256.HashData(backup));
            }
            string checksumPath = copyPath + ".sha256";
            using (var checksumFile = new FileStream(checksumPath, FileMode.CreateNew))
            {
                checksumFile.Write(Encoding.ASCII.GetBytes(checksum + "\n"));
                checksumFile.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(checksumPath, PrivateFile);
            Directory.Move(stagingDirectory, backupDirectory);
        }
        finally
        {
            if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: true);
        }
    }
}
