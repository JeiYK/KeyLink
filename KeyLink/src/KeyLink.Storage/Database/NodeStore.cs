using KeyLink.Core;
using Microsoft.Data.Sqlite;

namespace KeyLink.Storage;

public sealed partial class NodeStore(string databasePath)
{
    private const int DatabaseVersion = 2;
    private const int ApplicationId = 1263294770;
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public LocalNode Initialize()
    {
        string fullPath = Path.GetFullPath(databasePath);
        PrepareDatabasePath(fullPath);

        using var connection = OpenConnection(fullPath);
        using var command = connection.CreateCommand();

        // Reject unknown databases before changing the persistent journal mode.
        using (var inspection = connection.BeginTransaction(deferred: true))
        {
            command.Transaction = inspection;
            InspectDatabase(command);
            CheckIntegrity(command, "PRAGMA quick_check");
            inspection.Commit();
        }

        command.Transaction = null;
        command.CommandText = "PRAGMA journal_mode = WAL";
        if (!string.Equals((string?)command.ExecuteScalar(), "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Could not enable WAL for the KeyLink database.");
        }

        command.CommandText = """
            PRAGMA synchronous = FULL;
            PRAGMA wal_autocheckpoint = 1000;
            PRAGMA secure_delete = ON;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -8000;
            """;
        command.ExecuteNonQuery();

        using var transaction = connection.BeginTransaction(deferred: false);
        command.Transaction = transaction;
        var (version, legacyId) = InspectDatabase(command);

        if (version < DatabaseVersion)
        {
            if (legacyId.HasValue)
            {
                // Use a separate source connection while the write transaction holds the database stable.
                BackUpLegacyDatabase(fullPath);
            }

            InstallSchema(command, legacyId ?? Guid.CreateVersion7());
            CheckIntegrity(command, "PRAGMA integrity_check");
            command.CommandText = "PRAGMA foreign_key_check";
            using var violations = command.ExecuteReader();
            if (violations.Read())
            {
                throw new InvalidOperationException("The KeyLink database has invalid foreign keys.");
            }
        }

        LocalNode node = ReadLocalNode(command);
        transaction.Commit();
        return node;
    }

    private static void PrepareDatabasePath(string fullPath)
    {
        string directory = Path.GetDirectoryName(fullPath)!;
        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(directory, PrivateDirectory);
            File.SetUnixFileMode(directory, PrivateDirectory);
            using var file = new FileStream(fullPath, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite,
                UnixCreateMode = PrivateFile
            });
            File.SetUnixFileMode(fullPath, PrivateFile);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static SqliteConnection OpenConnection(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            ForeignKeys = true,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static LocalNode ReadLocalNode(SqliteCommand command)
    {
        command.CommandText = "SELECT id, name FROM local_device";
        using var reader = command.ExecuteReader();
        if (reader.Read() && Guid.TryParseExact(reader.GetString(0), "D", out var id)
            && id.Version is 4 or 7 && (id.Variant & 0b1100) == 0b1000)
        {
            var name = reader.GetString(1);
            if (name.Length != 0 && !reader.Read())
            {
                return new LocalNode(id, name);
            }
        }

        throw new InvalidOperationException("The KeyLink database has an invalid local identity.");
    }

}
