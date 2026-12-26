using System.Globalization;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Query;

internal static class AgentEvents
{
    // A person's Claude input. Logs before promptSource existed (e.g. 2.1.132) mark typed text, slash commands
    // and interrupt notices identically; there typed text is what the interactive entrypoints wrote, minus the
    // wrappers Claude Code adds. sdk-cli is another program driving Claude (e.g. inbox notices).
    internal const string ClaudeInputSql = """
        row_type='user' AND block_type IS NOT 'tool_result' AND NOT EXISTS (
            SELECT 1 FROM json_each(content,'$.tools') WHERE value->>'type'='tool_result')
        """;
    internal const string ClaudePromptSql = $"""
        coalesce({ClaudeInputSql} AND is_sidechain=0 AND (prompt_source IS NOT NULL OR
            entrypoint IN ('cli','claude-vscode') AND (
                SELECT ltrim(value->>'text') NOT LIKE '<command-%'
                   AND ltrim(value->>'text') NOT LIKE '<local-command-%'
                   AND (value->>'text') NOT LIKE '[Request interrupted%'
                FROM json_each(content,'$.parts')
                WHERE value->>'type'='text' AND trim(value->>'text',char(9,10,13,32)) <> ''
                ORDER BY key LIMIT 1)),0)
        """;

    internal static string CodexKey(string? item, string? src, string? turn, long at) =>
        item is { Length: > 0 } ? "item:" + item : src is { Length: > 0 } ? "src:" + src : $"ts:{turn}:{at}";

    internal sealed record ToolCalls(string Names, byte[]? Raw, long Observed, long Seq);
    internal sealed record Step(string Conversation, long Index, string? Type, long? Created, long Observed,
        long ActivityAt, long FirstObserved, long FirstSeq, long Seq, string? Source, string? Content, ToolCalls? Tools)
    {
        internal long At => Created ?? FirstObserved;
    }

    // Fold within each stream first. A rebuilt stream may have additional calls at the same step.
    internal static IEnumerable<(Step Step, string Stream)> FinalSteps(IReadOnlyList<FactStream> streams, bool includeTools = false)
    {
        foreach (var stream in streams)
        {
            var steps = new Dictionary<(string Conversation, long Index), Step>();
            foreach (var step in AntigravitySteps(stream.Paths, long.MaxValue, includeContent: false, includeTools: includeTools))
                steps[(step.Conversation, step.Index)] = step;
            foreach (var step in steps.Values) yield return (step, stream.Id);
        }
    }

    // Yield every revision for day's activity spans. A transcript consumes the final revision of each step.
    internal static IEnumerable<Step> AntigravitySteps(IReadOnlyList<string> paths, long to, bool includeContent, HashSet<string>? family = null, bool includeTools = false)
    {
        var steps = new Dictionary<string, Step>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            using var db = SegmentRows.Open(path);
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("""
                SELECT 1 FROM _segment WHERE
                  (event_time_min IS NULL OR event_time_min < $p0) OR (observed_time_min IS NULL OR observed_time_min < $p0)
                """, to) is null) continue;
            cmd.CommandText = $"""
                SELECT key,conversation,step_index,step_type,created_at,at,op,seq,{(includeContent ? "source,content" : "NULL,NULL")},unknown,
                    {(includeTools ? "tool_calls_json,raw_zstd" : "NULL,NULL")}
                FROM step WHERE op != 'gone' ORDER BY seq
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetString(0);
                steps.TryGetValue(key, out var prev);
                var slash = key.LastIndexOf('/');
                var conv = r.Text(1) ?? prev?.Conversation ?? (slash > 0 ? key[..slash] : key);
                if (family != null && !family.Contains(conv)) continue;
                var index = r.Number(2) ?? prev?.Index ??
                    (slash > 0 && long.TryParse(key.AsSpan(slash + 1), CultureInfo.InvariantCulture, out var parsed) ? parsed : 0);
                var seq = r.GetInt64(7);
                var observed = r.GetInt64(5);
                var created = r.Number(4);
                var unknown = SegmentDb.Names(r.Text(10));
                var type = unknown.Contains("step_type") ? null : r.Text(3) ?? prev?.Type;
                var source = unknown.Contains("source") ? null : r.Text(8) ?? prev?.Source;
                var content = unknown.Contains("content") ? null : r.Text(9) ?? prev?.Content;
                var tools = prev?.Tools;
                if (includeTools)
                {
                    var names = unknown.Contains("tool_calls_json") ? null : r.Text(11) ?? tools?.Names;
                    if (string.IsNullOrEmpty(names)) tools = null;
                    else if (!r.IsDBNull(11))
                        tools = new(names, r.IsDBNull(12) ? null : (byte[])r.GetValue(12), observed, seq);
                    else if (!r.IsDBNull(12))
                    {
                        // A status-only patch also writes raw_zstd. Only a new tool_calls block revises arguments.
                        var raw = (byte[])r.GetValue(12);
                        using var doc = JsonDocument.Parse(RawJson.Read(raw));
                        if (doc.RootElement.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                            tools = new(names, raw, observed, seq);
                    }
                }
                var step = new Step(conv, index, type, unknown.Contains("created_at") ? null : created ?? prev?.Created, observed, created ?? observed,
                    prev?.FirstObserved ?? observed, prev?.FirstSeq ?? seq, seq, source, content, tools);
                steps[key] = step;
                if (r.GetString(6) != "carry") yield return step;
            }
        }
    }
}
