using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Migrate;

internal sealed partial class V5Database
{
    private sealed class Patch
    {
        internal bool Gone;
        internal Dictionary<string, object?> Fields { get; } = [];
    }

    private void Browser(V5SegmentBuilder w)
    {
        var runs = Index("browser_runs", "run_id");
        var windows = Index("browser_windows", "window_key");
        var tabs = Index("tabs", "tab_key");
        string Window(string key) => SessionKey(windows[key]) + "/w/" + windows[key].Key("window_id");
        string Tab(string key) => SessionKey(tabs[key]) + "/t/" + tabs[key].Key("tab_id");
        static string SessionKey(V5Row r) => r.Key("profile_id") + "/" + r.Key("browser_session");

        var children = new[] { "browser_window_focus_events", "window_presence_events", "window_active_tab_events",
            "tab_presence_events", "tab_window_observations", "tab_url_observations", "tab_title_observations",
            "download_response_observations", "download_path_observations", "download_state_observations",
            "bookmark_presence_events", "bookmark_location_events", "bookmark_title_events", "bookmark_url_events",
            "bookmark_last_used_observations" }.ToDictionary(table => table, Children);
        foreach (var r in Rows("tab_observations"))
        {
            var id = r.Key("observation_id");
            var browser = runs[r.Key("run_id")];
            var session = browser.Key("profile_id") + "/" + r.Key("browser_session");
            var patches = new Dictionary<(string Kind, string Key), Patch>();
            Patch Get(string kind, string key)
            {
                if (!patches.TryGetValue((kind, key), out var patch)) patches[(kind, key)] = patch = new();
                return patch;
            }
            foreach (var c in children["window_presence_events"][id])
                Get("window", Window(c.Key("window_key"))).Gone = c.Id("is_present") == 0;
            foreach (var c in children["window_active_tab_events"][id])
                Get("window", Window(c.Key("window_key"))).Fields["active_tab"] = c.Number("has_tab") switch
                    { 1 => Tab(c.Key("tab_key")), 0 => "", _ => null };
            foreach (var c in children["browser_window_focus_events"][id])
            {
                var fields = Get("browser", session).Fields;
                fields["browser"] = browser.Key("browser");
                fields["profile_id"] = browser.Key("profile_id");
                fields["browser_session"] = r.Key("browser_session");
                fields["focused_window"] = c.Number("has_window") switch { 1 => Window(c.Key("window_key")), 0 => "", _ => null };
            }
            foreach (var c in children["tab_presence_events"][id])
                Get("tab", Tab(c.Key("tab_key"))).Gone = c.Id("is_present") == 0;
            foreach (var c in children["tab_window_observations"][id])
                Get("tab", Tab(c.Key("tab_key"))).Fields["window"] = c.Number("has_window") switch
                    { 1 => Window(c.Key("window_key")), 0 => "", _ => null };
            foreach (var field in new[] { "url", "title" })
                foreach (var c in children[$"tab_{field}_observations"][id])
                    Get("tab", Tab(c.Key("tab_key"))).Fields[field] = c.Optional(field);
            w.Add(r.Run, r.At, r.Order, round =>
            {
                long? obs = null;
                foreach (var ((kind, key), patch) in patches)
                {
                    var values = patch.Fields;
                    if (kind == "window" && !patch.Gone && round.GetState(kind, key) == null)
                    {
                        values["browser_key"] = session;
                        values["window_id"] = long.Parse(key[(key.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                    }
                    var seq = round.WriteState(kind, key, patch.Gone ? "gone" : "set", r.At, r.Text("event_kind"),
                        values, values.Where(p => p.Value == null).Select(p => p.Key), obsSeq: obs);
                    obs ??= seq;
                }
            });
        }

        var downloads = Index("downloads", "download_key");
        var snapshots = new HashSet<(long, long)>();
        foreach (var r in Rows("download_observations"))
        {
            var d = downloads[r.Key("download_key")];
            var id = r.Key("observation_id");
            var key = BrowserKey(d, "download_id");
            var values = d.Fields("url", "started_at=started_at_utc_ms");
            var unknown = new HashSet<string>();
            var cleared = new HashSet<string>();
            foreach (var c in children["download_response_observations"][id])
                ApplyChild(c.Fields("final_url", "total_bytes", "mime_type"), values, unknown);
            foreach (var c in children["download_path_observations"][id])
                ApplyChild(c.Fields("local_path"), values, unknown);
            foreach (var c in children["download_state_observations"][id])
            {
                var st = c.Text("state");
                if (st == null) unknown.Add("state"); else { values["state"] = st; unknown.Remove("state"); }
                var ended = c.Number("ended_at_utc_ms");
                if (ended != null) { values["ended_at"] = ended; unknown.Remove("ended_at"); cleared.Remove("ended_at"); }
                else if (st == "in_progress") { values.Remove("ended_at"); unknown.Remove("ended_at"); cleared.Add("ended_at"); }
                else if (st is "complete" or "interrupted") { values.Remove("ended_at"); cleared.Remove("ended_at"); unknown.Add("ended_at"); }
            }
            w.Add(r.Run, r.At, r.Order, round =>
            {
                // One download snapshot emits one row per download at the same observed_at_utc_ms.
                if (r.Text("kind") == "snapshot" && snapshots.Add((r.Run, r.At)))
                    round.WriteCoverage("downloads", "snapshot", r.At, r.At, "complete");
                Diff(round, "download", key, r, values, unknown, cleared, r.Text("kind") is "erased" or "snapshot_missing", null);
            });
        }

        var bookmarks = Index("bookmarks", "bookmark_key");
        foreach (var r in Rows("bookmark_observations"))
        {
            var id = r.Key("observation_id");
            var patches = new Dictionary<string, Patch>();
            foreach (var (table, field, column) in new[] { ("bookmark_presence_events", "", "present"),
                ("bookmark_location_events","parent","parent_key"), ("bookmark_title_events","title","title"),
                ("bookmark_url_events","url","url"), ("bookmark_last_used_observations","last_used_at","last_used_at_utc_ms") })
            foreach (var c in children[table][id])
            {
                var bk = c.Key("bookmark_key");
                if (!patches.TryGetValue(bk, out var patch)) patches.Add(bk, patch = new());
                if (field == "") patch.Gone = c.Id(column) == 0;
                else if (field == "parent")
                    patch.Fields[field] = c.Optional(column) == null ? "" : BrowserKey(bookmarks[c.Key(column)], "bookmark_id");
                else patch.Fields[field] = c.Optional(column);
            }
            w.Add(r.Run, r.At, r.Order, round =>
            {
                if (r.Text("kind") == "snapshot") round.WriteCoverage("bookmarks", "snapshot", r.At, r.At, "complete");
                long? obs = null;
                foreach (var (bk, patch) in patches)
                {
                    var b = bookmarks[bk];
                    var fields = b.Fields("node_kind", "added_at=added_at_utc_ms");
                    var unknown = new HashSet<string>();
                    ApplyChild(patch.Fields, fields, unknown);
                    var seq = Diff(round, "bookmark", BrowserKey(b, "bookmark_id"), r, fields, unknown, [], patch.Gone, obs);
                    obs ??= seq;
                }
            });
        }
        foreach (var r in Rows("history_page_title_observations"))
        {
            var run = w.RunForTime(r.At);
            w.Add(run, r.At, r.Order, round => round.WriteState("page", BrowserKey(r, "url"), "set", r.At, "replay",
                r.Fields("browser", "profile_id", "url", "title"), r.Text("title") == null ? ["title"] : null));
        }
        foreach (var r in Rows("visits"))
        {
            var visited = r.Id("visited_at_utc_ms");
            var at = Math.Max(w.Start(w.FirstRun), visited);
            var run = w.RunForTime(at);
            w.Add(run, at, 0, round => round.WriteEvent("visit", at, r.Fields("browser", "profile_id", "visit_id",
                "visited_at=visited_at_utc_ms", "url", "transition", "referring_visit_id", "is_local"), eventAtUtcMs: visited));
        }
        foreach (var r in Rows("capture_channel_events"))
        {
            var at = r.Id("started_at_utc_ms");
            w.Add(r.Run, at, r.Order, round => round.WriteCoverage(r.Key("scope"), r.Key("mode"), at,
                r.Number("stopped_at_utc_ms"), r.Key("evidence"), r.Text("detail")));
        }
        foreach (var r in Rows("browser_rejected_deliveries"))
        {
            w.Add(r.Run, r.At, r.Order, round =>
            {
                round.WriteEvent("rejected_delivery", r.At, r.Fields("profile_id", "queue_id", "sequence", "scope", "payload_json", "error"));
                round.WriteCoverage(r.Key("scope"), "delivery", r.At, r.At, "delivery_rejected", r.Text("error"));
            });
        }
    }

    private static string BrowserKey(V5Row r, string id) => $"{r.Key("browser")}/{r.Key("profile_id")}/{r.Key(id)}";

    private static void ApplyChild(Dictionary<string, object?> child, Dictionary<string, object?> values, HashSet<string> unknown)
    {
        foreach (var (field, value) in child)
        {
            if (value == null) { values.Remove(field); unknown.Add(field); }
            else { values[field] = value; unknown.Remove(field); }
        }
    }

    private static long? Diff(SegmentRound round, string kind, string key, V5Row r, Dictionary<string, object?> values,
        HashSet<string> unknown, HashSet<string> cleared, bool gone, long? obs)
    {
        var prior = round.GetState(kind, key);
        if (gone) return prior == null ? null : round.WriteState(kind, key, "gone", r.At, r.Text("kind"), obsSeq: obs);
        var diffValues = values.Where(p => p.Value != null &&
            (prior == null || prior.Unknown.Contains(p.Key) || !Equals(prior.Values.GetValueOrDefault(p.Key), p.Value))).ToDictionary();
        var diffUnknown = unknown.Where(f => prior == null || !prior.Unknown.Contains(f)).ToArray();
        var diffCleared = cleared.Where(f => prior != null && (prior.Values.ContainsKey(f) || prior.Unknown.Contains(f))).ToArray();
        if (prior != null && diffValues.Count == 0 && diffUnknown.Length == 0 && diffCleared.Length == 0) return null;
        return round.WriteState(kind, key, "set", r.At, r.Text("kind"), diffValues,
            diffUnknown.Length > 0 ? diffUnknown : null, diffCleared.Length > 0 ? diffCleared : null, obsSeq: obs);
    }
}
