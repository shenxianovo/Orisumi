using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;
using static Orisumi.Query.Rules;

namespace Orisumi.Cli;

internal static partial class RulesCommand
{
    private sealed record ListedStatement(string Key, string? Kind, string? BodyJson, string? Note, string At,
        string Stream, long Seq, long Version);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
    [JsonSerializable(typeof(ListedStatement[]))]
    private sealed partial class RulesJson : JsonSerializerContext;

    internal static Command Create(Option<string?> store, TextWriter output)
    {
        var rules = new Command("rules", "查看和编辑声明。");
        var list = new Command("list", "列出当前声明。");
        AddList(rules);
        AddList(list);
        rules.Add(list);

        var kind = new Option<string?>("--kind") { Description = "声明类型。rule/titles 和 rule/devices 可省略。" };
        var key = new Argument<string>("key")
        {
            DefaultValueFactory = _ => "rule/titles",
            Arity = ArgumentArity.ZeroOrOne
        };
        var file = new Option<string?>("--file");
        var stdin = new Option<bool>("--from-stdin");
        var note = new Option<string?>("--note");
        var edit = new Command("edit", "编辑 JSON 声明。") { kind, key, file, stdin, note };
        edit.SetAction(result =>
        {
            var path = result.GetValue(file);
            var fromStdin = result.GetValue(stdin);
            if (path != null && fromStdin) throw new ArgumentException("--file 和 --from-stdin 不能同时使用。");
            var location = Location(result);
            var id = result.GetRequiredValue(key);
            var known = TryGetDefinition(id, out var rule);
            var category = result.GetValue(kind) ?? (known ? rule.Kind : throw new ArgumentException($"{id} 需要 --kind。"));
            if (known && category != rule.Kind) throw new ArgumentException($"{id} 的 --kind 必须为 {rule.Kind}。");
            var latest = Latest(location).GetValueOrDefault(id);
            var current = latest.Gone ? null : latest.Row;
            var initial = current?.BodyJson ?? (known ? rule.Empty : "{}\n");
            var input = path != null ? File.ReadAllText(path, Encoding.UTF8)
                : fromStdin ? Console.In.ReadToEnd() : FromEditor(initial);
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

            using var writer = new SegmentStreamWriter(location.Root, StatementsSchema.Schema, Commands.HostBuild);
            // The editor may have been open while another writer advanced this key.
            var version = NextVersion(location, id);
            writer.Run(round =>
            {
                var old = round.GetState("statement", id);
                var fields = new Dictionary<string, object?> { ["version"] = version };
                Add("kind", category);
                Add("body_json", sameBody ? current!.BodyJson! : input.Trim());
                Add("note", rationale);
                return round.WriteState("statement", id, "set", Now(), "cli", fields);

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
            if (!Active(location).ContainsKey(id)) { output.WriteLine("未修改。"); return; }
            using var writer = new SegmentStreamWriter(location.Root, StatementsSchema.Schema, Commands.HostBuild);
            var version = NextVersion(location, id);
            writer.Run(round => round.WriteState("statement", id, "gone", Now(), "cli",
                new Dictionary<string, object?> { ["version"] = version, ["note"] = result.GetValue(deleteNote) }));
            output.WriteLine($"已删除 {id}。");
        });
        rules.Add(delete);
        return rules;

        Store Location(ParseResult result) => new(result.GetValue(store) ?? Instance.DefaultRoot());

        void AddList(Command command)
        {
            var filter = new Option<string?>("--kind");
            var json = new Option<bool>("--json");
            var zone = RangeOptions.ZoneOption();
            command.Add(zone);
            command.Add(filter);
            command.Add(json);
            command.SetAction(result =>
            {
                var rows = Active(Location(result)).Values.Where(r => result.GetValue(filter) is not { } k || r.Kind == k)
                    .OrderBy(r => r.Key, StringComparer.Ordinal).ToArray();
                if (result.GetValue(json))
                {
                    var timeZone = QueryRange.ResolveZone(result.GetValue(zone));
                    var statements = rows.Select(r => new ListedStatement(r.Key, r.Kind, r.BodyJson, r.Note,
                        QueryRange.Format(r.At, timeZone), r.StreamId, r.Seq, r.Version)).ToArray();
                    output.WriteLine(JsonSerializer.Serialize(statements, RulesJson.Default.ListedStatementArray));
                }
                else if (rows.Length == 0) output.WriteLine("暂无声明。");
                else foreach (var row in rows) output.WriteLine($"{row.Key} [{row.Kind}] {row.BodyJson} {row.Note}".TrimEnd());
            });
        }
    }

    private static long NextVersion(Store store, string key) =>
        checked((Latest(store).GetValueOrDefault(key).Row?.Version ?? 0) + 1);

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
