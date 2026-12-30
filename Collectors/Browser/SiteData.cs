using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace Orisumi.Collectors.Browser;

internal static class SiteData
{
    internal static InvalidDataException Invalid(string field) => new(field);
    internal static bool IsId(string? value) => value is { Length: > 0 and <= 20 } && value[0] != '0' && value.All(char.IsAsciiDigit);
    internal static string Id(JsonElement data, string field)
        => data.Text(field) is string value && IsId(value) ? value : throw Invalid(field);
    internal static string? OptionalId(JsonElement data, string field) => data.Has(field) ? Id(data, field) : null;
    internal static string Uuid(JsonElement data, string field)
        => Guid.TryParseExact(data.Text(field), "D", out var value) ? value.ToString() : throw Invalid(field);
    internal static long Number(JsonElement data, string field)
        => data.Field(field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) && value >= 0
            ? value : throw Invalid(field);
    internal static bool? Flag(JsonElement data, string field) => data.Has(field) ? data.Flag(field) ?? throw Invalid(field) : null;
    internal static JsonElement.ArrayEnumerator Array(JsonElement data, string field)
        => data.Field(field) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : throw Invalid(field);

    internal static string Json(JsonElement data, string field)
    {
        var json = data.Field(field).GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > 64 * 1024) throw Invalid(field);
        return json;
    }

    internal static FieldObservation Request(Observation o, long? started) => new(started, o.Time, o.Round.RunId);

    // Uncarried values need a durable cursor. History sorts first by viewing time, then by request order.
    internal static bool AcceptCursor(this FieldObservation request, Observation o, string scope, bool advance = false, long? viewed = null)
    {
        var (started, observed) = request.Order;
        if (o.Round.GetProgress(scope) is string json)
        {
            using var doc = JsonDocument.Parse(json);
            var last = doc.RootElement;
            var offset = viewed.HasValue ? 1 : 0;
            long? previousView = viewed.HasValue ? last[0].GetInt64() : null;
            var previous = (previousView, last[offset].GetInt64(), last[offset + 1].GetInt64());
            if ((viewed, started, observed).CompareTo(previous) < 0) return false;
        }
        if (advance) o.Round.SetProgress(scope, viewed.HasValue
            ? FormattableString.Invariant($"[{viewed},{started},{observed}]")
            : FormattableString.Invariant($"[{started},{observed}]"));
        return true;
    }

    // A mixed response can confirm one field, change another and be stale for a third.
    internal sealed class Sample(Observation o, string kind, string key, FieldObservation request, Fields values)
    {
        internal SegmentState? Previous { get; } = o.Round.GetState(kind, key);
        private readonly List<string> unknown = [], cleared = [];
        private bool changed;

        internal int Compare(string field) => Previous?.LastObservation(field) is { } last
            ? request.Order.CompareTo(last.Order) : 1;

        // A null value means an explicit clear unless the source time is unknown.
        internal bool Set(string field, object? value, bool isUnknown = false)
        {
            var order = Compare(field);
            if (order < 0) return false;
            var same = isUnknown ? Previous?.Unknown.Contains(field) == true :
                Previous != null && Previous.Values.TryGetValue(field, out var old) && Equals(value, old);
            if (same)
            {
                if (order > 0) o.Round.ConfirmField(kind, key, field, request.RequestedAt, request.ObservedAt);
                return true;
            }
            if (isUnknown) unknown.Add(field);
            else if (value == null) cleared.Add(field);
            else values[field] = value;
            changed = true;
            return true;
        }

        internal void Save()
        {
            if (!changed) return;
            if (request.RequestedAt == null && Previous?.Values.GetValueOrDefault(FieldObservation.RequestedAtColumn) != null)
                unknown.Add(FieldObservation.RequestedAtColumn);
            o.Patch(kind, key, new(values, unknown, cleared), request.RequestedAt, request.ObservedAt);
        }
    }

    internal static Action<Observation> Sync(JsonElement data, IReadOnlyList<string> results)
    {
        var sync = Uuid(data, "syncId");
        var trigger = data.Text("trigger");
        var result = data.Text("result");
        if (trigger is not ("alarm" or "manual")) throw Invalid("trigger");
        if (result == null || !results.Contains(result)) throw Invalid("result");
        var start = Number(data, "startedAt");
        var end = Number(data, "endedAt");
        if (end < start) throw Invalid("endedAt");
        return o =>
        {
            // Worker termination between appending the final delivery and removing
            // the recovery record can enqueue a second completion for the same sync.
            var marker = "sync:" + sync;
            if (o.Round.GetProgress(marker) != null) return;
            o.Round.SetProgress(marker, "1");
            o.Round.WriteEvent("sync", o.Time, new Fields {
                ["sync_id"] = sync, ["trigger"] = trigger, ["started_at"] = start, ["ended_at"] = end, ["result"] = result
            }, via: "web");
        };
    }
}
