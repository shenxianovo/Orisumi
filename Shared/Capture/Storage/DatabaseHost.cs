using Microsoft.Data.Sqlite;
using Orisumi.Core;

namespace Orisumi.Capture.Storage;

// The host a database was created on, as its database_identity records it (overview/devices.mdx).
public sealed record DatabaseHost(string? Platform, string? HardwareUuid, string? MachineGuid = null, string? DatabaseId = null)
{
    public static DatabaseHost Read(SqliteConnection database, SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name='database_identity'";
        if (command.ExecuteScalar() is 0L) return new(null, null);
        command.CommandText = "SELECT * FROM database_identity LIMIT 1";
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(Column("platform"), Column("hardware_uuid"), Column("machine_guid"), Column("database_id")) : new(null, null);

        string? Column(string name)
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (reader.GetName(i) != name) continue;
                if (reader.IsDBNull(i)) return null;
                if (name == "database_id" && reader.GetFieldType(i) != typeof(string))
                    throw new InvalidDataException("database_identity.database_id 不是文本。");
                return reader.GetString(i);
            }
            return null;
        }
    }

    public string DeviceKey(string? databaseId)
    {
        if (Platform is not null && HostIdentity.DeviceUuid(Platform, HardwareUuid) is { } uuid)
            return $"{Platform}:{(Platform == "windows" ? uuid.ToUpperInvariant() : uuid)}";
        if (Platform == "windows" && MachineGuid is not null)
            return $"windows:machine-guid:{MachineGuid.ToUpperInvariant()}";
        if (databaseId is null) throw new InvalidDataException("No host identifier or database ID for device key");
        return $"db:{databaseId}";
    }

    // Copies from other devices are not this host's capture. A database without an identity is still being
    // created, which only its writer does; unknown local hardware cannot prove a move (Store.WritableDatabase).
    public bool IsThisHost(HostIdentity host) =>
        Platform is null || host.MatchesDatabase(Platform, HardwareUuid, MachineGuid);
}
