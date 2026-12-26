using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Cli.Capture;

internal sealed partial class CaptureDrift(long now)
{
    private const long Day = 86_400_000, Week = 7 * Day;
    private readonly List<Observation> observations = [];

    private sealed record Observation(string Source, FactStream Stream, string? Identity, bool Current, string Evidence,
        DriftDetail Detail, long First, long Last, long Count);
    private sealed record Origin(string Database, string? Platform, string? HardwareUuid, string? MachineGuid, string?[] CollectorIdentities);
    private sealed record Item(string Source, string Fp, string Severity, string Status, string Evidence, string Path, string? Value,
        Dictionary<string, string> Shape, string At, long FirstSeenUtcMs, long LastSeenUtcMs, long Count, Origin[] Streams);
    internal sealed record Counts(int Broken, int Additive, int Silent);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(Item[]))]
    private sealed partial class ReportJson : JsonSerializerContext;

    internal static void Write(Store store, bool thisHost, bool all, bool json, TextWriter output)
    {
        var report = new CaptureDrift(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var host = HostIdentity.Read();
        foreach (var source in store.FactSources())
        foreach (var stream in FactStream.Read(store, source))
            if (!thisHost || stream.Host.IsThisHost(host)) report.Read(source, stream, stream.Runs());

        var items = report.Items().Where(item => all || item.Status == "open")
            .OrderBy(item => item.Severity switch { "breaking" => 0, "silent" => 1, _ => 2 })
            .ThenBy(item => item.Fp, StringComparer.Ordinal).ToArray();
        if (json)
            output.WriteLine(JsonSerializer.Serialize(items, ReportJson.Default.ItemArray));
        else
        {
            if (items.Length == 0) output.WriteLine("没有待处理的采集漂移。");
            foreach (var item in items)
            {
                var when = DateTimeOffset.FromUnixTimeMilliseconds(item.LastSeenUtcMs);
                var fp = item.Fp.ReplaceLineEndings(" ");
                output.WriteLine($"{item.Severity} {item.Status} {fp}  {item.Count} 条 · {item.Streams.Length} 个流 · 最近 {when:u}");
            }
        }
    }

    internal Counts OpenCounts()
    {
        var open = Items().Where(item => item.Status == "open").ToArray();
        return new(open.Count(i => i.Severity == "breaking"), open.Count(i => i.Severity == "additive"), open.Count(i => i.Severity == "silent"));
    }

    internal void Read(string source, FactStream stream, Dictionary<long, FactStream.Run> runs)
    {
        var latest = runs.Values.MaxBy(run => run.Id)?.Identity;
        var failed = false;
        foreach (var row in SegmentRows.Read(stream.Paths, """
            SELECT evidence,detail,start_at,collector_identity FROM _coverage JOIN _runs USING(run)
            WHERE evidence IN ('schema_broken','unknown_variant','unknown_field')
               OR (evidence='read_failed' AND start_at BETWEEN $from AND $to) ORDER BY seq
            """, now - Week, now))
        {
            // _runs retains only the last confirmation, so recovery time after a failed read is unknown.
            if (row.GetString(0) == "read_failed") { failed = true; continue; }
            var detail = JsonSerializer.Deserialize(row.GetString(1), DriftJson.Default.DriftDetail)!;
            var at = row.GetInt64(2);
            var identity = row.Text(3);
            observations.Add(new(source, stream, identity, identity == latest, row.GetString(0), detail, at, at, 1));
        }
        if (!failed && DriftSchemas.For(source) is DriftPolicy.Declared schema &&
            runs.Values.Any(r => r.Confirmed >= now - Day && r.Confirmed <= now) &&
            Confirmed(runs.Values) >= 5 * Day && HasWindow(stream))
            ReadSilence(source, stream, latest, schema.Kinds);
    }

    // An older gap is irrelevant once the contiguous tail covers all five weeks.
    private bool HasWindow(FactStream stream)
    {
        if (stream.Missing.Length == 0) return true;
        int? newer = null;
        foreach (var row in SegmentRows.Read(stream.Paths.Reverse(), "SELECT segment_no, observed_time_min FROM _segment"))
        {
            var number = row.GetInt32(0);
            if (newer != null && number != newer - 1) break;
            if (row.Number(1) <= now - 5 * Week) return true;
            newer = number;
        }
        return false;
    }

    private IEnumerable<Item> Items()
    {
        foreach (var group in observations.GroupBy(o => (o.Source, o.Detail.Fp)))
        {
            var last = group.OrderBy(o => o.Last).Last();
            var detail = last.Detail;
            var severity = last.Evidence switch { "schema_broken" => "breaking", "silent" => "silent", _ => "additive" };
            var status = severity switch
            {
                "breaking" when !group.Any(o => o.Current) => "earlier_build",
                "additive" when Declared(last) => "declared",
                _ => "open"
            };
            var origins = group.GroupBy(o => o.Stream).OrderBy(g => g.Key.Id, StringComparer.Ordinal).Select(g =>
                new Origin(g.Key.Id, g.Key.Host.Platform, g.Key.Host.HardwareUuid, g.Key.Host.MachineGuid,
                    g.Select(o => o.Identity).Distinct().ToArray())).ToArray();
            yield return new(last.Source, detail.Fp, severity, status, last.Evidence, detail.Path, detail.Value, detail.Shape,
                detail.At, group.Min(o => o.First), last.Last, group.Sum(o => o.Count), origins);
        }
    }

    private static bool Declared(Observation o)
    {
        if (DriftSchemas.For(o.Source) is not DriftPolicy.Declared schema || o.Detail.Value is not string value) return false;
        var path = o.Detail.Path;
        if (o.Evidence != "unknown_variant")
            return schema.KnowsObject(path) && (!schema.ChecksFields(path) || schema.Knows(path, value));
        if (schema.Match(path, value) != null) return true;
        if (o.Source != "bilibili") return false;
        // The observation-only hook named array shapes endpoint.arrayKey.
        return path switch
        {
            "request" or "initial_state" => true,
            "data" => schema.Match("endpoint", value) != null,
            "item" when value.LastIndexOf('.') is var dot && dot > 0 => schema.Match("endpoint", value[..dot]) != null,
            _ => false
        };
    }

    // Union confirmed intervals; multiple browser profiles can be running simultaneously.
    private long Confirmed(IEnumerable<FactStream.Run> runs)
    {
        long through = now - Week, total = 0;
        foreach (var run in runs.OrderBy(r => r.Start))
        {
            if (run.Confirmed is not long confirmed) continue;
            var end = Math.Min(confirmed, now);
            var start = Math.Max(through, run.Start);
            if (end <= start) continue;
            total += end - start;
            through = end;
        }
        return total;
    }

    private void ReadSilence(string source, FactStream stream, string? identity, CapturedKind[] kinds)
    {
        var since = now - 5 * Week;
        var history = new Dictionary<(CapturedKind Kind, string? Value), Activity>();
        foreach (var file in stream.Paths)
        {
            using var db = SegmentDb.Open(file);
            using var cmd = db.CreateCommand();
            if (cmd.Scalar("SELECT 1 FROM _segment WHERE observed_time_max >= $p0 AND observed_time_min < $p1", since, now) == null) continue;
            foreach (var kind in kinds)
            {
                // Historical segments may predate this table or its discriminator.
                if (cmd.Scalar("SELECT shape FROM _kinds WHERE name=$p0", kind.Table) is not string shape) continue;
                if (kind.Column != null && cmd.Scalar("SELECT 1 FROM _fields WHERE kind=$p0 AND name=$p1", kind.Table, kind.Column) == null) continue;
                var table = SegmentDb.Identifier(kind.Table);
                var column = kind.Column == null ? "NULL" : SegmentDb.Identifier(kind.Column);
                var filter = (shape == "event" ? "" : " AND op!='carry'") + (kind.Column == null ? "" : $" AND {column} IS NOT NULL");
                cmd.Parameters.Clear();
                cmd.CommandText = $"""
                    SELECT {column}, (at-$since)/{Week}, min(at), max(at), count(*) FROM {table}
                    WHERE at >= $since AND at < $now{filter} GROUP BY 1,2
                    """;
                cmd.Parameters.AddWithValue("$since", since);
                cmd.Parameters.AddWithValue("$now", now);
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                {
                    var key = (kind, rows.Text(0));
                    if (!history.TryGetValue(key, out var activity)) history[key] = activity = new();
                    activity.Weeks.Add(rows.GetInt32(1));
                    activity.First = Math.Min(activity.First, rows.GetInt64(2));
                    activity.Last = Math.Max(activity.Last, rows.GetInt64(3));
                    activity.Count += rows.GetInt64(4);
                }
            }
        }
        foreach (var ((kind, value), activity) in history)
        {
            if (activity.Weeks.Contains(4) || activity.Weeks.Count != 4) continue;
            if (value != null && !DriftProbe.IsName(value)) continue;
            var path = kind.Column == null ? kind.Table : $"{kind.Table}.{kind.Column}";
            var fp = $"{source}:silent:{path}" + (value == null ? "" : "=" + value);
            observations.Add(new(source, stream, identity, true, "silent", new(fp, path, value, [], kind.Table),
                activity.First, activity.Last, activity.Count));
        }
    }

    private sealed class Activity
    {
        internal readonly HashSet<int> Weeks = [];
        internal long First = long.MaxValue, Last = long.MinValue, Count;
    }
}
