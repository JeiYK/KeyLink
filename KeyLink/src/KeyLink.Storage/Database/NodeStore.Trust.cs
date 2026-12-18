using System.Globalization;
using KeyLink.Core;
using Microsoft.Data.Sqlite;

namespace KeyLink.Storage;

public sealed partial class NodeStore
{
    private const string SelectPeer = """
        SELECT device_id, display_name, platform, app_version, cert_fingerprint, cert_pem, public_key_pem,
               last_address, last_port, allow_input, allow_clipboard, allow_files, auto_accept_files, is_revoked
        FROM trusted_peers
        """;

    public TrustedPeer[] ListTrustedPeers()
    {
        using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = SelectPeer + " WHERE is_revoked = 0 ORDER BY display_name COLLATE NOCASE, device_id";
        using var reader = command.ExecuteReader();
        var peers = new List<TrustedPeer>();
        while (reader.Read()) peers.Add(ReadPeer(reader));
        return [.. peers];
    }

    public TrustedPeer? FindPeer(Guid id)
    {
        using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = SelectPeer + " WHERE device_id = $id";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadPeer(reader) : null;
    }

    // An active pin can only be refreshed with the same certificate. A revoked record
    // can be replaced after both users approve a fresh pairing.
    public void SavePairedPeer(TrustedPeer peer)
    {
        using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO trusted_peers
                (device_id, display_name, platform, app_version, cert_fingerprint, cert_pem, public_key_pem,
                 first_paired_at, last_seen_at, last_address, last_port, updated_at)
            VALUES ($id, $name, $platform, $version, $fingerprint, $certificate, $key, $now, $now, $address, $port, $now)
            ON CONFLICT(device_id) DO UPDATE SET
                display_name = excluded.display_name, platform = excluded.platform, app_version = excluded.app_version,
                cert_fingerprint = excluded.cert_fingerprint, cert_pem = excluded.cert_pem, public_key_pem = excluded.public_key_pem,
                last_seen_at = excluded.last_seen_at, last_address = excluded.last_address, last_port = excluded.last_port,
                first_paired_at = CASE WHEN is_revoked = 1 THEN excluded.first_paired_at ELSE first_paired_at END,
                allow_input = CASE WHEN is_revoked = 1 THEN 1 ELSE allow_input END,
                allow_clipboard = CASE WHEN is_revoked = 1 THEN 1 ELSE allow_clipboard END,
                allow_files = CASE WHEN is_revoked = 1 THEN 1 ELSE allow_files END,
                auto_accept_files = CASE WHEN is_revoked = 1 THEN 0 ELSE auto_accept_files END,
                is_revoked = 0, revoked_at = NULL, updated_at = excluded.updated_at
            WHERE is_revoked = 1 OR cert_fingerprint = excluded.cert_fingerprint
            """;
        command.Parameters.AddWithValue("$id", peer.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", peer.Name);
        command.Parameters.AddWithValue("$platform", peer.IsMac ? "macos" : "windows");
        command.Parameters.AddWithValue("$version", peer.AppVersion);
        command.Parameters.AddWithValue("$fingerprint", peer.Fingerprint);
        command.Parameters.AddWithValue("$certificate", peer.CertificatePem);
        command.Parameters.AddWithValue("$key", peer.PublicKeyPem);
        command.Parameters.AddWithValue("$address", (object?)peer.Address ?? DBNull.Value);
        command.Parameters.AddWithValue("$port", (object?)peer.Port ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Pairing cannot replace an active certificate pin.");
    }

    public void RevokePeer(Guid id, string fingerprint)
    {
        using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE trusted_peers SET is_revoked = 1, revoked_at = $now, updated_at = $now
            WHERE device_id = $id AND cert_fingerprint = $fingerprint AND is_revoked = 0
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public void SetPeerClipboardPermission(Guid id, string fingerprint, bool allowed)
    {
        using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE trusted_peers SET allow_clipboard = $allowed, updated_at = $now
            WHERE device_id = $id AND cert_fingerprint = $fingerprint AND is_revoked = 0
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$allowed", allowed);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The trusted peer changed.");
    }

    private static TrustedPeer ReadPeer(SqliteDataReader reader) => new(
        Guid.ParseExact(reader.GetString(0), "D"), reader.GetString(1), reader.GetString(2) == "macos",
        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.GetBoolean(9), reader.GetBoolean(10), reader.GetBoolean(11), reader.GetBoolean(12), reader.GetBoolean(13));
}
