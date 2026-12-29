using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using static Orisumi.Capture.Segments.SegmentDb;

namespace Orisumi.Dev;

internal static partial class MigrateV8Command
{
    private static bool NeedsTokens(KindSpec kind) => kind.Name == "step" &&
        kind.Fields.Any(f => f.Name == "input_tokens" && SegmentContract.NeedsTokenMigration(f.Description));

    // Project the changes onto the declarations in this segment, retaining its exact envelope and field order.
    private static StreamSchema Target(StreamSchema schema)
    {
        var latest = DeclaredSchemas.For(schema.Category, schema.Source)!;
        return schema with { Kinds = schema.Kinds.Select(Change).ToArray() };

        KindSpec Change(KindSpec kind)
        {
            var declaration = latest.Kinds.FirstOrDefault(k => k.Name == kind.Name);
            if (declaration == null) return kind;
            if (schema.Source == "statements" && kind.Name == "statement")
                return kind with
                {
                    Observation = declaration.Observation, IdentityScope = declaration.IdentityScope,
                    Description = declaration.Description, Limitations = declaration.Limitations,
                    Fields = [declaration.Fields.Single(f => f.Name == "version"), .. kind.Fields.Where(f => f.Name != "version")]
                };
            if (schema.Source == "antigravity")
            {
                if (!NeedsTokens(kind)) return kind;
                var description = declaration.Fields.Single(f => f.Name == "input_tokens").Description;
                return kind with { Fields = kind.Fields.Select(f => f.Name == "input_tokens" ? f with { Description = description } : f).ToArray() };
            }
            if (schema.Source is not ("x" or "bilibili")) return kind;
            return kind with
            {
                Fields = kind.Fields.Select(field =>
                {
                    var name = SegmentContract.V8FieldName(schema.Source, kind.Name, field.Name);
                    var current = declaration.Fields.FirstOrDefault(f => f.Name == name);
                    return field with { Name = name, Description = current?.Description ?? field.Description };
                }).ToArray()
            };
        }
    }

    private static void Transform(SqliteConnection db, Item item, SqliteConnection source, TokenHistory history)
    {
        var key = item.Key;
        var original = SegmentSchema.Read(db, key.Category, key.Source);
        var target = Target(original);
        Require(target.SchemaHash == item.SchemaHash, $"Schema changed: {item.Input}");
        db.Transaction(cmd =>
        {
            foreach (var (before, after) in original.Kinds.Zip(target.Kinds))
            {
                if (before.Observation == after.Observation && before.IdentityScope == after.IdentityScope &&
                    before.Description == after.Description && before.Limitations == after.Limitations &&
                    before.Fields.SequenceEqual(after.Fields))
                    continue;
                if (key.Source == "antigravity" && NeedsTokens(before)) history.Normalize(source, cmd, before);
                if (!before.ColumnNames.SequenceEqual(after.ColumnNames))
                    Rebuild(db, cmd, key.Source, before, after);
                cmd.Execute("""
                    UPDATE _kinds SET observation=$p0,identity_scope=$p1,description=$p2,limitations=$p3 WHERE name=$p4
                    """, after.ObservationText, after.IdentityScopeText, after.Description, after.Limitations, after.Name);
                cmd.Execute("DELETE FROM _fields WHERE kind=$p0", after.Name);
                foreach (var (ordinal, f) in after.Fields.Index())
                    cmd.InsertRow("_fields", after.Name, ordinal, f.Name, f.SqlType, f.Unit, f.Channel, f.Together, f.EmptyMeaning, f.Description);
            }
        });
        var actual = SegmentSchema.Read(db, key.Category, key.Source);
        Require(actual.SchemaHash == item.SchemaHash, $"Rewritten schema mismatch: {key}");
        db.Transaction(cmd =>
        {
            cmd.Execute("UPDATE _segment SET revision=$p0, schema_hash=$p1, write_version=$p2",
                item.NewRevision, actual.SchemaHash, item.After.WriteVersion);
            cmd.Execute("UPDATE _readme SET text=$p0", SegmentDescriptions.Readme(actual));
        });
    }

    private static string[] NamesIn(string? list) =>
        list?.TrimStart().StartsWith('[') == true
            ? JsonSerializer.Deserialize<string[]>(list, Json) ?? throw new InvalidDataException("Invalid field list")
            : Names(list);

    private static void Rebuild(SqliteConnection db, SqliteCommand cmd, string source, KindSpec before, KindSpec after)
    {
        var table = Identifier(before.Name);
        Require(Columns(db, before.Name).Keys.SequenceEqual(before.ColumnNames), $"Undeclared columns: {table}");
        var columns = before.ColumnNames.ToDictionary(name => SegmentContract.V8FieldName(source, before.Name, name));
        var renamed = columns.Where(pair => pair.Key != pair.Value).ToArray();
        if (renamed.Length > 0 && before.Shape == KindShape.State)
        {
            // Segment readers expect comma-separated names, also for old segments that stored JSON arrays.
            db.CreateFunction<string?, string?>("rename_fields", list =>
            {
                if (list == null) return null;
                var fields = NamesIn(list);
                return fields.Length == 0 ? null : string.Join(',', fields.Select(f => SegmentContract.V8FieldName(source, before.Name, f)));
            });
            foreach (var (name, old) in renamed)
                cmd.Execute($"UPDATE _confirmed SET field=$p0 WHERE field=$p1 AND value_seq IN (SELECT seq FROM {table})", name, old);
        }
        string Expression(string column)
        {
            if (column == "version" && source == "statements" && !columns.ContainsKey(column)) return "at";
            if (renamed.Length > 0 && before.Shape == KindShape.State && column is "unknown" or "cleared")
                return $"rename_fields({Identifier(column)})";
            return Identifier(columns[column]);
        }
        var select = string.Join(',', after.ColumnNames.Select(Expression));
        cmd.Execute($"ALTER TABLE {table} RENAME TO _v8_old");
        cmd.Execute(after.Ddl);
        cmd.Execute($"INSERT INTO {table} SELECT {select} FROM _v8_old");
        cmd.Execute("DROP TABLE _v8_old");
    }

    // Same JSON property names as Antigravity's TranscriptCursor.Inputs and StepInput.
    private sealed record TokenPair(long? Raw, long? Cache);
    private sealed record TokenRow(long Seq, string Key, string Op, long? Input, long? Cache, string? Unknown, string? Cleared);

    private static IEnumerable<TokenRow> Steps(SqliteConnection db)
    {
        var columns = Columns(db, "step");
        if (!columns.ContainsKey("input_tokens")) yield break;
        var cache = columns.ContainsKey("cache_read_tokens") ? "cache_read_tokens" : "NULL";
        var cleared = columns.ContainsKey("cleared") ? "cleared" : "NULL";
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT seq,key,op,input_tokens,{cache},unknown,{cleared} FROM step ORDER BY seq";
        using var row = cmd.ExecuteReader();
        while (row.Read())
            yield return new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.Number(3), row.Number(4), row.Text(5), row.Text(6));
    }

    private static IEnumerable<(string Scope, JsonObject Value)> Cursors(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT scope,value_json FROM _progress WHERE scope GLOB 'cursor:*' ORDER BY scope";
        using var row = cmd.ExecuteReader();
        while (row.Read())
            yield return (row.GetString(0), JsonNode.Parse(row.GetString(1))!.AsObject());
    }

    private sealed class TokenHistory
    {
        private readonly Dictionary<string, TokenPair> inputs = [];
        private Key? previous;

        internal void Begin(Item item)
        {
            if (previous?.StreamId != item.Key.StreamId || previous.SegmentNo + 1 != item.Key.SegmentNo) inputs.Clear();
            previous = item.Key;
            if (item.Action == "rewrite") return;

            // An already migrated predecessor can supply a baseline for a legacy successor.
            using var db = SegmentDb.Open(item.Input);
            Require(Inspect(db, item.Key, item.Revision) == item.Before, $"Source changed: {item.Input}");
            foreach (var row in Steps(db)) Fold(row, legacy: false);
            foreach (var (scope, cursor) in Cursors(db))
                if (cursor["Inputs"]?.Deserialize<Dictionary<long, TokenPair>>() is { } saved)
                    foreach (var (index, pair) in saved)
                        inputs[scope["cursor:".Length..] + "/" + index.ToString(CultureInfo.InvariantCulture)] = pair;
        }

        private TokenRow Fold(TokenRow row, bool legacy)
        {
            if (row.Op == "gone")
            {
                inputs.Remove(row.Key);
                return row;
            }
            var unknown = NamesIn(row.Unknown);
            var cleared = NamesIn(row.Cleared);
            bool Missing(string name) => unknown.Contains(name) || cleared.Contains(name);
            if (row.Input == null && row.Cache == null && !Missing("input_tokens") && !Missing("cache_read_tokens"))
                return row;

            var prior = inputs.GetValueOrDefault(row.Key);
            var cache = Missing("cache_read_tokens") ? null : row.Cache ?? prior?.Cache;
            var raw = Missing("input_tokens") ? null : row.Input ?? prior?.Raw;
            if (!legacy && row.Input != null) raw = checked(row.Input - cache);
            inputs[row.Key] = new(raw, cache);
            if (!legacy) return row;

            var total = checked(raw + cache);
            if (total == null && !unknown.Contains("input_tokens")) unknown = [.. unknown, "input_tokens"];
            return row with { Input = total, Unknown = List(unknown), Cleared = List(cleared.Where(f => f != "input_tokens")) };

            static string? List(IEnumerable<string> fields) => string.Join(',', fields) is { Length: > 0 } value ? value : null;
        }

        internal IEnumerable<TokenRow> Project(SqliteConnection source)
        {
            foreach (var row in Steps(source)) yield return Fold(row, legacy: true);
        }

        internal IEnumerable<(string Scope, JsonObject Value)> ProjectCursors(SqliteConnection source)
        {
            var byScope = new Dictionary<string, Dictionary<long, TokenPair>>();
            foreach (var (key, pair) in inputs)
            {
                var slash = key.LastIndexOf('/');
                if (slash < 1 || !long.TryParse(key.AsSpan(slash + 1), CultureInfo.InvariantCulture, out var index)) continue;
                var scope = "cursor:" + key[..slash];
                if (!byScope.TryGetValue(scope, out var steps)) byScope[scope] = steps = [];
                steps[index] = pair;
            }
            foreach (var (scope, cursor) in Cursors(source))
            {
                cursor["Inputs"] = JsonSerializer.SerializeToNode(byScope.GetValueOrDefault(scope) ?? []);
                yield return (scope, cursor);
            }
        }

        internal void Normalize(SqliteConnection source, SqliteCommand cmd, KindSpec step)
        {
            // Read from the untouched source while updating the separate staging database.
            foreach (var original in Steps(source))
            {
                var row = Fold(original, legacy: true);
                if (row == original) continue;
                if (step.HasCleared)
                    cmd.Execute("UPDATE step SET input_tokens=$p0,unknown=$p1,cleared=$p2 WHERE seq=$p3",
                        row.Input, row.Unknown, row.Cleared, row.Seq);
                else
                    cmd.Execute("UPDATE step SET input_tokens=$p0,unknown=$p1 WHERE seq=$p2", row.Input, row.Unknown, row.Seq);
            }
            foreach (var (scope, cursor) in ProjectCursors(source))
                cmd.Execute("UPDATE _progress SET value_json=$p0 WHERE scope=$p1", cursor.ToJsonString(), scope);
        }
    }
}
