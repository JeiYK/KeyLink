using System.Security.Cryptography;
using KeyLink.Storage;
using Microsoft.Data.Sqlite;

internal static class StorageChecks
{
    public static async Task RunAsync()
    {
        var workspace = Directory.CreateTempSubdirectory("keylink-storage-");
        try
        {
            await CheckNewDatabase(Path.Combine(workspace.FullName, "new.db"));
            await CheckLegacyMigration(Path.Combine(workspace.FullName, "legacy.db"));
            CheckUnsupportedDatabases(workspace.FullName);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
        Console.WriteLine("PASS: SQLite V2, concurrent startup, WAL backup, V1 identity preservation, rollback and retry, and version/structure guards.");
    }

    private static async Task CheckNewDatabase(string path)
    {
        var store = new NodeStore(path);
        var nodes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(store.Initialize)));
        Require(nodes[0].Id.Version == 7 && nodes.All(node => node == nodes[0]),
            "Concurrent startup must create one UUIDv7 identity.");
        Require(store.Initialize() == nodes[0], "Existing identity must survive restart.");

        using var connection = Open(path);
        Require(Query(connection, "PRAGMA user_version") is 2L, "New database must have schema V2.");
        Require(Query(connection, "PRAGMA application_id") is 1263294770L, "New database must have the KeyLink application ID.");
        using var schema = typeof(NodeStore).Assembly.GetManifestResourceStream("KeyLink.Storage.schema-v2.sql")!;
        string checksum = Convert.ToHexStringLower(SHA256.HashData(schema));
        Require(Query(connection, "SELECT checksum FROM schema_migrations WHERE version = 2") as string == checksum,
            "Migration checksum must match the embedded schema.");
        Require(Query(connection, "SELECT COUNT(*) FROM group_proposals") is 0L, "Canonical V2 group tables must exist.");
    }

    private static async Task CheckLegacyMigration(string path)
    {
        var legacyId = Guid.NewGuid();
        using var legacy = Open(path);
        using (var fixture = legacy.CreateCommand())
        {
            fixture.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                CREATE TABLE LocalIdentity (
                    Singleton INTEGER PRIMARY KEY CHECK (Singleton = 1),
                    DeviceId TEXT NOT NULL CHECK (length(DeviceId) = 36)
                );
                INSERT INTO LocalIdentity VALUES (1, $id);
                PRAGMA user_version = 1;
                """;
            fixture.Parameters.AddWithValue("$id", legacyId.ToString("D"));
            fixture.ExecuteNonQuery();
        }
        Require(File.Exists(path + "-wal") && new FileInfo(path + "-wal").Length > 0,
            "Legacy fixture must contain committed WAL pages when backing up.");

        // Emulate an interrupted migration with uncommitted canonical DDL.
        using (var attempt = legacy.BeginTransaction(deferred: false))
        using (var command = legacy.CreateCommand())
        using (var resource = typeof(NodeStore).Assembly.GetManifestResourceStream("KeyLink.Storage.schema-v2.sql")!)
        using (var schema = new StreamReader(resource))
        {
            command.Transaction = attempt;
            command.CommandText = schema.ReadToEnd();
            command.ExecuteNonQuery();
        }
        Require(Query(legacy, "PRAGMA user_version") is 1L, "Interrupted DDL must roll back the schema version.");
        Require(Query(legacy, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'local_device'") is 0L,
            "Interrupted DDL must roll back new tables.");

        var store = new NodeStore(path);
        var migrated = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(store.Initialize)));
        Require(migrated.All(node => node.Id == legacyId), "V1 migration must preserve the DeviceId.");
        Require(store.Initialize().Id == legacyId, "Repeated startup must preserve the migrated DeviceId.");
        Require(Query(legacy, "SELECT id FROM local_device") as string == legacyId.ToString("D"),
            "Migrated identity must be written to local_device.");
        Require(Query(legacy, "SELECT DeviceId FROM LocalIdentity") as string == legacyId.ToString("D"),
            "M0 identity row must remain for traceability.");

        string backupDirectory = Directory.GetDirectories(Path.GetDirectoryName(path)!, "backup-v1-*").Single();
        string backupPath = Path.Combine(backupDirectory, Path.GetFileName(path));
        string checksum = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(backupPath)));
        Require(File.ReadAllText(backupPath + ".sha256").Trim() == checksum, "Backup checksum must match the backup file.");
        using var backup = Open(backupPath, SqliteOpenMode.ReadOnly);
        Require(Query(backup, "PRAGMA user_version") is 1L, "Backup must predate migration.");
        Require(Query(backup, "SELECT DeviceId FROM LocalIdentity") as string == legacyId.ToString("D"),
            "Backup must include the identity committed in the legacy WAL.");
    }

    private static void CheckUnsupportedDatabases(string directory)
    {
        string futurePath = Path.Combine(directory, "future.db");
        using (var future = Open(futurePath))
        {
            Query(future, "PRAGMA user_version = 3");
            RequireRejected(futurePath);
            Require(Query(future, "PRAGMA user_version") is 3L, "Future version must remain untouched.");
        }

        string unknownPath = Path.Combine(directory, "unknown.db");
        using var unknown = Open(unknownPath);
        Query(unknown, "CREATE TABLE local_device (id TEXT); INSERT INTO local_device VALUES ('do not overwrite');");
        foreach (int version in new[] { 0, 1 })
        {
            Query(unknown, $"PRAGMA user_version = {version}");
            RequireRejected(unknownPath);
            Require(Query(unknown, "PRAGMA user_version") is long actual && actual == version
                && Query(unknown, "SELECT id FROM local_device") as string == "do not overwrite",
                "Unknown or draft databases must keep their original data and version.");
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void RequireRejected(string path)
    {
        try
        {
            new NodeStore(path).Initialize();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new Exception("An unsupported KeyLink database must be rejected.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
