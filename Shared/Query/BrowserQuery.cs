using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Query;

public static partial class BrowserQuery
{
    public sealed record Visit(string Device, string Browser, string Profile, string? Url, string? Title, string? Transition, long? TitleObservedAt);
    public sealed record Download(string Device, string? Url, string? Path, string? State)
    {
        private string? Name => Path?[(Path.LastIndexOfAny(['/', '\\']) + 1)..];
        public string Summary => EventText.Summary(Name is { Length: > 0 } name ? name : Url ?? "");
    }
    public sealed record Bookmark(string Device, string Item, string Kind, string Browser, string? Profile, string? Url, string? Title)
    {
        public string Summary => EventText.Summary(Title is { Length: > 0 } ? Title : Url ?? "");
    }

    // Site syncs also leave entries in the local history. Match them on the same device and profile.
    public static IEnumerable<Event<Visit>> Visits(Store store, QueryRange range, bool titles = true) =>
        Devices(store, range).SelectMany(d =>
            Visits(d, range, d.Sources["browser"], titles));

    public static IEnumerable<Event<Download>> Downloads(Store store, QueryRange range) =>
        Devices(store, range).SelectMany(d => Downloads(d.Key, range, d.Sources["browser"]));

    public static IEnumerable<Event<Bookmark>> Bookmarks(Store store, QueryRange range) =>
        Devices(store, range).SelectMany(d => Bookmarks(d.Key, range, d.Sources["browser"]));

    private static IEnumerable<FactDevice> Devices(Store store, QueryRange range) =>
        range.From >= range.To ? [] : FactDevice.Read(store, ["browser"]);

    private static IEnumerable<FactStream> Ordered(IEnumerable<FactStream> streams) =>
        streams.OrderBy(s => s.Id, StringComparer.Ordinal);

    // A reconnect writes only snapshot differences. An unchanged field becomes visible in the
    // new run at its first complete snapshot, with the original observation as its address.
    internal static IEnumerable<(string Field, FoldedSpan<object> Span)> SnapshotBaselines(
        IReadOnlyList<string> paths, string table, QueryRange range, string? key, object unknown)
    {
        var scope = table switch { "bookmark" => "bookmarks", "download" => "downloads", _ => null };
        if (scope == null) yield break;
        foreach (var group in SegmentFolder.ContiguousGroups(paths))
        {
            var runs = SegmentFolder.LoadStreamContext(group.Paths, long.MinValue, range.To).Runs;
            var snapshots = SegmentRows.Read(group.Paths, $"""
                SELECT c.seq, c.run, c.start_at, json_extract(config_json,'$.browser'), json_extract(config_json,'$.profileId')
                FROM _coverage c JOIN _runs USING(run)
                WHERE c.scope='{scope}' AND c.mode='snapshot' AND c.evidence='complete' AND json_valid(config_json)
                ORDER BY c.seq
                """).Where(r => r.Text(3) != null && r.Text(4) != null)
                .Select(r => (Seq: r.GetInt64(0), Run: r.GetInt64(1), At: r.GetInt64(2), Prefix: (r.GetString(3), r.GetString(4))))
                .DistinctBy(s => s.Run).Where(s => s.At < range.To && runs[s.Run].End > range.From)
                .ToLookup(s => s.Prefix);
            if (snapshots.Count == 0) continue;
            foreach (var item in SampleRow.Read(group.Paths, table, keys: key == null ? null : [key]).GroupBy(row => row.Key))
            {
                if (item.Key.Split('/', 3) is not [var product, var profile, _] || !snapshots.Contains((product, profile))) continue;
                foreach (var field in item.SelectMany(row => row.Fields.Keys).Distinct())
                {
                    var changes = item.Where(row => row.Op == "gone" || row.Fields.ContainsKey(field)).ToArray();
                    var i = 0;
                    foreach (var snapshot in snapshots[(product, profile)])
                    {
                        while (i < changes.Length && changes[i].Seq < snapshot.Seq) i++;
                        if (i == 0 || changes[i - 1].Op == "gone" || changes[i - 1].Run == snapshot.Run) continue;
                        var row = changes[i - 1];
                        var run = runs[snapshot.Run];
                        var at = Math.Max(group.EffectiveAt(snapshot.At), run.Start);
                        var start = Math.Max(at, range.From);
                        var end = Math.Min(run.End!.Value, range.To);
                        if (i < changes.Length && changes[i].Run == snapshot.Run) end = Math.Min(end, changes[i].At);
                        if (start >= end) continue;
                        yield return (field, new(snapshot.Run, item.Key, start, end, row.Fields[field] ?? unknown,
                            row.Cleared.Contains(field), row.Seq, at, row.At));
                    }
                }
            }
        }
    }

    private readonly record struct Page(string? Browser, string? Profile, string? Url);
    private readonly record struct TitleChange(long At, long Seq, string? Title, long Through = long.MaxValue) : IComparable<TitleChange>
    {
        public int CompareTo(TitleChange other) => (At, Seq).CompareTo((other.At, other.Seq));
    }

    private static Dictionary<Page, List<TitleChange>> ReadTitles(FactStream[] groups)
    {
        var history = new Dictionary<Page, List<TitleChange>>();
        foreach (var stream in groups)
        foreach (var (paths, _) in stream.ContiguousGroups())
        {
            // A gap ends this stream's evidence, without clearing titles observed by another stream.
            var through = long.MaxValue;
            if (paths[^1] != stream.Paths[^1])
            {
                using var db = SegmentRows.Open(paths[^1]);
                using var cmd = db.CreateCommand();
                through = (long)cmd.Scalar("""
                    SELECT coalesce(observed_time_max, (SELECT max(at) FROM visit), created_at) FROM _segment
                    """)!;
            }
            var pages = new Dictionary<string, Page>();
            foreach (var r in SegmentRows.Read(paths, "SELECT key,browser,profile_id,url,title,unknown,op,at,seq FROM page ORDER BY seq"))
            {
                var key = r.GetString(0);
                var op = r.GetString(6);
                if (op == "carry" && pages.ContainsKey(key)) continue;
                // Page identity is also in the key when the first row after a gap only patches the title.
                if (!pages.TryGetValue(key, out var prev) && r.IsDBNull(3) && key.Split('/', 3) is [var browser, var profile, var url])
                    prev = new(browser, profile, url);
                var unknown = SegmentDb.Names(r.Text(5));
                var page = new Page(unknown.Contains("browser") ? null : r.Text(1) ?? prev.Browser,
                    unknown.Contains("profile_id") ? null : r.Text(2) ?? prev.Profile,
                    unknown.Contains("url") ? null : r.Text(3) ?? prev.Url);
                if (op == "gone") pages.Remove(key);
                else pages[key] = page;
                if (op != "gone" && r.IsDBNull(4) && !unknown.Contains("title")) continue;
                if (!history.TryGetValue(page, out var changes)) history.Add(page, changes = []);
                changes.Add(new(r.GetInt64(7), r.GetInt64(8), op == "gone" ? null : r.Text(4), through));
            }
        }
        foreach (var changes in history.Values)
            if (changes.Count > 1) changes.Sort();
        return history;
    }

    private static Dictionary<Page, List<(long Start, long End)>> ReadSyncVisits(FactDevice device, QueryRange range)
    {
        var intervals = new Dictionary<Page, List<(long Start, long End)>>();
        // History has no tab ID. Match the profile and the time Chrome visited each URL.
        foreach (var stream in device.Sources["browser"])
        foreach (var r in SegmentRows.Read(stream.Paths, """
            SELECT json_extract(config_json,'$.browser'),s.profile_id,url.value,s.started_at,s.ended_at
            FROM site_sync s JOIN _runs USING(run) CROSS JOIN json_each(s.urls_json) url
            WHERE s.started_at < $to AND s.ended_at >= $from AND url.value IS NOT NULL
            """, range.From, range.To))
        {
            var page = new Page(r.Text(0), r.Text(1), r.GetString(2));
            if (!intervals.TryGetValue(page, out var list)) intervals.Add(page, list = []);
            list.Add((r.GetInt64(3), r.GetInt64(4)));
        }
        return intervals;
    }

    internal static IEnumerable<Event<Visit>> Visits(FactDevice device, QueryRange range, IEnumerable<FactStream> streams,
        bool includeTitles = true)
    {
        var groups = Ordered(streams).ToArray();
        var syncVisits = ReadSyncVisits(device, range);
        var titles = includeTitles ? ReadTitles(groups) : null;
        (string? Title, long? ObservedAt) TitleAt(Page page, long observed)
        {
            if (titles == null || !titles.TryGetValue(page, out var changes)) return default;
            // The visit and its page can be written in either order within a single observation.
            var index = changes.BinarySearch(new(observed, long.MaxValue, null));
            var next = index < 0 ? ~index : index + 1;
            var current = next - 1;
            while (current >= 0 && changes[current].Through < observed) current--;
            var title = current < 0 ? null : changes[current].Title;
            if (string.IsNullOrEmpty(title))
                for (var i = next; i < changes.Count; i++)
                    if (changes[i].Title is { Length: > 0 } later) return (later, changes[i].At);
            return (title, null);
        }

        // Reinstalling the extension gives the same browser history a new profile ID. The browser numbers visits per profile,
        // so an equal number, URL and time is one record read twice. Two profiles only share a number by chance.
        var visits = new Dictionary<(string Browser, string Id, string? Url, long At), Event<Visit>>();
        var synced = new HashSet<(string Browser, string Id, string? Url, long At)>();
        // Streams are ordered by ID, so equal observation times retain the smaller ID.
        foreach (var stream in groups)
        {
            foreach (var r in SegmentRows.Read(stream.Paths, """
                SELECT browser,profile_id,visit_id,url,visited_at,transition,at,seq FROM visit
                WHERE is_local=1 AND visited_at >= $from AND visited_at < $to ORDER BY seq
                """, range.From, range.To))
            {
                var browser = r.GetString(0);
                var profile = r.GetString(1);
                var url = r.Text(3);
                var page = new Page(browser, profile, url);
                var visited = r.GetInt64(4);
                var id = r.Text(2) ?? "";
                var key = (browser, id, url, visited);
                if (syncVisits.TryGetValue(page, out var syncs) && syncs.Any(s => s.Start <= visited && visited <= s.End))
                {
                    if (id.Length > 0) synced.Add(key);
                    continue;
                }
                var observed = r.GetInt64(6);
                var (title, titleAt) = TitleAt(page, observed);
                var visit = new Event<Visit>(visited, new(device.Key, browser, profile, url, title, r.Text(5), titleAt),
                    new(observed, new("browser", stream.Id, r.GetInt64(7))));
                if (id.Length == 0) yield return visit;
                else if (!visits.TryGetValue(key, out var existing) || observed < existing.Stamp!.At)
                    visits[key] = visit;
            }
        }
        foreach (var (key, visit) in visits)
            if (!synced.Contains(key)) yield return visit;
    }

    // The same bookmark or download read under two profile IDs keeps its own ID. IDs count up within a profile,
    // so only together with the time do they name one record.
    private static string WithoutProfile(string key) => key.Split('/', 3) is [var browser, _, var id] ? $"{browser}/{id}" : key;

    private sealed record BookmarkNode(string? Kind, string? Url, string? Title);

    internal static IEnumerable<Event<Bookmark>> Bookmarks(string deviceKey, QueryRange range, IEnumerable<FactStream> streams)
    {
        var entries = new Dictionary<(string Item, string Kind, long Time), (string Key, BookmarkNode Node, FactStamp Stamp)>();
        foreach (var stream in Ordered(streams))
        {
            var seen = new HashSet<(string Item, string Kind, long Time)>();
            foreach (var (paths, _) in stream.ContiguousGroups())
            {
                var nodes = new Dictionary<string, BookmarkNode>(StringComparer.Ordinal);
                foreach (var r in SegmentRows.Read(paths, """
                    SELECT key,node_kind,added_at,last_used_at,op,url,title,unknown,at,seq FROM bookmark ORDER BY seq
                    """))
                {
                    var key = r.GetString(0);
                    var op = r.GetString(4);
                    if (op == "gone") { nodes.Remove(key); continue; }
                    var prev = nodes.GetValueOrDefault(key);
                    var unknown = SegmentDb.Names(r.Text(7));
                    var node = nodes[key] = new(
                        unknown.Contains("node_kind") ? null : r.Text(1) ?? prev?.Kind,
                        unknown.Contains("url") ? null : r.Text(5) ?? prev?.Url,
                        unknown.Contains("title") ? null : r.Text(6) ?? prev?.Title);
                    if (op == "carry" || node.Kind != "bookmark") continue;
                    Keep("bookmark_added", r.Number(2));
                    Keep("bookmark_used", r.Number(3));

                    void Keep(string kind, long? time)
                    {
                        if (time is not long at || !range.Contains(at)) return;
                        var id = (WithoutProfile(key), kind, at);
                        var observed = r.GetInt64(8);
                        // Keep the first seq within a stream, then the earliest observation across streams.
                        if (!seen.Add(id) || entries.TryGetValue(id, out var prior) && prior.Stamp.At <= observed) return;
                        entries[id] = (key, node, new(observed, new("browser", stream.Id, r.GetInt64(9))));
                    }
                }
            }
        }
        foreach (var ((item, kind, at), (key, node, stamp)) in entries)
        {
            var parts = key.Split('/', 3);
            yield return new(at, new(deviceKey, item, kind, parts[0], parts.ElementAtOrDefault(1), node.Url, node.Title), stamp);
        }
    }

    internal static IEnumerable<Event<Download>> Downloads(string device, QueryRange range, IEnumerable<FactStream> streams)
    {
        var downloads = new Dictionary<(string Key, long Start), DownloadState>();
        foreach (var stream in Ordered(streams))
        foreach (var (paths, _) in stream.ContiguousGroups())
            ReadDownloads(stream.Id, paths, range, downloads);
        foreach (var ((_, start), d) in downloads)
            yield return new(start, new(device, d.Final ?? d.Url, d.Path, d.State), d.First);
    }

    private sealed record DownloadState(long? Start, string? Url, string? Final, string? Path, string? State, FactStamp First);

    private static void ReadDownloads(string stream, string[] paths, QueryRange range, Dictionary<(string Key, long Start), DownloadState> downloads)
    {
        var active = new Dictionary<string, DownloadState>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var prior = active.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var r in SegmentRows.Read([path], "SELECT key,started_at,url,final_url,local_path,state,unknown,op,at,seq FROM download ORDER BY seq"))
            {
                var key = r.GetString(0);
                var op = r.GetString(7);
                if (op == "carry" && prior.Contains(key)) continue;
                if (op == "gone")
                {
                    if (active.Remove(key, out var ended)) Keep(key, ended);
                    continue;
                }
                var prev = active.GetValueOrDefault(key);
                // Chrome reuses download IDs. A new start without an observed gone is a different download.
                if (prev?.Start is long previous && r.Number(1) is long started && started != previous)
                {
                    Keep(key, prev);
                    prev = null;
                }
                var unknown = SegmentDb.Names(r.Text(6));
                active[key] = new(
                    unknown.Contains("started_at") ? null : r.Number(1) ?? prev?.Start,
                    unknown.Contains("url") ? null : r.Text(2) ?? prev?.Url,
                    unknown.Contains("final_url") ? null : r.Text(3) ?? prev?.Final,
                    unknown.Contains("local_path") ? null : r.Text(4) ?? prev?.Path,
                    unknown.Contains("state") ? null : r.Text(5) ?? prev?.State,
                    prev?.First ?? new(r.GetInt64(8), new("browser", stream, r.GetInt64(9))));
            }
        }
        foreach (var (key, d) in active) Keep(key, d);

        void Keep(string key, DownloadState d)
        {
            if (d.Start is not long start || !range.Contains(start)) return;
            var identity = (WithoutProfile(key), start);
            if (!downloads.TryGetValue(identity, out var existing) || d.First.At < existing.First.At)
                downloads[identity] = d;
        }
    }
}
