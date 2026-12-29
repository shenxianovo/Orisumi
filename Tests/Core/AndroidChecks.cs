using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Collectors.Android;
using Orisumi.Core;
using Orisumi.Phone;
using Orisumi.Query;

internal static class AndroidChecks
{
    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("orisumi-android-");
        try
        {
            MissingPrefix(new Store(Path.Combine(temp.FullName, "missing")), uncertain: false);
            MissingPrefix(new Store(Path.Combine(temp.FullName, "retention")), uncertain: true);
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
                    (from, end) => Batch(history.Where(e => e.Time >= from && e.Time < end)), _ => null);
            PhoneDay Day(long now = 40) => PhoneDay.Read(store, midnight, midnight + 86_400_000, midnight + now);
            (long Time, string Type)[] Events(long from = midnight) => [.. SegmentRows.Read(FactStream.Read(store, "android").Single().Paths,
                "SELECT occurred_at,type FROM usage WHERE occurred_at >= $from AND occurred_at < $to ORDER BY seq DESC", from, from + 86_400_000)
                .Select(row => (row.GetInt64(0), row.GetString(1))).OrderByDescending(row => row.Item1)];
            Read(-2);
            Read(2);
            var path = store.LatestSegments("facts", "android", store.ReadSegmentStreamId("facts", "android")!).Single().Path;
            Check(Events(midnight - 200).Count(e => e.Time < midnight) == 1 && Events().Length == 4,
                "permission boundary and midnight");
            history.Add(a with { Time = midnight + 1, Type = "SCREEN_OFF", PackageName = "", Activity = "" });
            Read(3);
            Read(4);
            Check(Events().Select(e => e.Type).SequenceEqual(["SCREEN_OFF", "RESUMED", "PAUSED", "RESUMED", "RESUMED"]),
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
            Check(Day().LastRead == lastRead && Events().Length == 5, "transaction rollback");
            Read(9);
            Check(Events().Length == 7, "retry");
            using (var rollover = new SegmentStreamWriter(store.Root, AndroidSchema.Schema, "next-month",
                clockUtcMs: () => DateTimeOffset.UtcNow.AddMonths(1).ToUnixTimeMilliseconds()))
                Check(rollover.CurrentPath != path, "month rollover");
            Read(10);
            Check(Events().Length == 7, "overlap deduplication and timeline across segments");
            history.AddRange(Enumerable.Range(10, 10).Select(i => a with { Time = midnight + i }));
            Check(Read(11, true) && Read(13), "paused after process restart");
            Read(14, false);
            Read(16);
            Read(17, allowed: false);
            Read(19);
            Read(20);
            Check(Events().Take(4).Select(e => e.Time - midnight).SequenceEqual([19L, 15L, 14L, 10L])
                && Day().Gaps.Select(gap => (gap.From - midnight, gap.End - midnight, gap.Reason)).SequenceEqual([(11L, 14L, "interrupted"), (16, 19, "interrupted")]),
                "pause and permission loss");
            Read(25);
            Read(22);
            Read(30);
            Check(Day().Gaps.Length == 2, "small clock correction");
            Read(1);
            Check(SegmentRows.Read(FactStream.Read(store, "android").Single().Paths, "SELECT 1 FROM _coverage WHERE evidence='clock_rollback'").Count() == 1 && Day().Gaps.Length == 0,
                "clock reset: the same hours are read again");
            try { AndroidCollector.Capture(store, midnight + 40, true, true, new(midnight + 40, 0, zone), (_, _) => throw new IOException(), _ => null); }
            catch (IOException) { }
            Check(Day().Paused, "failed final read cannot undo pause");
            Check(store.LatestSegments("facts", "android", store.ReadSegmentStreamId("facts", "android")!)
                .All(s => SegmentChecker.Check(s.Path).Valid), "standard segment contract");

            // Two hours of scheduled reads, each in a process of its own.
            var quiet = Instance.Create(Path.Combine(temp.FullName, "quiet"), "dev").Store;
            var broken = false;
            void Job(int minutes, bool allowed = true, bool? pause = null) => AndroidCollector.Capture(quiet, midnight + minutes * 60_000L, allowed, pause,
                new(midnight + minutes * 60_000L, (midnight + minutes * 60_000L - boot) * 1_000_000, zone),
                (from, end) => broken ? throw new IOException() : Batch(history.Where(e => e.Time >= from && e.Time < end)), _ => null);
            void Update(int run)
            {
                using var older = DatabaseSnapshot.Open(quiet.LatestSegments("facts", "android", quiet.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadWrite);
                using var cmd = older.CreateCommand();
                cmd.Execute("UPDATE _runs SET collector_identity='older' WHERE run=$p0", run);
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

            var day = PhoneDay.Read(quiet, midnight, midnight + 86_400_000, midnight + 165 * 60_000);
            Check(day.Uses.Select(use => ((use.From - midnight) / 60_000, (use.End - midnight) / 60_000, use.App)).SequenceEqual([(0L, 121L, ""), (121, 122, "a"), (122, 151, "b"), (151, 165, "a")]) &&
                day is { UsedMs: 165 * 60_000, Switches: 3, Taps: null, Gaps.Length: 0, Paused: false }, "which app was in front, until the last read");
            Job(180, pause: true);
            Job(195);
            PhoneDay Until(int minute) => PhoneDay.Read(quiet, midnight - 60_000, midnight + 86_400_000, midnight + minute * 60_000);
            Check(Until(195) is { Paused: true } off && off.Gaps.Select(gap => ((gap.From - midnight) / 60_000, (gap.End - midnight) / 60_000, gap.Reason))
                .SequenceEqual([(-1L, 0L, "none"), (180, 195, "interrupted")]), "before capture began and since it paused");
            (long, long, string)[] Between(int from, int to, int now) => [.. PhoneDay.Read(quiet, midnight + from * 60_000L, midnight + to * 60_000L, midnight + now * 60_000L)
                .Gaps.Select(gap => ((gap.From - midnight) / 60_000, (gap.End - midnight) / 60_000, gap.Reason))];
            Check(Between(170, 190, 205).SequenceEqual([(180L, 190L, "interrupted")]), "a day that ended while paused");
            Job(210, pause: false);
            Check(Between(170, 400, 212).SequenceEqual([(180L, 210L, "interrupted")]), "a pause that has just ended, before the next read");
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

            // The touch reader keeps its lines until they are stored, and outlives the app. Times are minutes, IDs count up.
            var pressed = Instance.Create(Path.Combine(temp.FullName, "touch"), "dev").Store;
            var (spool, id, watching, reachable, batch) = (new List<TouchLine>(), 0L, false, true, 2000);
            double? confirmed = null;
            const long minuteMs = 60_000;
            void Line(string kind, double minute, int? finger = null, double? x = null, int? width = null) => spool.Add(new(++id, kind,
                midnight + (long)(minute * minuteMs), finger, finger == null ? null : 1, x, x, x == null ? null : 80, x + 1, x + 1, width, width * 2, null));
            void Start(double minute) { watching = true; Line("start", minute); }
            void End(double minute) { Line("stop", minute); watching = false; }
            void Touches(double minute, bool? pause = null, string? fail = null, bool allowed = true) => AndroidCollector.Capture(pressed, midnight + (long)(minute * minuteMs), allowed, pause,
                new(midnight + (long)(minute * minuteMs), (midnight + (long)(minute * minuteMs) - boot) * 1_000_000, zone), (_, _) => Batch([]), after =>
                {
                    if (!reachable) return null;
                    spool.RemoveAll(l => l.Id <= after);
                    if (fail != null) SqlAt(pressed, $"CREATE TRIGGER IF NOT EXISTS fail BEFORE INSERT ON touch_press BEGIN SELECT RAISE(ABORT,'{fail}'); END");
                    var lines = spool.Take(batch).ToList();
                    if (watching && spool.Count <= batch) lines.Add(new(0, "alive", midnight + (long)(minute * minuteMs), null, null, null, null, null, null, null, null, null, null));
                    return [.. lines];
                }, () => confirmed is double at ? midnight + (long)(at * minuteMs) : long.MaxValue);
            string[] Stored(string sql)
            {
                using var db = DatabaseSnapshot.Open(pressed.LatestSegments("facts", "android", pressed.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadOnly);
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                using var rows = cmd.ExecuteReader();
                var result = new List<string>();
                while (rows.Read()) result.Add(string.Join('|', Enumerable.Range(0, rows.FieldCount).Select(i => rows.IsDBNull(i) ? "" : rows.GetValue(i).ToString())));
                return [.. result];
            }
            long? Taps(double from, double to)
            {
                var range = new QueryRange(TimeZoneInfo.Utc, midnight + (long)(from * minuteMs), midnight + (long)(to * minuteMs));
                var taps = AndroidStream.CountTaps(FactStream.Read(pressed, "android").Single(), range);
                Check(taps == PhoneDay.Read(pressed, range.From, range.To, range.To).Taps, "phone and shared touch counts agree");
                return taps;
            }
            string[] Channel() => Stored($"SELECT available,(at-{midnight})/{minuteMs},coalesce(reason,'') FROM channel WHERE name='touch' ORDER BY seq");
            string[] Presses() => Stored($"SELECT (at-{midnight})/{minuteMs},finger,x FROM touch_press ORDER BY seq");

            Touches(0);
            Check(Channel().Length == 0 && Taps(0, 1) == null, "no channel before a reader has run");
            Start(1);
            Line("screen", 1, width: 1220);
            Line("press", 2, 0, 10);
            Line("press", 2, 1, 20);
            Touches(15);
            Check(Presses().SequenceEqual(["2|0|10", "2|1|20"]) && Channel().SequenceEqual(["1|1|"])
                && Stored("SELECT held_ms,up_x,rotation FROM touch_press WHERE finger=0").SequenceEqual(["80|11|1"])
                && Stored("SELECT screen_width,screen_height FROM system WHERE screen_width IS NOT NULL").SequenceEqual(["1220|2440"]), "two fingers at once, and the screen");
            Line("press", 16, 0, 30);
            try { Touches(20, fail: "abort"); throw new Exception("expected failure"); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
            SqlAt(pressed, "DROP TRIGGER fail");
            Touches(21);
            Touches(22);
            Check(Presses().SequenceEqual(["2|0|10", "2|1|20", "16|0|30"]) && spool.Count == 0, "a failed write loses and repeats nothing");
            batch = 2;
            foreach (var x in (int[])[1, 2, 3, 4, 5]) Line("press", 23, 0, x);
            Touches(30);
            Check(Presses().Length == 8, "more lines than one answer holds");
            reachable = false;
            Touches(45);
            Check(Channel().SequenceEqual(["1|1|", "0|30|reader_lost"]), "an unreachable reader is only sure of its last answer");
            reachable = true;
            Line("press", 44, 0, 6);
            Touches(60);
            Check(Channel().SequenceEqual(["1|1|", "0|30|reader_lost", "1|30|"]) && Presses().Length == 9, "it was watching all along");
            // The phone restarts at some time after the last touch.
            Line("press", 62, 0, 7);
            Start(70);
            Touches(75);
            Check((Taps(2, 3), Taps(3, 10), Taps(63, 69), Taps(71, 74)) == (2, 0, null, 0), "no taps, or nobody to see them");
            Check(Channel()[3..].SequenceEqual(["0|62|reader_lost", "1|70|"]), "a new reader leaves a gap since the last sign of the old one");
            Line("press", 79, 0, 7.5);
            // The worker handles the pause after the user has already confirmed it.
            spool[^1] = spool[^1] with { Held = minuteMs + 1 };
            Line("press", 80, 0, 8);
            Line("press", 81, 0, 9);
            End(82);
            Touches(80, pause: true);
            Check(Channel()[^1] == "0|80|stopped" && Presses()[^1] == "79|0|7.5", "a pause stores what came before it");
            Check(Stored("SELECT held_ms,up_x,up_y FROM touch_press WHERE x=7.5").SequenceEqual(["||"]), "no lift after a pause");
            // Confirmed while a read is still under way, a pause holds for that read too.
            watching = true;
            Touches(83, pause: false);
            Line("press", 83.5, 0, 8.1);
            spool[^1] = spool[^1] with { Held = minuteMs };
            Line("press", 84.5, 0, 8.2);
            confirmed = 84;
            Touches(84.6);
            confirmed = null;
            Touches(84, pause: true);
            Check(Presses()[^1] == "83|0|8.1" && Stored("SELECT held_ms FROM touch_press WHERE x=8.1").SequenceEqual([""]) && Channel()[^1] == "0|83|reader_lost",
                "a pause confirmed during a read");
            // Not reached by the pause, a reader goes on writing.
            watching = true;
            Line("press", 85, 0, 8);
            Touches(90, pause: false);
            Line("press", 91, 0, 9);
            Touches(95);
            Check(Presses()[^1] == "91|0|9" && Presses().Length == 13 && Channel()[^1] == "1|90|", "nothing of a pause is stored");
            SqlAt(pressed, "UPDATE _runs SET collector_identity='older'");
            Touches(100);
            Check(Stored("SELECT count(DISTINCT run) FROM channel WHERE name='touch' AND available=1").SequenceEqual(["4"]) && Channel()[^1] == "1|95|", "the reader outlives an update");
            Touches(50);
            Line("press", 52, 0, 10);
            Touches(55);
            Check(Channel()[^1] == "1|50|" && Presses()[^1] == "52|0|10", "the clock set back");
            Line("press", 56, 0, 11);
            try { Touches(57, fail: "abort", allowed: false); throw new Exception("expected failure"); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
            SqlAt(pressed, "DROP TRIGGER fail");
            Check(Stored("SELECT reason FROM channel WHERE name<>'touch' ORDER BY seq DESC LIMIT 1").SequenceEqual(["permission_denied"]), "a revocation whose last write failed");
            Line("screen", 60, width: 640);
            Touches(100);
            Check(Channel()[^1] == "1|100|" && !Stored("SELECT screen_width FROM system").Contains("640"),
                "a failed final read does not extend the new touch channel across revoked access");
            Check(SegmentChecker.Check(pressed.LatestSegments("facts", "android", pressed.ReadSegmentStreamId("facts", "android")!)[^1].Path).Valid, "contract with touches");
            SqlAt(pressed, $"UPDATE _segment SET contract_version={SegmentContract.Version - 1}");
            try { PhoneDay.Read(pressed, midnight, midnight + 86_400_000, midnight + 200); throw new Exception("old contract accepted by timeline"); }
            catch (MigrationRequiredException) { }
            try { Touches(105, allowed: false); throw new Exception("old contract accepted while idle"); }
            catch (MigrationRequiredException) { }
            Console.WriteLine("PASS: Android replay, authorization, rollback, restart, clock changes, touches, timeline and contract");

            void SqlAt(Store target, string text)
            {
                using var db = DatabaseSnapshot.Open(target.LatestSegments("facts", "android", target.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadWrite);
                using var cmd = db.CreateCommand();
                cmd.Execute(text);
            }

            void Sql(string text)
            {
                using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadWrite);
                using var cmd = db.CreateCommand();
                cmd.Execute(text);
            }
        }
        finally { DeleteFixture(temp); }
    }

    private static void MissingPrefix(Store store, bool uncertain)
    {
        var boundary = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var last = boundary - (uncertain ? 2 * 86_400_000 : 20);
        var clock = last - 80;
        using var writer = new SegmentStreamWriter(store.Root, AndroidSchema.Schema, "test", clockUtcMs: () => clock);
        writer.Run(round =>
        {
            round.WriteChannel(clock, "usage", 1, "replay");
            round.WriteChannel(clock, "touch", 1, "notify");
            return Usage(round, clock + 10, "SCREEN_OFF");
        }, observedThrough: last);
        clock = boundary;
        writer.Run(round => Usage(round, boundary + 10, "RESUMED"), observedThrough: boundary + 30);
        var stream = FactStream.Read(store, "android").Single();
        var tail = stream with { Paths = [stream.Paths[1]] };
        Check(States().SequenceEqual([(0L, 30L, "active")]), "carried usage channel cannot infer activity inside a missing segment");
        Check(AndroidStream.CountTaps(tail, new(TimeZoneInfo.Utc, boundary - 100, boundary)) == null &&
            AndroidStream.CountTaps(tail, new(TimeZoneInfo.Utc, boundary, boundary + 30)) == 0,
            "carried touch channel establishes coverage from the new segment only");
        writer.Run(round =>
        {
            round.WriteCoverage("usage", "replay", last, boundary, uncertain ? "retention_uncertain" : "complete");
            return Usage(round, boundary - 10, "SCREEN_ON");
        }, observedThrough: boundary + 30);
        if (uncertain)
            Check(States().SequenceEqual([(-10L, 30L, "active")]),
                "a long replay after a missing segment proves coverage from the first retained event");
        else
            Check(States().SequenceEqual([(-20L, -10L, "screen_off"), (-10L, 30L, "active")]),
                "complete replay restores only the covered prefix");

        long Usage(SegmentRound round, long at, string type) => round.WriteEvent("usage", clock, new Dictionary<string, object?>
        {
            ["occurred_at"] = at, ["type"] = type, ["package_name"] = "a", ["activity"] = "a.Main", ["occurrence"] = 1
        }, eventAtUtcMs: at);

        (long, long, string)[] States()
        {
            var states = new List<Interval<PresenceState>>();
            new AndroidStream(new(TimeZoneInfo.Utc, boundary - 100, boundary + 30), states.Add, _ => { }).Read(tail);
            return [.. states.Select(s => (s.Start - boundary, s.End - boundary, s.Value.Name))];
        }
    }
}
