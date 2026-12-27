using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

internal sealed record SiteRow(string? Device, FactStamp Stamp, string Key, Dictionary<string, object?> Fields,
    long Run, bool Baseline = false, bool Confirmation = false)
{
    internal long At => Stamp.At;
    internal long Started => Number("started_at") ?? Number("read_at") ?? At;
    internal long ReadAt => Number("read_at") ?? At;
    internal string? Text(string name) => Fields.GetValueOrDefault(name) as string;
    internal long? Number(string name) => Fields.GetValueOrDefault(name) as long?;
}

internal sealed class SiteFacts(string source, IEnumerable<FactDevice> devices, QueryRange range, Func<string, bool>? wants = null)
{
    private readonly StreamSchema schema = DeclaredSchemas.For("facts", source)!;
    internal QueryRange Range => range;
    internal bool Wants(string kind) => wants?.Invoke(kind) != false;

    internal static IEnumerable<Event<T>> Read<T>(Store store, QueryRange range, string source,
        Func<SiteFacts, IEnumerable<Event<T>>> read)
    {
        if (range.From >= range.To) yield break;
        var devices = FactDevice.Read(store, [source]).ToArray();
        if (devices.Length == 0) yield break;
        foreach (var item in read(new(source, devices, range))) yield return item;
    }

    internal HashSet<string> Accounts()
    {
        var sql = string.Join(" UNION ", schema.Kinds.Where(k => k.Fields.Any(f => f.Name == "account"))
            .Select(k => $"SELECT account FROM {k.Name} WHERE account IS NOT NULL"));
        return SegmentRows.Read(devices.SelectMany(d => d.Sources[source]).SelectMany(s => s.Paths), sql)
            .Select(r => r.GetString(0)).ToHashSet();
    }

    internal IEnumerable<SiteRow> Rows(string table, params string[] fields) => ReadRows(table, fields, points: false);

    // A confirmation concerns exactly one field. Never move another field from the same sparse row to that time.
    internal IEnumerable<SiteRow> Points(string table, params string[] fields) => ReadRows(table, fields, points: true);

    private IEnumerable<SiteRow> ReadRows(string table, string[] fields, bool points)
    {
        var kind = schema.Kinds.Single(k => k.Name == table);
        var state = kind.Shape == KindShape.State;
        var columns = state ? "key,unknown," + (kind.HasCleared ? "cleared" : "NULL") + ",op" : "NULL,NULL,NULL,NULL";
        if (points)
            fields = [.. fields, .. kind.Fields.Where(f => f.Name is "started_at" or "read_at").Select(f => f.Name)];
        var confirmation = points
            ? "c.field,c.requested_at,c.observed_at,c.confirmed_run,c.inherited"
            : "NULL,NULL,NULL,NULL,NULL";
        var sql = $"SELECT seq,at,run,{columns},{confirmation},{string.Join(',', fields)} FROM {table}" +
            (points ? " LEFT JOIN _confirmed c ON c.value_seq=seq WHERE op IN ('set','carry')" : state ? " WHERE op='set'" : "") +
            " ORDER BY seq";
        foreach (var (device, stream) in devices.SelectMany(d => d.Sources[source].Select(s => (d, s))).OrderBy(x => x.s.Id, StringComparer.Ordinal))
        {
            int? previous = null;
            foreach (var path in stream.Paths)
            {
                var number = SegmentFileName.Parse(Path.GetFileName(path))!.Value.SegmentNo;
                var contiguous = previous + 1 == number;
                previous = number;
                SiteRow? row = null;
                foreach (var r in SegmentRows.Read([path], sql))
                {
                    var seq = r.GetInt64(0);
                    if (row?.Stamp.Ref.Seq != seq)
                    {
                        var stamp = new FactStamp(r.GetInt64(1), new(source, stream.Id, seq));
                        var patch = new Dictionary<string, object?>();
                        for (var i = 0; i < fields.Length; i++)
                            if (!r.IsDBNull(i + 12)) patch[fields[i]] = r.GetValue(i + 12);
                        foreach (var name in SegmentDb.Names(r.Text(4)).Concat(SegmentDb.Names(r.Text(5))))
                            if (fields.Contains(name)) patch[name] = null;
                        row = new(table == "action" ? device.Key : null, stamp, r.Text(3) ?? "", patch, r.GetInt64(2), r.Text(6) == "carry");
                        if (!row.Baseline || !contiguous) yield return row;
                    }
                    if (r.Text(7) is not string field || !row.Fields.TryGetValue(field, out var value)) continue;
                    var time = (Started: r.Number(8), Observed: r.GetInt64(9));
                    // Delivery may lag rollover. Only the stored flag tells whether the confirmation
                    // came from the previous segment or was accepted in this one.
                    var inherited = r.GetInt64(11) == 1;
                    if (inherited && contiguous) continue;
                    yield return new(null, new(time.Observed, row.Stamp.Ref), row.Key,
                        new() { [field] = value, ["started_at"] = time.Started }, r.GetInt64(10),
                        Baseline: inherited, Confirmation: true);
                }
            }
        }
    }

    // Keep the first observation as the address even when another device fills in the details.
    internal Dictionary<string, SiteRow> Details(string table, params string[] fields)
    {
        var items = new Dictionary<string, SiteRow>();
        var rows = schema.Kinds.Single(k => k.Name == table).Carry ? Points(table, fields) : Rows(table, fields);
        foreach (var row in rows.OrderBy(r => r.Started).ThenBy(r => r.At))
        {
            if (items.TryAdd(row.Key, row)) continue;
            var item = items[row.Key];
            if (row.Stamp.Ref.Stream != item.Stamp.Ref.Stream)
                items[row.Key] = item with { Stamp = item.Stamp.WithObservations([row.Stamp]) };
            var truncated = row.Number("text_complete") == 0 && item.Number("text_complete") == 1;
            foreach (var (name, value) in row.Fields)
                if (!truncated || name is not ("text" or "text_complete")) item.Fields[name] = value;
        }
        return items;
    }

    internal sealed record Reaction(SiteRow Row, string Account, string Kind, string Id, long? After);
    internal sealed record Signal(SiteRow Row, string Account, string Kind, string Id, bool Present,
        bool Action = false, long? After = null, bool ConfirmationOnly = false);

    private IEnumerable<Signal> Signals(IEnumerable<SiteRow> actions, IEnumerable<SiteRow> engagements)
    {
        var signals = new List<Signal>();
        foreach (var row in actions)
        {
            var action = row.Text("action")!;
            if (action is not ("like" or "unlike" or "bookmark" or "unbookmark")) continue;
            signals.Add(new(row, row.Text("account")!, action.Contains("bookmark") ? "bookmark" : "like",
                row.Text(source == "x" ? "post_id" : "media_key")!, !action.StartsWith("un", StringComparison.Ordinal), Action: true));
        }
        foreach (var row in engagements)
        {
            var key = row.Key.Split('/');
            if (row.Number("liked") is long like) signals.Add(new(row, key[0], "like", key[1], like == 1));
            if (row.Number("bookmarked") is long mark) signals.Add(new(row, key[0], "bookmark", key[1], mark == 1));
        }
        // A cancellation can date a reappearance even on an unconnected list page.
        var canceled = signals.Where(s => !s.Present).Select(s => (s.Account, s.Kind, s.Id)).ToHashSet();
        signals.AddRange(Lists(canceled));
        return signals;
    }

    private sealed class ReactionSpan(long? canceled)
    {
        internal Signal? First { get; private set; }
        internal Signal? Action { get; private set; }
        internal Signal? Selected => Action ?? First;
        private List<long>? listBounds;
        internal List<FactStamp> Observations { get; } = [];

        internal void Observe(Signal signal)
        {
            if (signal.ConfirmationOnly && canceled == null && First == null) return;
            Observations.Add(signal.Row.Stamp);
            if (signal.Action) Action ??= signal;
            else if (First == null || signal.Row.At < First.Row.At) First = signal;
            if (signal.After is long bound) (listBounds ??= []).Add(bound);
        }

        // A later request can finish earlier. Validate all bounds against the final observation.
        internal long? LowerBound(long at)
        {
            long? after = canceled <= at ? canceled : null;
            if (listBounds != null)
                foreach (var bound in listBounds)
                    if (bound <= at && (after == null || bound > after)) after = bound;
            return after;
        }
    }

    internal IEnumerable<Reaction> Reactions(IEnumerable<SiteRow> actions, IEnumerable<SiteRow> engagements) =>
        Reactions(Signals(actions, engagements));

    internal static IEnumerable<Signal> Ordered(IEnumerable<Signal> signals) =>
        signals.OrderBy(s => s.Row.Started).ThenBy(s => s.Row.At)
            .ThenBy(s => s.Row.Stamp.Ref.Stream, StringComparer.Ordinal).ThenBy(s => s.Row.Stamp.Ref.Seq);

    internal IEnumerable<Reaction> Reactions(IEnumerable<Signal> signals)
    {
        // Request order determines the active period. Clip only after choosing its first observation.
        var spans = new Dictionary<(string Account, string Kind, string Id), ReactionSpan>();
        foreach (var signal in Ordered(signals))
        {
            var key = (signal.Account, signal.Kind, signal.Id);
            spans.TryGetValue(key, out var span);
            var newAction = signal.Action && span?.Selected is { } prior && signal.Row.At != prior.Row.At;
            if (span == null || !signal.Present || newAction)
            {
                if (span != null && Finish(span) is { } completed) yield return completed;
                spans[key] = span = new(signal.Present ? null : signal.Row.Started);
            }
            if (signal.Present) span.Observe(signal);
        }
        foreach (var span in spans.Values)
            if (Finish(span) is { } completed) yield return completed;

        Reaction? Finish(ReactionSpan span)
        {
            if (span.Selected is not { } selected || !Range.Contains(selected.Row.At) || !Wants(selected.Kind)) return null;
            var after = selected.Action ? null : span.LowerBound(selected.Row.At);
            if (selected.Row.Baseline || !selected.Action && after == null) return null;
            var row = selected.Row with { Stamp = selected.Row.Stamp.WithObservations(span.Observations) };
            return new(row, selected.Account, selected.Kind, selected.Id, after);
        }
    }

    private sealed record Refresh(SiteRow First, List<Signal> Prefix)
    {
        internal bool Connected { get; set; }
    }

    // Lists run newest first, so whatever stands above an entry that an earlier refresh reached was added after that refresh began.
    private IEnumerable<Signal> Lists(HashSet<(string Account, string Kind, string Id)> canceled)
    {
        var column = source == "x" ? "post_ids" : "keys_json";
        string[] fields = ["account", "list", "first_page", "sync_id", column];
        var pages = Rows("list_read", [.. fields, "started_at"])
            .Where(r => r.Text("list") is "likes" or "bookmarks")
            .OrderBy(r => r.Started);
        foreach (var group in pages.GroupBy(r => (Account: r.Text("account")!, List: r.Text("list")!)))
        {
            var kind = group.Key.List == "likes" ? "like" : "bookmark";
            var reached = new Dictionary<string, List<(SiteRow First, SiteRow Page)>>();
            var emittedPrefix = new HashSet<string>();
            // Devices refresh on their own, and a person may scroll the list meanwhile.
            var refreshes = new Dictionary<(string Stream, long Run, string? Sync), Refresh>();
            foreach (var page in group)
            {
                var reader = (page.Stamp.Ref.Stream, page.Run, page.Text("sync_id"));
                if (page.Number("first_page") == 1) refreshes[reader] = new(page, []);
                refreshes.TryGetValue(reader, out var refresh);
                using var ids = JsonDocument.Parse(page.Text(column)!);
                foreach (var item in ids.RootElement.EnumerateArray())
                {
                    var id = item.GetString()!;
                    if (canceled.Contains((group.Key.Account, kind, id)))
                        yield return new(page, group.Key.Account, kind, id, true, ConfirmationOnly: true);
                    if (refresh == null) continue;
                    if (!reached.TryGetValue(id, out var visits)) reached[id] = visits = [];
                    visits.Add((refresh.First, page));
                    if (refresh.Connected) continue;
                    var earlier = visits.Select(v => v.First).Where(r => r.Started < refresh.First.Started).MaxBy(r => r.Started);
                    if (earlier == null)
                    {
                        refresh.Prefix.Add(new(page, group.Key.Account, kind, id, true));
                        continue;
                    }
                    refresh.Connected = true;
                    foreach (var signal in refresh.Prefix)
                    {
                        emittedPrefix.Add(signal.Id);
                        yield return signal with { After = earlier.Number("started_at") };
                    }
                }
            }
            // Another device can have seen a prefix item before the next page finds the anchor.
            // Replay actual pages, including the ones reached before the prefix was known.
            foreach (var id in emittedPrefix)
            {
                if (canceled.Contains((group.Key.Account, kind, id))) continue;
                foreach (var (_, page) in reached[id])
                    yield return new(page, group.Key.Account, kind, id, true, ConfirmationOnly: true);
            }
        }
    }
}
