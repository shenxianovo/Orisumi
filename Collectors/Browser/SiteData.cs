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

    internal readonly record struct Request(long? Started, long Observed)
    {
        internal static Request From(Observation o, long started) => new(started == long.MaxValue ? null : started, o.Time);
        internal (long At, long Observed) Order => (Started ?? Observed, Observed);

        // Only needed when there is no carried value (e.g. a deleted folder or an unknown coin total).
        internal bool AcceptCursor(Observation o, string scope, bool advance = false)
        {
            if (o.Round.GetProgress(scope) is string json)
            {
                using var doc = JsonDocument.Parse(json);
                var last = doc.RootElement;
                if (Order.CompareTo((last[0].GetInt64(), last[1].GetInt64())) < 0) return false;
            }
            if (advance) o.Round.SetProgress(scope, FormattableString.Invariant($"[{Order.At},{Observed}]"));
            return true;
        }
    }

    // A mixed response can confirm one field, change another and be stale for a third.
    internal sealed class Sample(Observation o, string kind, string key, Request request, Fields values)
    {
        internal SegmentState? Previous { get; } = o.Round.GetState(kind, key);
        private readonly List<string> unknown = [], cleared = [];
        private bool changed;

        internal int Compare(string field) => Previous?.LastObservation(field) is { } last
            ? request.Order.CompareTo((last.RequestedAt ?? last.ObservedAt, last.ObservedAt)) : 1;

        // A null value means an explicit clear unless the source time is unknown.
        internal bool Set(string field, object? value, bool isUnknown = false)
        {
            var order = Compare(field);
            if (order < 0) return false;
            var same = isUnknown ? Previous?.Unknown.Contains(field) == true :
                Previous != null && Previous.Values.TryGetValue(field, out var old) && Equals(value, old);
            if (same)
            {
                if (order > 0) o.Round.ConfirmField(kind, key, field, request.Started, request.Observed);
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
            if (request.Started == null && Previous?.Values.GetValueOrDefault("started_at") != null)
                unknown.Add("started_at");
            o.Patch(kind, key, new(values, unknown, cleared), request.Started, request.Observed);
        }
    }

    internal delegate void WriteSync(Observation observation, bool browserCopy);

    internal static WriteSync Sync(JsonElement data, string site)
    {
        var sync = Uuid(data, "syncId");
        var trigger = data.Text("trigger");
        var result = data.Text("result");
        if (trigger is not ("alarm" or "manual")) throw Invalid("trigger");
        if (result is not ("skipped_no_account" or "skipped_no_window" or "failed" or "anchor_missing" or "anchor_reached" or "empty")
            && !(site == "bilibili" && result == "risk_blocked"))
            throw Invalid("result");
        var start = Number(data, "startedAt");
        var end = Number(data, "endedAt");
        if (end < start) throw Invalid("endedAt");
        long? tab = data.Has("tabId") ? Number(data, "tabId") : null;
        foreach (var url in Array(data, "urls"))
        {
            if (url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "" || !uri.IsDefaultPort ||
                !(site == "x" ? uri.Host == "x.com" : uri.Host == "bilibili.com" || uri.Host.EndsWith(".bilibili.com", StringComparison.Ordinal)))
                throw Invalid("urls");
        }
        var urls = Json(data, "urls");
        return (o, browserCopy) =>
        {
            // Worker termination between appending the final delivery and removing
            // the recovery record can enqueue a second completion for the same sync.
            var marker = "sync:" + sync;
            if (o.Round.GetProgress(marker) != null)
            {
                if (browserCopy) o.Round.SuppressConfirm();
                return;
            }
            o.Round.SetProgress(marker, "1");
            var fields = new Fields {
                ["sync_id"] = sync, ["trigger"] = trigger, ["browser_session"] = o.Session, ["tab_id"] = tab,
                ["started_at"] = start, ["ended_at"] = end, ["urls_json"] = urls, ["result"] = result };
            if (browserCopy)
            {
                fields["site"] = site;
                fields["profile_id"] = o.Profile;
            }
            o.Round.WriteEvent(browserCopy ? "site_sync" : "sync", o.Time, fields, via: "web");
        };
    }
}
