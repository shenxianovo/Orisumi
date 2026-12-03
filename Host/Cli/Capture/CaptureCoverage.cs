using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli.Capture;

internal static class CaptureCoverage
{
    internal static void Write(string store, DateTimeOffset from, DateTimeOffset to, IEnumerable<string> installed, TextWriter output, bool thisHost = false)
    {
        if (from >= to) throw new ArgumentException("--from 必须早于 --to。");
        using var bytes = new MemoryStream();
        using var json = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("from", from);
        json.WriteString("to", to);
        json.WriteStartArray("sources");
        var location = new Store(store);
        var host = HostIdentity.Read();
        foreach (var source in location.Sources().Union(installed).Order(StringComparer.Ordinal))
        {
            var matched = false;
            foreach (var path in location.Databases(source)) matched |= WriteSource(source, path);
            if (!matched) WriteSource(source, null);
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.Flush();
        output.WriteLine(Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length));

        bool WriteSource(string source, string? path)
        {
            using var database = path is null ? null : new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            database?.Open();
            var databaseHost = database is null ? null : DatabaseHost.Read(database);
            if (thisHost && databaseHost?.IsThisHost(host) == false) return false;
            json.WriteStartObject();
            json.WriteString("source", source);
            json.WriteString("database", Path.GetFileNameWithoutExtension(path));
            json.WriteString("status", path is null ? "no_database" : "queried");
            json.WriteString("platform", databaseHost?.Platform);
            json.WriteString("hardware_uuid", databaseHost?.HardwareUuid);
            json.WriteBoolean("this_host", databaseHost?.IsThisHost(host) ?? true);
            json.WriteStartArray("evidence");
            if (database is not null) Query(json, database, from, to);
            json.WriteEndArray();
            json.WriteEndObject();
            return true;
        }
    }

    private static void Query(Utf8JsonWriter json, SqliteConnection database, DateTimeOffset from, DateTimeOffset to)
    {
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT *
            FROM capture_coverage
            WHERE started_at_utc_ms < $to
              AND (stopped_at_utc_ms IS NULL OR stopped_at_utc_ms > $from
                   OR (stopped_at_utc_ms=started_at_utc_ms AND started_at_utc_ms >= $from))
            ORDER BY started_at_utc_ms,scope,evidence
            """;
        command.Parameters.AddWithValue("$from", CeilingMilliseconds(from));
        command.Parameters.AddWithValue("$to", CeilingMilliseconds(to));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            json.WriteStartObject();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                json.WritePropertyName(reader.GetName(i));
                switch (reader.GetValue(i))
                {
                    case DBNull: json.WriteNullValue(); break;
                    case long integer: json.WriteNumberValue(integer); break;
                    case double real: json.WriteNumberValue(real); break;
                    case byte[] blob: json.WriteBase64StringValue(blob); break;
                    case string value: json.WriteStringValue(value); break;
                    default: throw new InvalidDataException($"未知的 SQLite 值类型：{reader.GetName(i)}");
                }
            }
            json.WriteEndObject();
        }
    }

    private static long CeilingMilliseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var milliseconds = Math.DivRem(ticks, TimeSpan.TicksPerMillisecond, out var remainder);
        return milliseconds + (remainder > 0 ? 1 : 0);
    }
}
