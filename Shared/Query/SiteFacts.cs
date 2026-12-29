using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

internal sealed record SiteRow(string? Device, FactStamp Stamp, string Key, Dictionary<string, object?> Fields,
    long Run, bool Baseline = false, bool Confirmation = false)
{
    internal long At => Stamp.At;
    internal (long Request, long Observed) Order => FieldObservation.OrderOf(Number(FieldObservation.RequestedAtColumn) ?? Number("read_at"), At);
    internal long Started => Order.Request;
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

    private IEnumerable<(FactDevice Device, FactStream Stream)> Streams() =>
        devices.SelectMany(d => d.Sources[source].Select(s => (Device: d, Stream: s))).OrderBy(x => x.Stream.Id, StringComparer.Ordinal);

    internal IEnumerable<SiteRow> Rows(string table, params string[] fields)
    {
        var kind = schema.Kinds.Single(k => k.Name == table);
        var state = kind.Shape == KindShape.State;
        var columns = state ? "key,unknown," + (kind.HasCleared ? "cleared" : "NULL") : "NULL,NULL,NULL";
        var sql = $"SELECT seq,at,run,{columns},{string.Join(',', fields)} FROM {table}" +
            (state ? " WHERE op='set'" : "") + " ORDER BY seq";
        foreach (var (device, stream) in Streams())
        foreach (var r in SegmentRows.Read(stream.Paths, sql))
        {
            var stamp = new FactStamp(r.GetInt64(1), new(source, stream.Id, r.GetInt64(0)));
            var patch = SampleRow.Patch(r, fields, 6, SegmentDb.Names(r.Text(4)), SegmentDb.Names(r.Text(5)));
            yield return new(SourceTables.HasBehaviorDevice(source, table) ? device.Key : null, stamp, r.Text(3) ?? "", patch, r.GetInt64(2));
        }
    }

    // A confirmation concerns exactly one field. Never move another field from the same sparse row to that time.
    internal IEnumerable<SiteRow> Points(string table, params string[] fields)
    {
        var kind = schema.Kinds.Single(k => k.Name == table);
        fields = [.. fields, .. kind.Fields.Where(f => f.Name is FieldObservation.RequestedAtColumn or "read_at").Select(f => f.Name)];
        foreach (var (_, stream) in Streams())
        foreach (var row in SampleRow.Read(stream.Paths, table, fields))
        {
            if (row.Op == "gone") continue;
            var reference = new FactRef(source, stream.Id, row.Seq);
            if (!row.Repeated)
                yield return new(null, new(row.At, reference), row.Key, row.Fields, row.Run, Baseline: row.Op == "carry");
            foreach (var (field, (time, inherited)) in row.Confirmations)
                yield return new(null, new(time.ObservedAt, reference), row.Key,
                    new() { [field] = row.Fields[field], [FieldObservation.RequestedAtColumn] = time.RequestedAt }, time.Run,
                    Baseline: inherited, Confirmation: true);
        }
    }

    // Keep the first observation as the address even when another device fills in the details.
    internal Dictionary<string, SiteRow> Details(string table, params string[] fields)
    {
        var items = new Dictionary<string, SiteRow>();
        var kind = schema.Kinds.Single(k => k.Name == table);
        var rows = kind.Carry || kind.Fields.Any(f => f.Name == FieldObservation.RequestedAtColumn)
            ? Points(table, fields) : Rows(table, fields);
        foreach (var row in rows.OrderBy(r => r.Order))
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

    internal IEnumerable<Signal> Signals(IEnumerable<SiteRow> actions, IEnumerable<SiteRow> engagements)
    {
        foreach (var row in actions)
        {
            var action = row.Text("action")!;
            if (action is not ("like" or "unlike" or "bookmark" or "unbookmark")) continue;
            yield return new(row, row.Text("account")!, action.Contains("bookmark") ? "bookmark" : "like",
                row.Text(source == "x" ? "post_id" : "media_key")!, !action.StartsWith("un", StringComparison.Ordinal), Action: true);
        }
        foreach (var row in engagements)
        {
            var key = row.Key.Split('/');
            if (row.Number("liked") is long like) yield return new(row, key[0], "like", key[1], like == 1);
            if (row.Number("bookmarked") is long mark) yield return new(row, key[0], "bookmark", key[1], mark == 1);
        }
    }

    internal IEnumerable<Reaction> Reactions(IEnumerable<SiteRow> actions, IEnumerable<SiteRow> engagements)
    {
        var signals = Signals(actions, engagements).ToList();
        // A cancellation can date a reappearance even on an unconnected list page.
        var canceled = signals.Where(s => !s.Present).Select(s => (s.Account, s.Kind, s.Id)).ToHashSet();
        return Reactions(signals.Concat(Lists(canceled)));
    }

    private sealed class ReactionSpan(long? canceled)
    {
        internal Signal? First { get; private set; }
        internal Signal? Action { get; private set; }
        internal Signal? Selected => Action ?? First;
        internal SiteRow? FirstRead { get; private set; }
        internal long? ConfirmedAt { get; private set; }
        private List<long>? listBounds;
        internal List<FactStamp> Observations { get; } = [];

        internal void Observe(Signal signal)
        {
            if (signal.ConfirmationOnly && canceled == null && First == null) return;
            var row = signal.Row;
            Observations.Add(row.Stamp);
            FirstRead ??= row;
            if (row.Confirmation || row.ReadAt != FirstRead.ReadAt)
                ConfirmedAt = Math.Max(ConfirmedAt ?? FirstRead.ReadAt, row.ReadAt);
            if (row.ReadAt < FirstRead.ReadAt) FirstRead = row;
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

    // Requests delimit periods. Within one period events prefer an explicit action, while
    // snapshots use the earliest read (which can be the export time) and last confirmation.
    private static IEnumerable<ReactionSpan> Periods(IEnumerable<Signal> signals, bool currentOnly)
    {
        var spans = new Dictionary<(string Account, string Kind, string Id), ReactionSpan>();
        var ordered = signals.OrderBy(s => s.Row.Order)
            .ThenBy(s => s.Row.Stamp.Ref.Stream, StringComparer.Ordinal).ThenBy(s => s.Row.Stamp.Ref.Seq);
        foreach (var signal in ordered)
        {
            var key = (signal.Account, signal.Kind, signal.Id);
            spans.TryGetValue(key, out var span);
            var newAction = signal.Action && span?.Selected is { } prior && signal.Row.At != prior.Row.At;
            if (span == null || !signal.Present || newAction)
            {
                if (!currentOnly && span?.Selected != null) yield return span;
                spans[key] = span = new(signal.Present ? null : signal.Row.Started);
            }
            if (signal.Present) span.Observe(signal);
        }
        foreach (var span in spans.Values)
            if (span.Selected != null) yield return span;
    }

    internal IEnumerable<Reaction> Reactions(IEnumerable<Signal> signals)
    {
        foreach (var span in Periods(signals, currentOnly: false))
        {
            var selected = span.Selected!;
            if (!Range.Contains(selected.Row.At) || !Wants(selected.Kind)) continue;
            var after = selected.Action ? null : span.LowerBound(selected.Row.At);
            if (selected.Row.Baseline || !selected.Action && after == null) continue;
            var row = selected.Row with { Stamp = selected.Row.Stamp.WithObservations(span.Observations) };
            yield return new(row, selected.Account, selected.Kind, selected.Id, after);
        }
    }

    internal static IEnumerable<(string Account, string Id, SiteRow Row, long? ConfirmedAt)> Current(IEnumerable<Signal> signals)
    {
        foreach (var span in Periods(signals, currentOnly: true))
        {
            var first = span.FirstRead!;
            var row = first with { Device = span.Action?.Row.Device, Stamp = first.Stamp.WithObservations(span.Observations) };
            yield return (span.Selected!.Account, span.Selected.Id, row, span.ConfirmedAt);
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
        var pages = Rows("list_read", [.. fields, FieldObservation.RequestedAtColumn])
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
                        yield return signal with { After = earlier.Number(FieldObservation.RequestedAtColumn) };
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
