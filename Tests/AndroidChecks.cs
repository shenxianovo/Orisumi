#!/usr/bin/env dotnet
#:project ../Collectors/Android/Orisumi.Collectors.Android.csproj
#:include ../Host/Platforms/Android/UsageTimeline.cs
#:property PublishAot=false

using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Android;
using Orisumi.Core;
using Orisumi.Phone;

var temp = Directory.CreateTempSubdirectory("orisumi-android-");
try
{
    var store = Instance.Create(temp.FullName, "dev").Store;
    const long midnight = 1_800_000_000_000;
    var a = new UsageSample(midnight, "RESUMED", "a", "a.Main");
    var history = new List<UsageSample> { a with { Time = midnight - 100 }, a with { Time = midnight - 1 }, a, a,
        a with { Type = "PAUSED" }, a with { Time = midnight + 1, PackageName = "b" } };
    var names = new Dictionary<string, string?> { ["a"] = "应用甲", ["b"] = null };
    int[] uncaptured = [];
    var (zone, boot) = ("Asia/Tokyo", midnight - 3_600_000);
    UsageBatch Batch(IEnumerable<UsageSample> events)
    {
        var rows = events.ToArray();
        return new(rows, uncaptured, rows.Select(e => e.PackageName).Where(p => p != "").Distinct().ToDictionary(p => p, p => names[p]));
    }
    bool Read(long offset, bool? pause = null, bool allowed = true) =>
        AndroidCollector.Capture(store, midnight + offset, allowed, pause,
            new(midnight + offset, (midnight + offset - boot) * 1_000_000, zone),
            (from, end) => Batch(history.Where(e => e.Time >= from && e.Time < end)));
    UsageTimeline Day() => UsageTimeline.Read(store, midnight, midnight + 86_400_000);
    Read(-2);
    Read(2);
    var path = store.LatestSegments("facts", "android", store.ReadSegmentStreamId("facts", "android")!).Single().Path;
    Check(UsageTimeline.Read(store, midnight - 200, midnight).Events.Length == 1 && Day().Events.Length == 4,
        "permission boundary and midnight");
    history.Add(a with { Time = midnight + 1, Type = "SCREEN_OFF", PackageName = "", Activity = "" });
    Read(3);
    Read(4);
    Check(Day().Events.Select(e => e.Type).SequenceEqual(["SCREEN_OFF", "RESUMED", "PAUSED", "RESUMED", "RESUMED"]),
        "late arrival and multiplicity");
    Check(store.FactStreams("android").Count() == 1, "same stream across restarts");
    var next = a with { Time = midnight + 5 };
    history.Add(next);
    history.Add(next with { Time = midnight + 6 });
    Sql($"CREATE TRIGGER fail BEFORE INSERT ON usage WHEN NEW.occurred_at={midnight + 6} BEGIN SELECT RAISE(ABORT,'abort'); END");
    var lastRead = Day().LastRead;
    try { Read(8); throw new Exception("expected failure"); }
    catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
    Sql("DROP TRIGGER fail");
    Check(Day().LastRead == lastRead && Day().Events.Length == 5, "transaction rollback");
    Read(9);
    Check(Day().Events.Length == 7, "retry");
    using (var rollover = new SegmentStreamWriter(store.Root, AndroidSchema.Schema, "next-month",
        clockUtcMs: () => DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds()))
        Check(rollover.CurrentPath != path, "month rollover");
    Read(10);
    Check(Day().Events.Length == 7, "overlap deduplication and timeline across segments");
    history.AddRange(Enumerable.Range(10, 10).Select(i => a with { Time = midnight + i }));
    Check(Read(11, true) && Read(13), "paused after process restart");
    Read(14, false);
    Read(16);
    Read(17, allowed: false);
    Read(19);
    Read(20);
    Check(Day().Events.Take(4).Select(e => e.Time - midnight).SequenceEqual([19L, 15L, 14L, 10L])
        && Day().Interruptions.Length == 2, "pause and permission loss");
    Read(25);
    Read(22);
    Read(30);
    Check(Day().Interruptions.Length == 2, "small clock correction");
    Read(1);
    Check(Day().Interruptions[0].Reason == "系统时间回拨", "clock reset");
    try { AndroidCollector.Capture(store, midnight + 40, true, true, new(midnight + 40, 0, zone), (_, _) => throw new IOException()); }
    catch (IOException) { }
    Check(Day().Paused, "failed final read cannot undo pause");
    Check(store.LatestSegments("facts", "android", store.ReadSegmentStreamId("facts", "android")!)
        .All(s => SegmentChecker.Check(s.Path).Valid), "standard segment contract");

    // Two hours of scheduled reads, each in a process of its own.
    var quiet = Instance.Create(Path.Combine(temp.FullName, "quiet"), "dev").Store;
    var broken = false;
    void Job(int minutes, bool allowed = true, bool? pause = null) => AndroidCollector.Capture(quiet, midnight + minutes * 60_000L, allowed, pause,
        new(midnight + minutes * 60_000L, (midnight + minutes * 60_000L - boot) * 1_000_000, zone),
        (from, end) => broken ? throw new IOException() : Batch(history.Where(e => e.Time >= from && e.Time < end)));
    void Update(int run)
    {
        using var older = DatabaseSnapshot.Open(quiet.LatestSegments("facts", "android", quiet.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadWrite);
        using var cmd = older.CreateCommand();
        cmd.Execute("UPDATE _runs SET collector_version='older' WHERE run=$p0", run);
    }
    string[] Rows(string sql)
    {
        using var db = DatabaseSnapshot.Open(quiet.LatestSegments("facts", "android", quiet.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var rows = cmd.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(string.Join('|', Enumerable.Range(0, rows.FieldCount).Select(i => rows.IsDBNull(i) ? "" : rows.GetValue(i).ToString())));
        return [.. result];
    }
    history.Clear();
    for (var minute = 0; minute <= 120; minute += 15) Job(minute);
    Check(Rows($"SELECT run,(confirmed_until_at-{midnight})/60000,stopped_at FROM _runs").SequenceEqual(["1|120|"]),
        "separate reads extend one run without any event");
    Check(Rows("SELECT name,available FROM channel").SequenceEqual(["usage|1"]) && Rows("SELECT * FROM _coverage").Length == 0, "one continuous channel");
    Check(Rows("SELECT time_zone FROM system").SequenceEqual(["Asia/Tokyo"]) && Rows("SELECT event_kind FROM clock").SequenceEqual(["snapshot"]),
        "unchanged zone and clock are recorded once");

    history.AddRange([a with { Time = midnight + 121 * 60_000 }, a with { Time = midnight + 122 * 60_000, PackageName = "b" }]);
    (zone, boot, uncaptured) = ("Asia/Shanghai", boot + 2000, [24, 99]);
    Job(135);
    boot += 500;
    Job(150);
    Check(Rows("SELECT key,name,unknown FROM app ORDER BY key").SequenceEqual(["a|应用甲|", "b||name"]), "app names, and one that cannot be read");
    Check(Rows("SELECT time_zone FROM system").SequenceEqual(["Asia/Tokyo", "Asia/Shanghai"])
        && Rows("SELECT event_kind FROM clock").SequenceEqual(["snapshot", "changed"]), "zone and clock changes, without small adjustments");
    Check(Rows("SELECT json_extract(detail,'$.fp') FROM _coverage WHERE evidence='unknown_variant'").SequenceEqual(["android:variant:type=code_99"]),
        "undeclared event type leaves one signal");
    history.Add(a with { Time = midnight + 151 * 60_000 });
    names["a"] = "应用甲新名";
    Job(165);
    Check(Rows("SELECT name FROM app WHERE key='a'").SequenceEqual(["应用甲", "应用甲新名"]), "renamed app");

    Job(180, pause: true);
    Job(195);
    Job(210, pause: false);
    Check(Rows($"SELECT run,stop_reason,(confirmed_until_at-{midnight})/60000 FROM _runs").SequenceEqual(["1|completed|180", "2||210"])
        && Rows($"SELECT evidence,(start_at-{midnight})/60000,(end_at-{midnight})/60000 FROM _coverage WHERE mode='replay'").SequenceEqual(["interrupted|180|210"])
        && Rows("SELECT time_zone FROM system WHERE run=2").SequenceEqual(["Asia/Shanghai"]), "a pause ends the run and the next one starts with its own baseline");

    Update(2);
    Job(225);
    Check(Rows($"SELECT run,(confirmed_until_at-{midnight})/60000,(stopped_at-{midnight})/60000 FROM _runs WHERE run>1").SequenceEqual(["2|210|210", "3|225|"])
        && Rows($"SELECT evidence,(start_at-{midnight})/60000,(end_at-{midnight})/60000 FROM _coverage WHERE run=3").SequenceEqual(["complete|210|225"]),
        "an update starts another run and the log covers the time between them");

    Update(3);
    broken = true;
    foreach (var minutes in (int[])[240, 255])
        try { Job(minutes); throw new Exception("expected failure"); }
        catch (IOException) { }
    broken = false;
    Job(270);
    Job(285);
    Check(Rows($"SELECT run,(confirmed_until_at-{midnight})/60000 FROM _runs WHERE run>3").SequenceEqual(["4|285"])
        && Rows($"SELECT evidence,(start_at-{midnight})/60000,(end_at-{midnight})/60000 FROM _coverage WHERE run=4 AND mode='replay'").SequenceEqual(["complete|225|270"])
        && Rows("SELECT name,available FROM channel WHERE run=4").SequenceEqual(["usage|1"]) && Rows("SELECT time_zone FROM system WHERE run=4").SequenceEqual(["Asia/Shanghai"])
        && Rows("SELECT event_kind FROM clock WHERE run=4").SequenceEqual(["snapshot"]), "a run whose first reads failed starts with the first one that works");
    Check(SegmentChecker.Check(quiet.LatestSegments("facts", "android", quiet.ReadSegmentStreamId("facts", "android")!)[^1].Path).Valid, "contract after resumed runs");
    Console.WriteLine("PASS: Android replay, authorization, rollback, restart, clock changes, timeline and v6 contract");

    void Sql(string text)
    {
        using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadWrite);
        using var cmd = db.CreateCommand();
        cmd.Execute(text);
    }
}
finally
{
    foreach (var file in temp.EnumerateFiles("*.sqlite", SearchOption.AllDirectories)) file.IsReadOnly = false;
    temp.Delete(true);
}

static void Check(bool valid, string message)
{
    if (!valid) throw new Exception(message);
}
