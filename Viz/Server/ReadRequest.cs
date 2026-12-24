using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;
using Orisumi.Core;
using Orisumi.Query;
using Orisumi.Query.Day;

namespace Orisumi.Viz;

internal sealed class ReadRequest
{
    private static readonly Dictionary<string, string[]> Routes = new(StringComparer.Ordinal)
    {
        ["overview"] = ["from", "to", "time-zone"],
        ["day"] = ["date", "time-zone"],
        ["events"] = ["from", "to", "time-zone", "source", "kind", "match"],
        ["said"] = ["from", "to", "time-zone", "replies", "around", "context"],
        ["show"] = ["ref"],
        ["raw/tables"] = [],
        ["raw/values"] = ["table", "field", "device", "where", "from", "to", "time-zone", "limit"],
        ["raw/rows"] = ["table", "device", "where", "from", "to", "time-zone", "limit", "after"],
        ["raw/state"] = ["table", "device", "key", "from", "to", "time-zone"],
    };

    // A shared read may outlive the first HTTP request. Copy its inputs before queueing work.
    private readonly Dictionary<string, StringValues> parameters = new(StringComparer.Ordinal);
    private readonly string name;
    private readonly bool timeline;

    internal static bool Supports(string name) => Routes.ContainsKey(name);

    internal ReadRequest(string name, IQueryCollection query, bool timeline)
    {
        this.name = name;
        this.timeline = timeline;
        var allowed = Routes[name];
        foreach (var (key, values) in query)
        {
            if (!allowed.Contains(key)) throw new ArgumentException("不支持的参数 " + key);
            if (values.Count != 1 && key is not ("where" or "field" or "kind" or "source"))
                throw new ArgumentException(key + " 不能重复");
            if (values.Any(v => v?.Contains('\0') == true)) throw new ArgumentException("参数包含空字符");
            parameters.Add(key, values);
        }
        if (allowed.Contains("ref") && !Regex.IsMatch(Get("ref") ?? "", @"^[a-z0-9_][a-z0-9_-]*/[0-9a-f]{32}/\d+\z"))
            throw new ArgumentException("ref 的写法不对");
        if (allowed.Contains("table") && !Regex.IsMatch(Get("table") ?? "", @"^[a-z0-9][a-z0-9_-]*\.\w+\z"))
            throw new ArgumentException("table 的写法不对");
    }

    private string? Get(string key) => parameters.TryGetValue(key, out var values) ? values.ToString() : null;
    private string[] All(string key) => parameters.GetValueOrDefault(key).Select(v => v ?? "").ToArray();
    private int Number(string key, int fallback) => Get(key) is not { } value ? fallback :
        int.TryParse(value, out var n) ? n : throw new ArgumentException(key + " 需要整数。");

    internal TimeSpan Lifetime(DateTimeOffset now) =>
        DateTimeOffset.TryParse(Get("to"), out var end) && end < now ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1);

    internal void Write(Store store, JsonOutput output)
    {
        var first = Get("from");
        var last = Get("to");
        var zone = Get("time-zone");
        QueryRange Range(bool today = true) => QueryRange.Parse(first, last, zone, today);

        switch (name)
        {
            case "overview":
                OverviewQuery.Write(output, store, Range(), inventory: first == null && last == null);
                break;
            case "day":
                DayJson.Write(output, store, DayRange.Create(Get("date"), zone));
                break;
            case "events":
                var range = Range();
                foreach (var entry in EventQuery.Read(store, range, All("source"), All("kind"), Get("match")))
                {
                    if (timeline) Timeline.Write(output, entry, range);
                    else entry.Write(output, range);
                }
                break;
            case "said":
                var around = Get("around");
                var context = Number("context", 10);
                if (context < 0 || around == null && parameters.ContainsKey("context"))
                    throw new ArgumentException("--context 需要 --around，且条数不能为负。");
                var messageRange = Range(around == null);
                var entries = SaidQuery.Read(store, messageRange, [], null, parameters.ContainsKey("replies"), false, around, context)
                    ?? throw new InvalidDataException($"在查询范围内找不到对应的消息：{around}");
                foreach (var entry in entries) entry.Write(output, messageRange);
                break;
            case "show":
                if (!FactQuery.Write(output, store, [Get("ref")!])) throw new InvalidDataException("");
                break;
            case "raw/tables":
                RawQuery.Tables(output, store);
                break;
            case "raw/values":
                RawQuery.Values(output, store, Get("table")!, Range(false), Get("device"), All("where"), All("field"), Number("limit", 20));
                break;
            case "raw/rows":
                RawQuery.Rows(output, store, Get("table")!, Range(false), Get("device"), All("where"), Number("limit", 100), Get("after"));
                break;
            case "raw/state":
                RawQuery.State(output, store, Get("table")!, Range(), Get("device"), Get("key"));
                break;
            default:
                throw new InvalidOperationException(name);
        }
    }
}
