using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Query;

public static class Rules
{
    public sealed record Statement(string Key, string? Kind, string? BodyJson, string? Note, long At,
        [property: JsonPropertyName("stream")] string StreamId, long Seq);

    // Rules the queries read. Each is checked before it is saved, since a broken one stops every query.
    private static readonly Dictionary<string, (string Kind, string Empty, Action<string> Check)> Known = new(StringComparer.Ordinal)
    {
        ["rule/titles"] = ("title_rules", "{\n  \"rules\": []\n}\n", json => TitleRules.Parse(json)),
        ["rule/devices"] = ("device_rules", "{\n  \"devices\": []\n}\n", json => DeviceRules.Parse(json))
    };

    public static bool TryGetDefinition(string key, out (string Kind, string Empty, Action<string> Check) rule) =>
        Known.TryGetValue(key, out rule);

    internal static void CheckProperties(JsonElement obj, params ReadOnlySpan<string> allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new JsonException("必须是对象。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            var name = property.Name;
            if (!allowed.Contains(name)) throw new JsonException($"未知字段：{name}");
            if (!seen.Add(name)) throw new JsonException($"重复字段：{name}");
        }
    }

    internal static string? Body(Store store, string key)
    {
        if (Active(store).GetValueOrDefault(key) is not { } rule) return null;
        var kind = Known[key].Kind;
        return rule.Kind == kind ? rule.BodyJson
            : throw new InvalidDataException($"{key} 的 kind 必须为 {kind}，当前为 {rule.Kind ?? "(空)"}。");
    }

    public static IReadOnlyDictionary<string, Statement> Active(Store store) =>
        Latest(store).Where(pair => !pair.Value.Gone).ToDictionary(pair => pair.Key, pair => pair.Value.Row);

    // The winning row of each key across streams, deletions included.
    public static IReadOnlyDictionary<string, (Statement Row, bool Gone)> Latest(Store store)
    {
        var winners = new Dictionary<string, (Statement Row, bool Gone)>(StringComparer.Ordinal);
        foreach (var stream in store.StatementStreams())
        {
            var local = new Dictionary<string, (Statement Row, bool Gone)>(StringComparer.Ordinal);
            long? prevSegNo = null;
            foreach (var segment in store.LatestSegments("statements", "statements", stream))
            {
                var segNo = segment.File.SegmentNo;
                var contiguous = prevSegNo == null || segNo == prevSegNo.Value + 1;
                prevSegNo = segNo;
                if (!contiguous) local.Clear();
                var prior = local.Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var r in SegmentRows.Read([segment.Path], "SELECT key,op,at,seq,kind,body_json,note,unknown FROM statement ORDER BY seq"))
                {
                    var key = r.GetString(0);
                    var op = r.GetString(1);
                    if (op == "carry" && prior.Contains(key)) continue;
                    local.TryGetValue(key, out var previous);
                    var old = previous.Gone ? null : previous.Row;
                    var unknown = SegmentDb.Names(r.Text(7));
                    string? Field(int i, string name, string? fallback) =>
                        unknown.Contains(name) ? null : r.Text(i) ?? fallback;
                    var candidate = (Row: new Statement(key, Field(4, "kind", old?.Kind), Field(5, "body_json", old?.BodyJson),
                        Field(6, "note", old?.Note), r.GetInt64(2), stream, r.GetInt64(3)), Gone: op == "gone");
                    local[key] = candidate;
                    if (!winners.TryGetValue(key, out var best) || Compare(candidate.Row, best.Row) > 0)
                        winners[key] = candidate;
                }
            }
        }
        return winners;

        static int Compare(Statement a, Statement b)
        {
            var time = a.At.CompareTo(b.At);
            if (time != 0) return time;
            var sequence = a.Seq.CompareTo(b.Seq);
            return sequence != 0 ? sequence : string.CompareOrdinal(a.StreamId, b.StreamId);
        }
    }
}
