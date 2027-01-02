using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal sealed class ReadRequest
{
    private static readonly string[] Period = ["from", "to", "time-zone"];
    private static readonly Dictionary<string, string[]> Routes = new(StringComparer.Ordinal)
    {
        ["inventory"] = ["time-zone"],
        ["activity"] = [.. Period, "detail"],
        ["windows"] = Period,
        ["nights"] = Period,
        ["pulse"] = Period,
        ["measures"] = Period,
        ["messages"] = Period,
        ["conversation"] = ["ref", "time-zone"],
        ["tracks"] = Period,
        ["places"] = Period,
        ["sites"] = Period,
        ["visits"] = [.. Period, "host", "browser"],
        ["show"] = ["ref"],
        ["raw/tables"] = [],
        ["raw/values"] = ["table", "field", "device", "where", "from", "to", "time-zone", "limit"],
        ["raw/rows"] = ["table", "device", "where", "from", "to", "time-zone", "limit", "after"],
        ["raw/state"] = ["table", "device", "key", "from", "to", "time-zone", "limit"],
    };

    internal static bool Supports(string name) => Routes.ContainsKey(name);

    // Queued reads must not depend on the lifetime of the original HTTP request.
    private readonly Dictionary<string, StringValues> parameters = new(StringComparer.Ordinal);
    private readonly string name;
    private readonly ViewRange? view;
    private readonly QueryRange? rawRange;
    private readonly TimeZoneInfo zone;
    private readonly int limit;
    private readonly string key;
    internal Dictionary<string, string>? Names { private get; set; }
    internal string Key => Names == null ? key :
        key + "\n" + JsonSerializer.Serialize(new SortedDictionary<string, string>(Names, StringComparer.Ordinal));
    internal bool Raw => name == "show" || name.StartsWith("raw/", StringComparison.Ordinal);

    internal ReadRequest(string name, IQueryCollection query)
    {
        this.name = name;
        key = name + QueryString.Create(query.OrderBy(p => p.Key, StringComparer.Ordinal));
        var allowed = Routes[name];
        foreach (var (key, values) in query)
        {
            if (!allowed.Contains(key)) throw new ArgumentException("不支持的参数 " + key);
            if (values.Count != 1 && key is not ("where" or "field"))
                throw new ArgumentException(key + " 不能重复");
            if (values.Any(v => v?.Contains('\0') == true)) throw new ArgumentException("参数包含空字符");
            parameters.Add(key, values);
        }
        if (allowed.Contains("ref") && FactRef.Parse(Get("ref") ?? "") == null)
            throw new ArgumentException("ref 的写法不对");
        if (allowed.Contains("table") && !Regex.IsMatch(Get("table") ?? "", @"^[a-z0-9][a-z0-9_-]*\.\w+\z"))
            throw new ArgumentException("table 的写法不对");
        if (Raw && allowed.Contains("from"))
        {
            rawRange = QueryRange.Parse(Get("from"), Get("to"), Get("time-zone"), name == "raw/state");
            limit = Number("limit", name switch { "raw/values" => 20, "raw/state" => RawQuery.DefaultSampleLimit, _ => 100 });
        }
        zone = rawRange?.Zone ?? QueryRange.ResolveZone(Get("time-zone"));
        if (Raw || !allowed.Contains("from")) return;
        view = new(Get("from"), Get("to"), zone, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (Get("detail") is not (null or "0" or "1")) throw new ArgumentException("detail 需要 0 或 1。");
        if (view.First != view.Last && (name is "windows" or "pulse" or "measures" || Get("detail") == "1"))
            throw new ArgumentException("详情只能读取一天。");
        if (name == "visits" && (string.IsNullOrEmpty(Get("host")) || string.IsNullOrEmpty(Get("browser"))))
            throw new ArgumentException("需要 host 和 browser。");
    }

    private string? Get(string key) => parameters.TryGetValue(key, out var values) ? values.ToString() : null;
    private string[] All(string key) => parameters.GetValueOrDefault(key).Select(v => v ?? "").ToArray();
    private int Number(string key, int fallback) => Get(key) is not { } value ? fallback :
        int.TryParse(value, out var n) ? n : throw new ArgumentException(key + " 需要整数。");

    internal TimeSpan Lifetime(DateTimeOffset now)
    {
        var end = view != null ? view.Start(view.Last.AddDays(name is "tracks" or "places" or "nights" or "pulse" ? 2 : 1))
            : Get("to") is { } to ? QueryRange.Bounds(null, to, zone).To : null;
        return TimeSpan.FromMinutes(end <= now.ToUnixTimeMilliseconds() ? 10 : 1);
    }

    internal object Project(Store store, Places places) => name switch
    {
        "inventory" => Inventory.Read(store, zone),
        "activity" => Activity.Read(store, view!, Names!, Get("detail") == "1"),
        "windows" => Activity.Windows(store, view!),
        "nights" => Health.Nights(store, view!),
        "pulse" => Health.Pulse(store, view!),
        "measures" => Measures.Read(store, view!),
        "messages" => Measures.Messages(store, view!),
        "conversation" => Measures.Conversation(store, Get("ref")!, zone),
        "tracks" => Tracks.Read(store, view!, places),
        "places" => places.Read(view!),
        "sites" => Tracks.Sites(store, view!),
        "visits" => Tracks.Visits(store, view!, Get("browser")!, Get("host")!),
        _ => throw new InvalidOperationException(name)
    };

    internal void WriteRaw(Store store, JsonOutput output)
    {
        switch (name)
        {
            case "show":
                if (!FactQuery.Write(output, store, [Get("ref")!])) throw new InvalidDataException("没有这条记录。");
                break;
            case "raw/tables":
                RawQuery.Tables(output, store);
                break;
            case "raw/values":
                RawQuery.Values(output, store, Get("table")!, rawRange!, Get("device"), All("where"), All("field"), limit);
                break;
            case "raw/rows":
                RawQuery.Rows(output, store, Get("table")!, rawRange!, Get("device"), All("where"), limit, Get("after"));
                break;
            case "raw/state":
                RawQuery.State(output, store, Get("table")!, rawRange!, Get("device"), Get("key"), limit);
                break;
            default:
                throw new InvalidOperationException(name);
        }
    }
}
