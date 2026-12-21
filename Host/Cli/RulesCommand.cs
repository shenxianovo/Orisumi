using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli.Day;
using Orisumi.Core;

namespace Orisumi.Cli;

internal static partial class RulesCommand
{
    internal sealed record Statement(string Key, string? Kind, string? BodyJson, string? Note, long At, string StreamId, long Seq);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
    [JsonSerializable(typeof(Statement[]))]
    private sealed partial class RulesJson : JsonSerializerContext;

    // Rules the queries read. Each is checked before it is saved, since a broken one stops every query.
    private static readonly Dictionary<string, (string Kind, string Empty, Action<string> Check)> Known = new(StringComparer.Ordinal)
    {
        ["rule/titles"] = ("title_rules", "{\n  \"rules\": []\n}\n", json => DayTitles.Parse(json)),
        ["rule/devices"] = ("device_rules", "{\n  \"devices\": []\n}\n", json => DeviceRules.Parse(json))
    };

    internal static string? Body(Store store, string key)
    {
        if (Active(store).GetValueOrDefault(key) is not { } rule) return null;
        var kind = Known[key].Kind;
        return rule.Kind == kind ? rule.BodyJson
            : throw new InvalidDataException($"{key} 的 kind 必须为 {kind}，当前为 {rule.Kind ?? "(空)"}。");
    }

    internal static Dictionary<string, Statement> Active(Store store) =>
        Latest(store).Where(pair => !pair.Value.Gone).ToDictionary(pair => pair.Key, pair => pair.Value.Row);

    // The winning row of each key across streams, deletions included.
    private static Dictionary<string, (Statement Row, bool Gone)> Latest(Store store)
    {
        var winners = new Dictionary<string, (Statement Row, bool Gone)>(StringComparer.Ordinal);
        foreach (var stream in store.StatementStreams())
        {
            var local = new Dictionary<string, (Statement Row, bool Gone)>(StringComparer.Ordinal);
            long? prevSegNo = null;
            foreach (var segment in store.LatestSegments("statements", "statements", stream))
            {
                var segNo = segment.File.SegmentNo;
                var contiguous = prevSegNo == null || segNo == prevSegNo.Value + 1;
                prevSegNo = segNo;
                if (!contiguous) local.Clear();
                var prior = local.Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var r in SegmentRows.Read([segment.Path], "SELECT key,op,at,seq,kind,body_json,note,unknown FROM statement ORDER BY seq"))
                {
                    var key = r.GetString(0);
                    var op = r.GetString(1);
                    if (op == "carry" && prior.Contains(key)) continue;
                    local.TryGetValue(key, out var previous);
                    var old = previous.Gone ? null : previous.Row;
                    var unknown = SegmentDb.Names(r.Text(7));
                    string? Field(int i, string name, string? fallback) =>
                        unknown.Contains(name) ? null : r.Text(i) ?? fallback;
                    var candidate = (Row: new Statement(key, Field(4, "kind", old?.Kind), Field(5, "body_json", old?.BodyJson),
                        Field(6, "note", old?.Note), r.GetInt64(2), stream, r.GetInt64(3)), Gone: op == "gone");
                    local[key] = candidate;
                    if (!winners.TryGetValue(key, out var best) || Compare(candidate.Row, best.Row) > 0)
                        winners[key] = candidate;
                }
            }
        }
        return winners;

        static int Compare(Statement a, Statement b)
        {
            var time = a.At.CompareTo(b.At);
            if (time != 0) return time;
            var sequence = a.Seq.CompareTo(b.Seq);
            return sequence != 0 ? sequence : string.CompareOrdinal(a.StreamId, b.StreamId);
        }
    }

    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var rules = new Command("rules", "查看和编辑声明。");
        var list = new Command("list", "列出当前声明。");
        AddList(rules);
        AddList(list);
        rules.Add(list);

        var kind = new Option<string?>("--kind") { Description = "声明类型。rule/titles 和 rule/devices 可省略。" };
        var key = new Option<string>("--key") { DefaultValueFactory = _ => "rule/titles" };
        var file = new Option<string?>("--file");
        var stdin = new Option<bool>("--from-stdin");
        var note = new Option<string?>("--note");
        var edit = new Command("edit", "编辑 JSON 声明。") { kind, key, file, stdin, note };
        edit.SetAction(result =>
        {
            var location = Location(result);
            var id = result.GetRequiredValue(key);
            var known = Known.TryGetValue(id, out var rule);
            var category = result.GetValue(kind) ?? (known ? rule.Kind : throw new ArgumentException($"{id} 需要 --kind。"));
            if (known && category != rule.Kind) throw new ArgumentException($"{id} 的 --kind 必须为 {rule.Kind}。");
            var latest = Latest(location).GetValueOrDefault(id);
            var current = latest.Gone ? null : latest.Row;
            var initial = current?.BodyJson ?? (known ? rule.Empty : "{}\n");
            var input = result.GetValue(file) is { } path ? File.ReadAllText(path, Encoding.UTF8)
                : result.GetValue(stdin) ? Console.In.ReadToEnd() : FromEditor(initial);
            using var parsed = JsonDocument.Parse(input);
            if (known) rule.Check(input);
            var rationale = result.GetValue(note) ?? current?.Note ?? "";
            var sameBody = false;
            if (current?.BodyJson != null)
            {
                try
                {
                    using var original = JsonDocument.Parse(current.BodyJson);
                    sameBody = JsonElement.DeepEquals(original.RootElement, parsed.RootElement);
                }
                catch (JsonException) { sameBody = false; }
            }
            if (sameBody && current!.Kind == category && (current.Note ?? "") == rationale)
            {
                output.WriteLine("未修改。");
                return;
            }

            // Outrank the latest row even when it is a deletion stamped by a device with a faster clock.
            var writeAt = latest.Row != null ? Math.Max(Now(), latest.Row.At + 1) : Now();
            using var writer = new SegmentStreamWriter(location.Root, StatementsSchema.Schema, Commands.HostVersion);
            writer.Run(round =>
            {
                var old = round.GetState("statement", id);
                var fields = new Dictionary<string, object?>();
                Add("kind", category);
                Add("body_json", sameBody ? current!.BodyJson! : input.Trim());
                Add("note", rationale);
                return round.WriteState("statement", id, "set", writeAt, "cli", fields);

                void Add(string field, string value)
                {
                    if (!Equals(old?.Values.GetValueOrDefault(field), value)) fields[field] = value;
                }
            });
            output.WriteLine($"已保存 {id}。");
        });
        rules.Add(edit);

        var deleteKey = new Argument<string>("key");
        var deleteNote = new Option<string?>("--note");
        var delete = new Command("delete", "删除当前声明。") { deleteKey, deleteNote };
        delete.SetAction(result =>
        {
            var location = Location(result);
            var id = result.GetRequiredValue(deleteKey);
            if (!Active(location).TryGetValue(id, out var current)) { output.WriteLine("未修改。"); return; }
            var writeAt = Math.Max(Now(), current.At + 1);
            using var writer = new SegmentStreamWriter(location.Root, StatementsSchema.Schema, Commands.HostVersion);
            writer.Run(round => round.WriteState("statement", id, "gone", writeAt, "cli",
                new Dictionary<string, object?> { ["note"] = result.GetValue(deleteNote) }));
            output.WriteLine($"已删除 {id}。");
        });
        rules.Add(delete);
        return rules;

        Store Location(ParseResult result) => new(result.GetValue(store) ?? Instance.DefaultRoot());

        void AddList(Command command)
        {
            var filter = new Option<string?>("--kind");
            var json = new Option<bool>("--json");
            command.Add(filter);
            command.Add(json);
            command.SetAction(result =>
            {
                var rows = Active(Location(result)).Values.Where(r => result.GetValue(filter) is not { } k || r.Kind == k)
                    .OrderBy(r => r.Key, StringComparer.Ordinal).ToArray();
                if (result.GetValue(json)) output.WriteLine(JsonSerializer.Serialize(rows, RulesJson.Default.StatementArray));
                else if (rows.Length == 0) output.WriteLine("暂无声明。");
                else foreach (var row in rows) output.WriteLine($"{row.Key} [{row.Kind}] {row.BodyJson} {row.Note}".TrimEnd());
            });
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal static (string FileName, string[] Arguments) ParseEditor(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0) throw new ArgumentException("请设置 VISUAL 或 EDITOR，或使用 --file / --from-stdin。");
        if (File.Exists(trimmed)) return (trimmed, []);
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var hasToken = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c == '\'' && !inDouble) { inSingle = !inSingle; hasToken = true; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; hasToken = true; continue; }
            if (c == '\\' && !inSingle && !OperatingSystem.IsWindows() && i + 1 < trimmed.Length)
            {
                current.Append(trimmed[++i]);
                hasToken = true;
                continue;
            }
            if (char.IsWhiteSpace(c) && !inSingle && !inDouble)
            {
                if (hasToken) { tokens.Add(current.ToString()); current.Clear(); hasToken = false; }
                continue;
            }
            current.Append(c);
            hasToken = true;
        }
        if (inSingle || inDouble) throw new ArgumentException("VISUAL/EDITOR 引号未闭合。");
        if (hasToken) tokens.Add(current.ToString());
        if (tokens.Count == 0) throw new ArgumentException("请设置 VISUAL 或 EDITOR，或使用 --file / --from-stdin。");
        return (tokens[0], tokens.Skip(1).ToArray());
    }

    private static string FromEditor(string initial)
    {
        var editor = Environment.GetEnvironmentVariable("VISUAL");
        if (string.IsNullOrWhiteSpace(editor)) editor = Environment.GetEnvironmentVariable("EDITOR");
        if (string.IsNullOrWhiteSpace(editor)) throw new ArgumentException("请设置 VISUAL 或 EDITOR，或使用 --file / --from-stdin。");
        var (fileName, extraArgs) = ParseEditor(editor);
        var path = Path.Combine(Path.GetTempPath(), $"orisumi-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, initial);
            var start = new ProcessStartInfo { FileName = fileName, UseShellExecute = false };
            foreach (var arg in extraArgs) start.ArgumentList.Add(arg);
            start.ArgumentList.Add(path);
            using var process = Process.Start(start) ?? throw new IOException("无法启动编辑器。");
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException($"编辑器退出码 {process.ExitCode}。");
            return File.ReadAllText(path);
        }
        finally { File.Delete(path); }
    }
}
