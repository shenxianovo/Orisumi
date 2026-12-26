using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Android;
using Orisumi.Core;

namespace Orisumi.Phone;

internal sealed record UsageEntry(long Time, string Type, string PackageName, string Activity, long ObservedAt);
internal sealed record Interruption(long From, long End, string Reason);
internal sealed record UsageTimeline(bool Paused, long? LastRead, UsageEntry[] Events, Interruption[] Interruptions)
{
    internal static UsageTimeline Read(Store store, long begin, long end)
    {
        // A received copy never supplies this device's cursor or its pause switch.
        if (store.ReadSegmentStreamId("facts", "android") is not string stream) return new(false, null, [], []);
        var events = new List<UsageEntry>();
        var gaps = new List<Interruption>();
        var segments = store.LatestSegments("facts", "android", stream);
        (bool Paused, long? LastRead) status = default;
        foreach (var (path, file) in segments.Reverse())
        {
            using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadOnly);
            SegmentContract.Check(db, path);
            if (file == segments[^1].File) status = AndroidCollector.Status(db);
            using var cmd = db.CreateCommand();
            cmd.Parameters.AddWithValue("$begin", begin);
            cmd.Parameters.AddWithValue("$end", end);
            cmd.CommandText = """
                SELECT occurred_at,type,package_name,activity,at FROM usage
                WHERE occurred_at >= $begin AND occurred_at < $end ORDER BY seq DESC
                """;
            using (var rows = cmd.ExecuteReader())
                while (rows.Read()) events.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2),
                    rows.GetString(3), rows.GetInt64(4)));
            cmd.CommandText = """
                SELECT start_at,end_at,evidence FROM _coverage WHERE scope='usage' AND mode='replay' AND evidence!='complete'
                AND end_at > $begin AND start_at < $end ORDER BY seq DESC
                """;
            using var interruptions = cmd.ExecuteReader();
            while (interruptions.Read())
                gaps.Add(new(interruptions.GetInt64(0), interruptions.GetInt64(1), interruptions.GetString(2) switch
                {
                    "clock_rollback" => "系统时间回拨",
                    "retention_uncertain" => "超过一天没读取，系统留下的记录可能不全",
                    _ => "暂停了采集或没有授权"
                }));
        }
        return new(status.Paused, status.LastRead, [.. events.OrderByDescending(e => e.Time)], [.. gaps]);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(UsageTimeline))]
internal partial class TimelineJson : JsonSerializerContext;
