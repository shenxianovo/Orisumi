using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.MacOS;

public static class ActivityTimeline
{
    public static async Task Write(string store, DateTimeOffset from, DateTimeOffset to, TextWriter output)
    {
        var layout = new Store(store);
        var pointer = layout.SegmentPointerFile("facts", "macos");
        if (!File.Exists(pointer)) throw new FileNotFoundException($"no macOS activity stream in {layout.Root}");
        using var identity = JsonDocument.Parse(await File.ReadAllBytesAsync(pointer));
        var stream = identity.RootElement.GetProperty("streamId").GetString()!;
        var start = MillisecondCeiling(from);
        var end = MillisecondCeiling(to);
        var paths = SegmentFolder.SelectSegments(layout.StreamDirectory("facts", "macos", stream), start, end);
        var context = SegmentFolder.LoadStreamContext(paths, start, end);
        var rows = new List<TimelineRow>();
        var runEvents = new HashSet<(long Run, string Kind)>();
        var zones = new Dictionary<long, List<(long At, long Seq, string? Zone)>>();
        foreach (var path in paths)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT run,at,seq,time_zone FROM system
                WHERE time_zone IS NOT NULL OR instr(','||unknown||',', ',time_zone,')>0 ORDER BY seq
                """;
            using (var zone = cmd.ExecuteReader())
                while (zone.Read())
                {
                    var run = zone.GetInt64(0);
                    if (!zones.TryGetValue(run, out var list)) zones[run] = list = [];
                    list.Add((zone.GetInt64(1), zone.GetInt64(2), zone.IsDBNull(3) ? null : zone.GetString(3)));
                }

            cmd.CommandText = """
                WITH events(at,run,seq,source,kind,app,title,state,idle,permission) AS (
                  SELECT at,run,seq,'foreground_app',via,process,NULL,NULL,NULL,NULL FROM focus
                    WHERE op='set' AND process IS NOT NULL
                  UNION ALL SELECT at,run,seq,'app_lifecycle',via,key,NULL,NULL,NULL,NULL FROM process
                    WHERE op<>'carry' AND via IN ('appeared','disappeared')
                  UNION ALL SELECT at,run,seq,'power',via,NULL,NULL,NULL,NULL,NULL FROM system
                    WHERE op='set' AND asleep IS NOT NULL
                  UNION ALL SELECT at,run,seq,'session',via,NULL,NULL,NULL,NULL,NULL FROM system
                    WHERE op='set' AND user_active IS NOT NULL
                  UNION ALL SELECT at,run,seq,'screen_lock',via,NULL,NULL,CASE locked WHEN 1 THEN 'locked' WHEN 0 THEN 'unlocked' END,NULL,NULL
                    FROM system WHERE op='set' AND (locked IS NOT NULL OR unknown='locked')
                  UNION ALL SELECT at,run,seq,'display_sleep',via,NULL,NULL,CASE display_asleep WHEN 1 THEN 'asleep' WHEN 0 THEN 'awake' END,NULL,NULL
                    FROM system WHERE op='set' AND (display_asleep IS NOT NULL OR unknown='display_asleep')
                  UNION ALL SELECT at,run,seq,'afk',via,NULL,NULL,afk_state,idle_ms,NULL FROM system
                    WHERE op='set' AND (afk_state IS NOT NULL OR instr(unknown,'afk_state')>0)
                  UNION ALL SELECT at,run,seq,'focused_window',via,
                    (SELECT p.process FROM window p WHERE p.key=w.key AND p.seq<=w.seq AND p.process IS NOT NULL ORDER BY seq DESC LIMIT 1),
                    title,NULL,NULL,NULL FROM window w WHERE op='set'
                  UNION ALL SELECT at,run,seq,'focused_window',via,NULL,NULL,NULL,NULL,NULL FROM focus
                    WHERE op='set' AND (window='' OR unknown='window')
                  UNION ALL SELECT start_at,run,seq,'capture_permission',evidence,NULL,NULL,NULL,NULL,scope
                    FROM _coverage WHERE mode='permission'
                  UNION ALL SELECT started_at,run,NULL,'capture_run','started',NULL,NULL,NULL,NULL,NULL FROM _runs
                  UNION ALL SELECT stopped_at,run,NULL,'capture_run','stopped',NULL,NULL,NULL,NULL,NULL FROM _runs
                )
                SELECT e.at,e.run,e.seq,e.source,e.kind,p.pid,p.app_id,p.app_name,e.title,e.state,e.idle,e.permission
                FROM events e LEFT JOIN process p ON p.seq=(SELECT pp.seq FROM process pp
                  WHERE pp.key=e.app AND pp.pid IS NOT NULL AND (pp.seq<=e.seq OR pp.op='carry') ORDER BY pp.seq DESC LIMIT 1)
                WHERE e.at >= $from AND e.at < $to
                """;
            cmd.Parameters.AddWithValue("$from", start);
            cmd.Parameters.AddWithValue("$to", end);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var run = reader.GetInt64(1);
                var source = reader.GetString(3);
                var kind = reader.GetString(4);
                if (source == "capture_run" && !runEvents.Add((run, kind))) continue;
                string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
                rows.Add(new(reader.GetInt64(0), run, reader.IsDBNull(2) ? null : reader.GetInt64(2), source, kind,
                    reader.IsDBNull(5) ? null : reader.GetInt32(5), source == "focused_window" ? null : Text(6),
                    source == "focused_window" ? null : Text(7), Text(8), Text(9), reader.IsDBNull(10) ? null : reader.GetInt64(10), Text(11)));
            }
        }
        foreach (var channel in context.Channels.Where(c => c.At >= start && c.At < end && c.Available.HasValue))
            rows.Add(new(channel.At, channel.Run, channel.Seq, "capture_channel:" + channel.Name, channel.Reason ?? "",
                null, null, null, null, channel.Available == 1 ? "available" : "unavailable", null, null));
        if (rows.Count == 0) output.WriteLine("No activity recorded in this time range.");
        foreach (var row in rows.OrderBy(r => r.ObservedAtUtcMs).ThenBy(r => r.RunId)
                     .ThenBy(r => r.RunSequence ?? (r.EventKind == "started" ? long.MinValue : long.MaxValue)))
        {
            var order = row.RunSequence ?? (row.EventKind == "started" ? long.MinValue : long.MaxValue);
            var zoneId = zones.GetValueOrDefault(row.RunId)?.Where(z => (z.At, z.Seq).CompareTo((row.ObservedAtUtcMs, order)) <= 0)
                .OrderBy(z => z.At).ThenBy(z => z.Seq).LastOrDefault().Zone;
            var observedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.ObservedAtUtcMs);
            if (zoneId is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var timeZone))
                observedAt = TimeZoneInfo.ConvertTime(observedAt, timeZone);
            var reference = row.RunSequence is long sequence ? $"{row.RunId}/{sequence}" : row.RunId.ToString(CultureInfo.InvariantCulture);
            var details = new List<string>();
            if (row.AppName is { Length: > 0 } appName)
                details.Add(OneLine(appName));
            if (row.BundleId is { Length: > 0 } bundleId)
                details.Add(OneLine(bundleId));
            if (row.Pid is int pid)
                details.Add($"pid={pid}");
            if (row.WindowTitle is { Length: > 0 } windowTitle)
                details.Add(OneLine(windowTitle));
            if (row.State is { Length: > 0 } state)
                details.Add($"state={OneLine(state)}");
            if (row.IdleMs is long idleMs)
                details.Add($"idle_ms={idleMs.ToString(CultureInfo.InvariantCulture)}");
            if (row.Permission is { Length: > 0 } permission)
                details.Add($"permission={OneLine(permission)}");
            var detail = details.Count == 0 ? "" : $"  {string.Join(", ", details)}";
            output.WriteLine($"{observedAt.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)}  {row.Source}  {row.EventKind}{detail}  [{reference}]");
        }
    }

    private static long MillisecondCeiling(DateTimeOffset timestamp) =>
        timestamp.ToUnixTimeMilliseconds() + (timestamp.UtcTicks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);

    private static string OneLine(string value) =>
        string.Concat(value.Select(character => char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character));

    private sealed record TimelineRow(
        long ObservedAtUtcMs, long RunId, long? RunSequence, string Source, string EventKind,
        int? Pid, string? BundleId, string? AppName, string? WindowTitle, string? State, long? IdleMs,
        string? Permission);
}
