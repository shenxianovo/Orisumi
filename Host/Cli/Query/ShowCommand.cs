using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Cli.Day;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static class ShowCommand
{
    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var refs = new Argument<string[]>("ref") { Arity = ArgumentArity.OneOrMore };
        var command = new Command("show", "按来源/流/序号读取原始行，输出 JSON Lines。") { refs };
        command.SetAction(result =>
        {
            var location = new Store(result.GetValue(store) ?? Instance.DefaultRoot());
            var streams = FactDevice.Read(location).SelectMany(device => device.Sources.SelectMany(source =>
                source.Value.Select(stream => (source.Key, Stream: stream, Device: device.Name ?? device.Key))))
                .ToDictionary(s => (s.Key, s.Stream.Id));
            var local = DayRange.Create(null, null);
            var code = 0;
            foreach (var value in result.GetRequiredValue(refs))
            {
                if (FactRef.Parse(value) is { } address && streams.TryGetValue((address.Source, address.Stream), out var entry)
                    && entry.Stream.SegmentFor(address.Seq) is { } path && Write(output, value, address, entry.Device, path, local)) continue;
                JsonLine.Write(output, json =>
                {
                    json.WriteString("ref", value);
                    json.WriteString("error", "找不到对应的事实行");
                });
                code = 1;
            }
            return code;
        });
        return command;
    }

    private static bool Write(TextWriter output, string value, FactRef address, string device, string path, DayRange local)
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
            JsonLine.Write(output, json =>
            {
                json.WriteString("ref", value);
                json.WriteString("source", address.Source);
                json.WriteString("stream", address.Stream);
                json.WriteString("device", device);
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
                        case string content when name == "content": JsonLine.JsonOrText(json, content); break;
                        case string text: json.WriteStringValue(text); break;
                        case long n: json.WriteNumberValue(n); break;
                        case double n: json.WriteNumberValue(n); break;
                        case byte[] blob: json.WriteBase64StringValue(blob); break;
                        default: throw new InvalidDataException($"未知的 SQLite 列类型：{name}");
                    }
                    if (times.Contains(name)) json.WriteString(name + "_local", local.Format(r.GetInt64(i)));
                }
                json.WriteEndObject();
                if (raw != null)
                {
                    json.WritePropertyName("raw");
                    JsonLine.JsonOrText(json, RawJson.Read(raw));
                }
            });
            return true;
        }
        return false;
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
}
