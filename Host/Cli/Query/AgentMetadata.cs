using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Cli;

internal sealed class AgentMetadata
{
    internal sealed class Session
    {
        internal string? Parent, Title, Cwd, Branch, ThreadSource;
        internal long CwdAt = long.MaxValue, BranchAt = long.MinValue;
    }

    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);

    internal Session Get(string id)
    {
        if (!sessions.TryGetValue(id, out var session)) sessions.Add(id, session = new());
        return session;
    }

    internal string Root(string id)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = id;
        while (sessions.TryGetValue(current, out var session) && session.Parent is { Length: > 0 } parent)
        {
            if (!visited.Add(current)) return id;
            current = parent;
        }
        return current;
    }

    internal HashSet<string> Family(string root) =>
        sessions.Keys.Where(id => Root(id) == root).Append(root).ToHashSet(StringComparer.Ordinal);

    internal void ObserveBranch(string id, long at, string? branch)
    {
        var session = Get(id);
        if (branch != null && at >= session.BranchAt) (session.Branch, session.BranchAt) = (branch, at);
    }

    // An Agent may change directory mid-session, so only the first one says what the session is about.
    private void ReadClaudeFolders(IEnumerable<string[]> groups)
    {
        foreach (var r in SegmentRows.Read(groups.SelectMany(g => g),
            "SELECT session,cwd,min(created_at) FROM event WHERE cwd IS NOT NULL AND created_at IS NOT NULL GROUP BY session"))
        {
            var session = Get(r.GetString(0));
            var at = r.GetInt64(2);
            if (at < session.CwdAt) (session.Cwd, session.CwdAt) = (r.GetString(1), at);
        }
    }

    internal void Read(string source, IReadOnlyCollection<string[]> groups)
    {
        if (source == "claude") ReadClaudeFolders(groups);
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
                using var db = SegmentRows.Open(path);
                ReplayRetainingHistory(db, spec, live, retained);
            }
            return retained;
        }).ToLookup(p => p.Key, p => p.Value);
        foreach (var group in states)
        {
            var session = Get(group.Key);
            session.Parent = Field("parent_" + kind);
            switch (source)
            {
                case "claude": session.Title = NonEmpty(Field("custom_title")) ?? NonEmpty(Field("ai_title")); break;
                case "codex":
                    session.Title = NonEmpty(Field("name"));
                    session.ThreadSource = Field("source");
                    session.Cwd = Field("cwd");
                    session.Branch = Field("git_branch");
                    break;
                case "antigravity":
                    session.Title = NonEmpty(Field("title"));
                    session.Cwd = Workspace(Field("workspace_uris"));
                    break;
            }

            string? Field(string name) => group.Where(s => s.Provenance.ContainsKey(name))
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
        var cleared = spec.HasCleared ? "cleared" : "NULL";
        var prior = live.Keys.ToHashSet(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT seq,run,at,key,op,unknown,{cleared},{select} FROM {table} ORDER BY seq";
        using var r = cmd.ExecuteReader();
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
            var clearedNames = SegmentDb.Names(r.Text(6));
            var values = new Dictionary<string, object?>();
            for (var i = 0; i < fields.Count; i++)
                if (!r.IsDBNull(i + 7)) values[fields[i].Name] = r.GetValue(i + 7);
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
}
