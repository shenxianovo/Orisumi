using System.Text.Json;
using System.Text.Json.Nodes;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Query.Day;

namespace Orisumi.Query;

internal sealed record SiteRow(DeviceDays Device, FactStamp Stamp, string Key, Dictionary<string, object?> Fields)
{
    internal long At => Stamp.At;
    internal string? Text(string name) => Fields.GetValueOrDefault(name) as string;
    internal long? Number(string name) => Fields.GetValueOrDefault(name) as long?;

    internal void Add(string kind, long at, string summary, JsonObject data)
    {
        if (!Device.Range.Contains(at)) return;
        var source = Stamp.Ref.Source;
        if (Device.Events is { } sink)
        {
            if (sink.Wants(kind)) sink.Add(source, kind, at, summary, Stamp, data);
            return;
        }
        var rows = Device.At(at).Rows;
        if (!rows.TryGetValue(source, out var counts)) rows[source] = counts = [];
        counts[kind] = counts.GetValueOrDefault(kind) + 1;
    }
}

internal sealed class SiteFacts(string source, DeviceDays[] devices)
{
    private readonly StreamSchema schema = DeclaredSchemas.For("facts", source)!;
    internal QueryRange Range => devices[0].Range;
    internal bool Wants(string kind) => devices[0].Events?.Wants(kind) != false;

    internal HashSet<string> Accounts()
    {
        var sql = string.Join(" UNION ", schema.Kinds.Where(k => k.Fields.Any(f => f.Name == "account"))
            .Select(k => $"SELECT account FROM {k.Name} WHERE account IS NOT NULL"));
        return SegmentRows.Read(devices.SelectMany(d => d.Facts.Sources[source]).SelectMany(s => s.Paths), sql)
            .Select(r => r.GetString(0)).ToHashSet();
    }

    internal IEnumerable<SiteRow> Rows(string table, params string[] fields)
    {
        var kind = schema.Kinds.Single(k => k.Name == table);
        var state = kind.Shape == KindShape.State;
        var columns = state ? "key,unknown," + (kind.HasCleared ? "cleared" : "NULL") : "NULL,NULL,NULL";
        var sql = $"SELECT seq,at,{columns},{string.Join(',', fields)} FROM {table}" +
            (state ? " WHERE op='set'" : "") + " ORDER BY seq";
        foreach (var device in devices)
        foreach (var stream in device.Facts.Sources[source])
        foreach (var r in SegmentRows.Read(stream.Paths, sql))
        {
            var stamp = new FactStamp(r.GetInt64(1), new(source, stream.Id, r.GetInt64(0)));
            var patch = new Dictionary<string, object?>();
            for (var i = 0; i < fields.Length; i++)
                if (!r.IsDBNull(i + 5)) patch[fields[i]] = r.GetValue(i + 5);
            foreach (var name in SegmentDb.Names(r.Text(3))) patch[name] = null;
            foreach (var name in SegmentDb.Names(r.Text(4))) patch[name] = null;
            yield return new(device, stamp, r.Text(2) ?? "", patch);
        }
    }

    // Keep the first observation as the address even when another device fills in the details.
    internal Dictionary<string, SiteRow> Details(string table, params string[] fields)
    {
        var items = new Dictionary<string, SiteRow>();
        foreach (var row in Rows(table, fields).OrderBy(r => r.At))
        {
            if (items.TryAdd(row.Key, row)) continue;
            var item = items[row.Key];
            var truncated = row.Number("text_complete") == 0 && item.Number("text_complete") == 1;
            foreach (var (name, value) in row.Fields)
                if (!truncated || name is not ("text" or "text_complete")) item.Fields[name] = value;
        }
        return items;
    }

    internal sealed record Reaction(SiteRow Row, string Account, string Kind, string Id, long? After);
    private sealed record Signal(SiteRow Row, string Account, string Kind, string Id, bool Present, bool Action = false, long? After = null);

    internal IEnumerable<Reaction> Reactions(IEnumerable<SiteRow> actions, IEnumerable<SiteRow> engagements)
    {
        var signals = new List<Signal>();
        foreach (var row in actions)
        {
            var action = row.Text("action")!;
            if (action is not ("like" or "unlike" or "triple" or "bookmark" or "unbookmark")) continue;
            signals.Add(new(row, row.Text("account")!, action.Contains("bookmark") ? "bookmark" : "like",
                row.Text(source == "x" ? "post_id" : "media_key")!, !action.StartsWith("un", StringComparison.Ordinal), Action: true));
        }
        foreach (var row in engagements)
        {
            var key = row.Key.Split('/');
            if (row.Number("liked") is long like) signals.Add(new(row, key[0], "like", key[1], like == 1));
            if (row.Number("bookmarked") is long mark) signals.Add(new(row, key[0], "bookmark", key[1], mark == 1));
        }
        signals.AddRange(Lists());
        var last = new Dictionary<(string Account, string Kind, string Id), Signal>();
        // Stable order on ties: action, changed flag, list.
        foreach (var observed in signals.OrderBy(s => s.Row.At))
        {
            var signal = observed;
            var key = (signal.Account, signal.Kind, signal.Id);
            last.TryGetValue(key, out var old);
            if (!signal.Present)
            {
                last[key] = signal;
                continue;
            }
            if (old?.Present == true)
            {
                // The flag may arrive before its list, which then only adds the lower bound.
                if (!old.Action && old.After == null && signal.After < old.Row.At) signal = signal with { Row = old.Row };
                else if (!signal.Action || signal.Row.At == old.Row.At) continue;
            }
            var after = signal.Action ? null : old?.Present == false ? old.Row.At : signal.After;
            last[key] = signal with { After = after };
            if ((signal.Action || after != null) && Range.Contains(signal.Row.At))
                yield return new(signal.Row, signal.Account, signal.Kind, signal.Id, after);
        }
    }

    private sealed record Refresh(long Start, List<Signal> Prefix)
    {
        internal bool Connected { get; set; }
    }

    // Lists run newest first, so whatever stands above an entry that an earlier refresh reached was added after that refresh began.
    private IEnumerable<Signal> Lists()
    {
        var column = source == "x" ? "post_ids" : "keys_json";
        var pages = Rows("list_read", "account", "list", "first_page", "sync_id", column)
            .Where(r => r.Text("list") is "likes" or "bookmarks").OrderBy(r => r.At);
        foreach (var group in pages.GroupBy(r => (Account: r.Text("account")!, List: r.Text("list")!)))
        {
            var kind = group.Key.List == "likes" ? "like" : "bookmark";
            var reached = new Dictionary<string, List<long>>();
            // Devices refresh on their own, and a person may scroll the list meanwhile.
            var refreshes = new Dictionary<(string Stream, string? Sync), Refresh>();
            foreach (var page in group)
            {
                var reader = (page.Stamp.Ref.Stream, page.Text("sync_id"));
                if (page.Number("first_page") == 1) refreshes[reader] = new(page.At, []);
                if (!refreshes.TryGetValue(reader, out var refresh)) continue;
                using var ids = JsonDocument.Parse(page.Text(column)!);
                foreach (var item in ids.RootElement.EnumerateArray())
                {
                    var id = item.GetString()!;
                    if (!reached.TryGetValue(id, out var starts)) reached[id] = starts = [];
                    var earlier = starts.Where(start => start < refresh.Start).DefaultIfEmpty(long.MinValue).Max();
                    starts.Add(refresh.Start);
                    if (refresh.Connected) continue;
                    if (earlier == long.MinValue)
                    {
                        refresh.Prefix.Add(new(page, group.Key.Account, kind, id, true));
                        continue;
                    }
                    refresh.Connected = true;
                    foreach (var signal in refresh.Prefix) yield return signal with { After = earlier };
                }
            }
        }
    }
}
