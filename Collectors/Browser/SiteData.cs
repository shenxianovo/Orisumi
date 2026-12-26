using System.Globalization;
using System.Text;
using System.Text.Json;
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

    internal readonly record struct Request(long At, bool Explicit, bool Persisted = false, long Observed = 0)
    {
        internal static Request From(Observation o, long started) =>
            new(started == long.MaxValue ? o.Time : started, started != long.MaxValue, Observed: o.Time);

        internal string Json => string.Create(CultureInfo.InvariantCulture,
            $"[{At},{(Explicit ? 1 : 0)},{(Persisted ? 1 : 0)},{Observed}]");
    }

    private static string Marker(string kind, string key, string field) => $"request:{kind}:{key}:{field}";

    internal static Request? LastRequest(Observation o, string kind, string key, string field)
    {
        var value = o.Round.GetProgress(Marker(kind, key, field));
        if (value == null) return null;
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var at)) return new(at, true, Observed: at);
        using var doc = JsonDocument.Parse(value);
        var parts = doc.RootElement;
        at = parts[0].GetInt64();
        return new(at, parts[1].GetInt32() == 1, parts[2].GetInt32() == 1, parts.GetArrayLength() == 3 ? at : parts[3].GetInt64());
    }

    // A stationary observation advances freshness but has no corresponding state patch.
    internal static bool Accept(Observation o, string kind, string key, string field, long started) =>
        Accept(o, kind, key, field, Request.From(o, started));

    internal static bool Accept(Observation o, string kind, string key, string field, Request request) =>
        Accept(o, kind, key, field, request, out _);

    internal static bool Accept(Observation o, string kind, string key, string field, Request request, out Request? last)
    {
        last = LastRequest(o, kind, key, field);
        if (last?.At > request.At) return false;
        request = request with { Persisted = last is { Persisted: true } && last.Value.At == request.At };
        o.Round.SetProgress(Marker(kind, key, field), request.Json);
        return true;
    }

    internal static void MarkPersisted(Observation o, string kind, string key, string field, Request request) =>
        o.Round.SetProgress(Marker(kind, key, field), (request with { Persisted = true }).Json);

    internal static Action<Observation> Sync(JsonElement data, string site)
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
        return o =>
        {
            // Worker termination between appending the final delivery and removing
            // the recovery record can enqueue a second completion for the same sync.
            var marker = "sync:" + sync;
            if (o.Round.GetProgress(marker) != null) return;
            o.Round.SetProgress(marker, "1");
            o.Round.WriteEvent("sync", o.Time, new Fields {
                ["sync_id"] = sync, ["trigger"] = trigger, ["browser_session"] = o.Session, ["tab_id"] = tab,
                ["started_at"] = start, ["ended_at"] = end, ["urls_json"] = urls, ["result"] = result }, via: "web");
        };
    }
}
