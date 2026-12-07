using System.Globalization;
using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli.Day;

internal sealed record DaySession(string Source, string Id, string? Title, string? Cwd, string? Branch,
    long Start, long End, long Prompts, int Subagents);

internal sealed class DayAgents
{
    private sealed class Session
    {
        internal string? Parent, Title, Cwd, Branch;
        internal long Start = long.MaxValue, End = long.MinValue, Prompts;
        internal long CwdAt = long.MinValue, BranchAt = long.MinValue;
    }

    private readonly Dictionary<(string Source, string Id), Session> sessions = [];
    private readonly HashSet<(string Session, string Uuid)> claudePrompts = [];
    private readonly HashSet<(string Thread, string Key)> codexPrompts = [];
    private readonly HashSet<(string Conversation, long Step)> inputSteps = [];

    internal void ReadEvents(string source, IReadOnlyList<string> paths, DayRange day)
    {
        if (source == "antigravity")
        {
            ReadAntigravitySteps(paths, day);
            return;
        }
        var sql = source switch
        {
            "claude" => """
                SELECT session,created_at,(row_type='user' AND prompt_source IS NOT NULL),cwd,git_branch,uuid,NULL,NULL
                FROM event WHERE created_at >= $from AND created_at < $to ORDER BY created_at,seq
                """,
            "codex" => """
                SELECT thread,coalesce(completed_at,recorded_at,started_at) AS activity,item_type='UserMessage',NULL,NULL,item_id,src,turn_id
                FROM item WHERE activity >= $from AND activity < $to ORDER BY activity,seq
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        foreach (var r in SegmentRows.Read(paths, sql, day.From, day.To))
        {
            var id = r.GetString(0);
            var at = r.GetInt64(1);
            var prompt = r.Number(2) == 1;
            if (prompt)
            {
                if (source == "claude")
                {
                    if (r.Text(5) is { Length: > 0 } uuid) prompt = claudePrompts.Add((id, uuid));
                }
                else
                {
                    var key = r.Text(5) is { Length: > 0 } itemId ? "item:" + itemId
                        : r.Text(6) is { Length: > 0 } src ? "src:" + src
                        : $"ts:{r.Text(7)}:{at}";
                    prompt = codexPrompts.Add((id, key));
                }
            }
            var session = Get(source, id);
            session.Start = Math.Min(session.Start, at);
            session.End = Math.Max(session.End, at);
            if (prompt) session.Prompts++;
            if (source != "claude") continue;
            if (r.Text(3) is { } cwd && at >= session.CwdAt) (session.Cwd, session.CwdAt) = (cwd, at);
            if (r.Text(4) is { } branch && at >= session.BranchAt) (session.Branch, session.BranchAt) = (branch, at);
        }
    }

    // Reconstruct Antigravity steps across segments so a later sparse revision omitting created_at
    // keeps its original prompt timestamp and never double-counts prompts across days or months.
    private void ReadAntigravitySteps(IReadOnlyList<string> paths, DayRange day)
    {
        var steps = new Dictionary<string, (string Conversation, long Index, string? StepType, long? CreatedAt)>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            using (var db = SegmentDb.Open(path))
            using (var cmd = db.CreateCommand())
            {
                if (cmd.Scalar("""
                    SELECT 1 FROM _segment WHERE
                      (event_time_min IS NULL OR event_time_min < $p0) OR (observed_time_min IS NULL OR observed_time_min < $p0)
                    """, day.To) is null)
                    continue;
            }
            foreach (var r in SegmentRows.Read([path], """
                SELECT key,conversation,step_index,step_type,created_at,at,op FROM step WHERE op != 'gone' ORDER BY seq
                """))
            {
                var key = r.GetString(0);
                var op = r.GetString(6);
                var slash = key.LastIndexOf('/');
                steps.TryGetValue(key, out var prev);
                var conv = r.Text(1) ?? prev.Conversation ?? (slash > 0 ? key[..slash] : key);
                var stepIndex = r.Number(2) ?? (prev.Conversation != null ? prev.Index
                    : slash > 0 && long.TryParse(key.AsSpan(slash + 1), CultureInfo.InvariantCulture, out var parsed) ? parsed : 0);
                var stepType = r.Text(3) ?? prev.StepType;
                var rowCreated = r.Number(4);
                var createdAt = rowCreated ?? prev.CreatedAt;
                var observedAt = r.GetInt64(5);
                steps[key] = (conv, stepIndex, stepType, createdAt);

                if (op == "carry") continue;
                var activityAt = rowCreated ?? observedAt;
                if (activityAt >= day.From && activityAt < day.To)
                {
                    var session = Get("antigravity", conv);
                    session.Start = Math.Min(session.Start, activityAt);
                    session.End = Math.Max(session.End, activityAt);
                }
                var promptAt = createdAt ?? observedAt;
                if (stepType == "USER_INPUT" && promptAt >= day.From && promptAt < day.To && inputSteps.Add((conv, stepIndex)))
                {
                    var session = Get("antigravity", conv);
                    session.Start = Math.Min(session.Start, promptAt);
                    session.End = Math.Max(session.End, promptAt);
                    session.Prompts++;
                }
            }
        }
    }

    internal IEnumerable<DaySession> Fold()
    {
        var roots = new Dictionary<(string Source, string Id), (long Start, long End, int Children)>();
        foreach (var (key, session) in sessions)
        {
            if (session.Start == long.MaxValue) continue;
            var root = (key.Source, Id: Root(key));
            var child = root != key ? 1 : 0;
            roots[root] = roots.TryGetValue(root, out var span)
                ? (Math.Min(span.Start, session.Start), Math.Max(span.End, session.End), span.Children + child)
                : (session.Start, session.End, child);
        }

        foreach (var (key, span) in roots)
        {
            var session = sessions.GetValueOrDefault(key);
            yield return new(key.Source, key.Id, session?.Title, session?.Cwd, session?.Branch,
                span.Start, span.End, session?.Prompts ?? 0, span.Children);
        }

        string Root((string Source, string Id) key)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var id = key.Id;
            while (sessions.TryGetValue((key.Source, id), out var session) && session.Parent is { Length: > 0 } parent)
            {
                if (!visited.Add(id)) return key.Id;
                id = parent;
            }
            return id;
        }
    }

    internal void ReadMetadata(string source, IEnumerable<string[]> groups)
    {
        if (!sessions.Keys.Any(k => k.Source == source)) return;
        var (schema, kind) = source switch
        {
            "claude" => (ClaudeSchema.Schema, "session"),
            "codex" => (CodexSchema.Schema, "thread"),
            _ => (AntigravitySchema.Schema, "conversation")
        };
        var spec = schema.Kinds.Single(k => k.Name == kind);
        var states = groups.SelectMany(paths =>
        {
            var live = new Dictionary<string, SegmentState>(StringComparer.Ordinal);
            var retained = new Dictionary<string, SegmentState>(StringComparer.Ordinal);
            long? prevSegNo = null;
            foreach (var path in paths)
            {
                var segNo = SegmentFileName.Parse(Path.GetFileName(path))?.SegmentNo;
                if (prevSegNo != null && segNo != null && segNo != prevSegNo + 1) live.Clear();
                prevSegNo = segNo;
                using var db = SegmentDb.Open(path);
                ReplayRetainingHistory(db, spec, live, retained);
            }
            return retained;
        }).ToLookup(p => p.Key, p => p.Value);
        var pending = new Queue<string>(sessions.Keys.Where(k => k.Source == source).Select(k => k.Id));
        var visited = new HashSet<string>();
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            var session = Get(source, id);
            session.Parent = Field("parent_" + kind);
            if (session.Parent is { Length: > 0 } parent) pending.Enqueue(parent);
            switch (source)
            {
                case "claude": session.Title = NonEmpty(Field("custom_title")) ?? NonEmpty(Field("ai_title")); break;
                case "codex":
                    session.Title = NonEmpty(Field("name"));
                    session.Cwd = Field("cwd");
                    session.Branch = Field("git_branch");
                    break;
                case "antigravity":
                    session.Title = NonEmpty(Field("title"));
                    session.Cwd = Workspace(Field("workspace_uris"));
                    break;
            }

            string? Field(string name) => states[id].Where(s => s.Provenance.ContainsKey(name))
                .MaxBy(s => (s.Provenance[name].At, s.Provenance[name].Seq))?.Values.GetValueOrDefault(name) as string;
        }
    }

    // Retain the last known metadata even after op='gone' (e.g. a deleted Antigravity conversation summary),
    // so historical days still resolve parent lineage, title and workspace.
    private static void ReplayRetainingHistory(Microsoft.Data.Sqlite.SqliteConnection db, KindSpec spec,
        Dictionary<string, SegmentState> live, Dictionary<string, SegmentState> retained)
    {
        var table = SegmentDb.Identifier(spec.Name);
        var fields = spec.Fields;
        var select = string.Join(',', fields.Select(f => SegmentDb.Identifier(f.Name)));
        var cleared = spec.HasCleared ? ",cleared" : "";
        var prior = live.Keys.ToHashSet(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT seq,run,at,key,op,unknown{cleared}{(fields.Count > 0 ? "," + select : "")} FROM {table} ORDER BY seq";
        using var r = cmd.ExecuteReader();
        var offset = spec.HasCleared ? 7 : 6;
        while (r.Read())
        {
            var seq = r.GetInt64(0);
            var run = r.GetInt64(1);
            var at = r.GetInt64(2);
            var key = r.GetString(3);
            var op = r.GetString(4);
            if (op == "carry" && prior.Contains(key)) continue;
            if (op == "gone")
            {
                live.Remove(key);
                continue;
            }
            var unknown = SegmentDb.Names(r.Text(5));
            var clearedNames = spec.HasCleared ? SegmentDb.Names(r.Text(6)) : [];
            var values = new Dictionary<string, object?>();
            for (var i = 0; i < fields.Count; i++)
                if (!r.IsDBNull(offset + i)) values[fields[i].Name] = r.GetValue(offset + i);
            var next = StatePatch.Apply(live.GetValueOrDefault(key), run, at, seq, values, unknown, clearedNames);
            live[key] = next;
            retained[key] = next;
        }
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Workspace(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var array = doc.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0 || array[0].ValueKind != JsonValueKind.String) return null;
            var first = array[0].GetString();
            return Uri.TryCreate(first, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : first;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Session Get(string source, string id)
    {
        if (!sessions.TryGetValue((source, id), out var session))
            sessions.Add((source, id), session = new());
        return session;
    }
}
