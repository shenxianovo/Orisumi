using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static class FactQuery
{
    public static bool Write(JsonOutput output, Store location, IEnumerable<string> refs)
    {
        var streams = FactDevice.Read(location).SelectMany(device => device.Sources.SelectMany(source =>
            source.Value.Select(stream => (source.Key, Stream: stream, Device: device))))
            .ToDictionary(s => (s.Key, s.Stream.Id));
        var local = QueryRange.ResolveZone(null);
        var found = true;
        foreach (var value in refs)
        {
            if (FactRef.Parse(value) is { } address && streams.TryGetValue((address.Source, address.Stream), out var entry)
                && entry.Stream.SegmentFor(address.Seq) is { } path && Write(output, value, address, entry.Device, path, local)) continue;
            output.WriteObject(json =>
            {
                json.WriteString("ref", value);
                json.WriteString("error", "找不到对应的事实行");
            });
            found = false;
        }
        return found;
    }

    private static bool Write(JsonOutput output, string value, FactRef address, FactDevice device, string path, TimeZoneInfo local)
    {
        using var db = SegmentDb.Open(path);
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$p0", address.Seq);
        // seq also addresses the shared channel and coverage rows (see _readme).
        foreach (var kind in Names(db, "SELECT name FROM _kinds").Append("channel").Append("_coverage"))
        {
            cmd.CommandText = $"SELECT * FROM {SegmentDb.Identifier(kind)} WHERE seq=$p0";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) continue;
            var times = Names(db, "SELECT name FROM _fields WHERE kind=$kind AND unit='utc_ms'", kind);
            output.WriteObject(json =>
            {
                json.WriteString("ref", value);
                json.WriteString("source", address.Source);
                json.WriteString("stream", address.Stream);
                json.WriteString("device", device.Key);
                json.WriteString("device_name", device.Name);
                json.WriteString("segment", Path.GetFileName(path));
                json.WriteString("kind", kind);
                json.WriteStartObject("row");
                byte[]? raw = null;
                for (var i = 0; i < r.FieldCount; i++)
                {
                    if (r.IsDBNull(i)) continue;
                    var name = r.GetName(i);
                    if (name == "raw_zstd") { raw = (byte[])r.GetValue(i); continue; }
                    json.WritePropertyName(name);
                    switch (r.GetValue(i))
                    {
                        case string content when name == "content": JsonOrText(json, content); break;
                        case string text: json.WriteStringValue(text); break;
                        case long n: json.WriteNumberValue(n); break;
                        case double n: json.WriteNumberValue(n); break;
                        case byte[] blob: json.WriteBase64StringValue(blob); break;
                        default: throw new InvalidDataException($"未知的 SQLite 列类型：{name}");
                    }
                    if (times.Contains(name)) json.WriteString(name + "_local", QueryRange.Format(r.GetInt64(i), local));
                }
                json.WriteEndObject();
                WriteConfirmations(json, db, address.Seq);
                if (raw != null)
                {
                    json.WritePropertyName("raw");
                    JsonOrText(json, RawJson.Read(raw));
                }
            });
            return true;
        }
        return false;
    }

    private static void WriteConfirmations(Utf8JsonWriter json, SqliteConnection db, long seq)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT field,requested_at,observed_at,confirmed_run FROM _confirmed WHERE value_seq=$seq ORDER BY field";
        cmd.Parameters.AddWithValue("$seq", seq);
        using var rows = cmd.ExecuteReader();
        if (!rows.Read()) return;
        json.WriteStartObject("confirmed");
        do
        {
            json.WriteStartObject(rows.GetString(0));
            if (rows.IsDBNull(1)) json.WriteNull("requested_at");
            else json.WriteNumber("requested_at", rows.GetInt64(1));
            json.WriteNumber("observed_at", rows.GetInt64(2));
            json.WriteNumber("confirmed_run", rows.GetInt64(3));
            json.WriteEndObject();
        } while (rows.Read());
        json.WriteEndObject();
    }

    private static List<string> Names(SqliteConnection db, string sql, string? kind = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        if (kind != null) cmd.Parameters.AddWithValue("$kind", kind);
        using var rows = cmd.ExecuteReader();
        var names = new List<string>();
        while (rows.Read()) names.Add(rows.GetString(0));
        return names;
    }

    private static void JsonOrText(Utf8JsonWriter json, string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value);
            doc.RootElement.WriteTo(json);
        }
        catch (JsonException) { json.WriteStringValue(value); }
    }
}
