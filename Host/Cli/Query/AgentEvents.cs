using System.Globalization;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;

namespace Orisumi.Cli;

internal static class AgentEvents
{
    // A person's Claude input. Logs before promptSource existed (e.g. 2.1.132) mark typed text, slash commands
    // and interrupt notices identically; there typed text is what the interactive entrypoints wrote, minus the
    // wrappers Claude Code adds. sdk-cli is another program driving Claude (e.g. inbox notices).
    internal const string ClaudePromptSql = """
        coalesce(row_type='user' AND is_sidechain=0 AND (prompt_source IS NOT NULL OR block_type='text'
          AND entrypoint IN ('cli','claude-vscode') AND json_extract(content,'$.text') <> ''
          AND ltrim(json_extract(content,'$.text')) NOT LIKE '<command-%'
          AND ltrim(json_extract(content,'$.text')) NOT LIKE '<local-command-%'
          AND json_extract(content,'$.text') NOT LIKE '[Request interrupted%'),0)
        """;

    internal static string CodexKey(string? item, string? src, string? turn, long at) =>
        item is { Length: > 0 } ? "item:" + item : src is { Length: > 0 } ? "src:" + src : $"ts:{turn}:{at}";

    internal sealed record Step(string Conversation, long Index, string? Type, long? Created, long Observed,
        long ActivityAt, long FirstObserved, long FirstSeq, long Seq, string? Source, string? Content)
    {
        internal long At => Created ?? FirstObserved;
    }

    // Yield every revision for day's activity spans. A transcript consumes the final revision of each step.
    internal static IEnumerable<Step> AntigravitySteps(IReadOnlyList<string> paths, long to, bool includeContent, HashSet<string>? family = null)
    {
        var steps = new Dictionary<string, Step>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            using var db = SegmentDb.Open(path);
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("""
                SELECT 1 FROM _segment WHERE
                  (event_time_min IS NULL OR event_time_min < $p0) OR (observed_time_min IS NULL OR observed_time_min < $p0)
                """, to) is null) continue;
            cmd.CommandText = $"""
                SELECT key,conversation,step_index,step_type,created_at,at,op,seq,{(includeContent ? "source,content" : "NULL,NULL")},unknown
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
                var step = new Step(conv, index, type, unknown.Contains("created_at") ? null : created ?? prev?.Created, observed, created ?? observed,
                    prev?.FirstObserved ?? observed, prev?.FirstSeq ?? seq, seq, source, content);
                steps[key] = step;
                if (r.GetString(6) != "carry") yield return step;
            }
        }
    }
}
