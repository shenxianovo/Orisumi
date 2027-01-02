using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Cli;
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
            MediaPlaybackUsage(new Store(Path.Combine(temp.FullName, "media-usage")));
            Recovery(Instance.Create(Path.Combine(temp.FullName, "recovery"), "dev").Store);
            Notifications(Instance.Create(Path.Combine(temp.FullName, "notifications"), "dev").Store);
            Sensors(Instance.Create(Path.Combine(temp.FullName, "sensors"), "dev").Store);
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
            (zone, boot, uncaptured) = ("Asia/Shanghai", boot + 2000, [10, 12, 19, 20, 24, 99]);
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
            Console.WriteLine("PASS: Android replay, authorization, rollback, restart, clock changes, touches, location, Wi-Fi, notifications, media sessions, timeline and contract");

            void Sql(string text)
            {
                using var db = DatabaseSnapshot.Open(path, SqliteOpenMode.ReadWrite);
                using var cmd = db.CreateCommand();
                cmd.Execute(text);
            }
        }
        finally { DeleteFixture(temp); }
    }

    private static void SqlAt(Store target, string text)
    {
        using var db = DatabaseSnapshot.Open(target.LatestSegments("facts", "android", target.ReadSegmentStreamId("facts", "android")!)[^1].Path, SqliteOpenMode.ReadWrite);
        using var cmd = db.CreateCommand();
        cmd.Execute(text);
    }

    private static void Recovery(Store store)
    {
        const long start = 1_800_000_000_000;
        var song = new MediaSession("player/1", "player", "playing", 1.5, 100, "Song", "Band", "Live", 60000);
        var playing = new NotificationBatch("connected", [], "connected", [song]);
        var denied = new UsageSample(start + 15, "RESUMED", "hidden", "Hidden");
        var point = new LocationSample(1, start - 100, start - 101, 200, "gps", "passive", 31, 121);
        void Read(long offset, bool allowed, NotificationBatch batch, LocationSample[]? fixes = null, long pausedAt = 0) =>
            AndroidCollector.Capture(store, start + offset, allowed, null, new(start + offset, 100 + offset * 10, "UTC"),
                (from, to) => new(denied.Time >= from && denied.Time < to ? [denied] : [], [], []), _ => null,
                sensors: _ => new(new("1", "available", "notify", fixes ?? []), null), notifications: _ => batch, pausedAt: pausedAt);
        FactStream Stream() => FactStream.Read(store, "android").Single();
        IEnumerable<SqliteDataReader> Rows(string sql) => SegmentRows.Read(Stream().Paths, sql);

        Read(0, true, playing with { Events = [new(1, start, "connected", Media: [song])] });
        Read(5, true, playing);
        var stopped = song with { State = "paused" };
        var changed = playing with { Events = [new(2, start + 8, "media_state", Session: stopped)], CurrentMedia = [stopped] };
        SqlAt(store, "CREATE TRIGGER fail BEFORE INSERT ON media_session BEGIN SELECT RAISE(ABORT,'abort'); END");
        try { Read(10, false, changed, [point]); throw new Exception("expected failed media write"); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
        SqlAt(store, "DROP TRIGGER fail");
        Check(Rows($"SELECT 1 FROM location WHERE fixed_at={point.FixedAt}").Any(),
            "monotonic fixes survive wall clock rollback and a subsequent media write failure");
        Read(20, true, changed);
        Read(21, true, playing with { Events = [new(3, start + 21, "media_state", Session: song)] });
        Check(!Rows("SELECT 1 FROM usage").Any() && Rows("SELECT 1 FROM channel WHERE name='usage' AND reason='permission_denied'").Any(),
            "a media failure cannot undo usage revocation or lead to replay of the denied interval");

        Read(23, false, playing);
        Read(25, true, playing);
        Check(Rows($"SELECT 1 FROM media_session WHERE run=(SELECT max(run) FROM _runs) AND at={start + 25} " +
            "AND state='playing' AND package_name='player' AND title='Song' AND artist='Band' AND album='Live' " +
            "AND speed=1.5 AND position_ms=100 AND duration_ms=60000").Any(),
            "usage recovery re-emits a continuing media session without new callbacks");
        Read(30, true, playing);
        Read(41, true, playing with { Events = [new(4, start + 40, "connected", Media: [song])] });
        Check(Rows($"SELECT name FROM channel WHERE at={start + 30} AND reason='disconnected' ORDER BY name")
            .Select(r => r.Text(0)).SequenceEqual(["media_session", "notification"]),
            "unexpected reconnection ends both channels at their last heartbeat");
        Read(45, true, new("connected", [new(5, start + 42, "disconnected"), new(6, start + 43, "error", Scope: "media_session"),
            new(7, start + 43, "connected")], "read_failed"));
        Check(Rows("SELECT available,reason FROM channel WHERE name='media_session' ORDER BY seq DESC LIMIT 1")
            .Any(r => r.GetInt64(0) == 0 && r.Text(1) == "read_failed") &&
            Rows("SELECT available FROM channel WHERE name='notification' ORDER BY seq DESC LIMIT 1").Any(r => r.GetInt64(0) == 1),
            "failed media initialization leaves notifications open");
        Read(47, true, playing with { Events = [new(8, start + 46, "media_snapshot", Media: [song])] });
        Check(Rows($"SELECT 1 FROM channel WHERE name='media_session' AND at={start + 46} AND available=1").Any() &&
            Rows($"SELECT 1 FROM media_session WHERE at={start + 46} AND title='Song'").Any(),
            "a successful media snapshot restores the channel and its initial values");

        // A background job that wakes after the pause still uses the persisted cutoff, even after process death.
        var delivery = point with { Id = 2, ObservedAt = start + 49, FixedAt = start + 48, ElapsedRealtimeNs = 580 };
        var note = new NotificationSample(start + 49, "posted", "chat:1", "chat", null, null, null, false, false, null);
        var pending = new NotificationBatch("paused", [new(9, start + 49, "notification", Notification: note)]);
        SqlAt(store, "CREATE TRIGGER fail BEFORE INSERT ON location BEGIN SELECT RAISE(ABORT,'abort'); END");
        try { Read(70, true, pending, [delivery], start + 50); throw new Exception("expected failed location write"); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
        SqlAt(store, "DROP TRIGGER fail");
        Check(Stream().Runs().Values.Last() is { Confirmed: start + 50, Stop: not null } &&
            Rows($"SELECT 1 FROM channel WHERE name='usage' AND reason='paused' AND at={start + 50}").Any() &&
            Rows("SELECT 1 FROM notification").Count() == 1, "failed location write cannot block pause or notification commit");
        Read(80, true, pending, [delivery, delivery with { Id = 3, ObservedAt = start + 50 }], start + 50);
        Check(Rows($"SELECT 1 FROM location WHERE fixed_at={start + 48}").Count() == 1 && Rows("SELECT 1 FROM notification").Count() == 1,
            "a retry retains pre-pause deliveries, discards the cutoff and skips committed notifications");
        AndroidCollector.Capture(store, start + 90, true, false, new(start + 90, 1000, "UTC"),
            (_, _) => new([], [], []), _ => null, sensors: _ => new(new("1", "available", "notify", []), null));
        Read(92, true, new("paused", []), [delivery with { Id = 4, ObservedAt = start + 94, FixedAt = start + 93, ElapsedRealtimeNs = 1030 }],
            start + 95);
        Check(Stream().Runs().Values.Last().Confirmed == start + 92 && Rows($"SELECT 1 FROM location WHERE fixed_at={start + 93}").Any(),
            "a queued usage window ending before the pause still drains passive deliveries up to the pause");
        Check(Stream().Paths.All(path => SegmentChecker.Check(path).Valid), "contract after independent channel failures");
    }

    private static void Notifications(Store store)
    {
        const long start = 1_800_000_000_000;
        bool Read(long offset, NotificationBatch batch, bool? pause = null, bool usage = false) =>
            AndroidCollector.Capture(store, start + offset, usage, pause, new(start + offset, 0, "UTC"),
                (_, _) => new([], [], []), _ => null,
                sensors: _ => new(new("1", "permission_denied", "poll", []),
                    new(start + offset, true, null, null, "permission_denied")), notifications: _ => batch);
        FactStream Stream() => FactStream.Read(store, "android").Single();
        IEnumerable<SqliteDataReader> Rows(string sql) => SegmentRows.Read(Stream().Paths, sql);
        string[] Reasons(string name) => [.. Rows($"SELECT available,reason FROM channel WHERE name='{name}' ORDER BY seq")
            .Select(r => r.GetInt64(0) == 1 ? "available" : r.GetString(1))];

        Read(0, new("permission_denied", []));
        var initial = AndroidCollector.DecodeNotifications("""
            {"state":"connected","events":[{"id":1,"observedAt":1800000000002,"kind":"connected",
              "notifications":[{"occurredAt":1800000000001,"eventKind":"snapshot","key":"chat:1","packageName":"chat",
                "channelId":"friends","category":"msg","groupKey":"g","isOngoing":false,"isGroupSummary":true}],
              "media":[{"key":"player/1","packageName":"player","state":"playing","speed":1.5,"positionMs":100,
                "title":"Song","artist":"Band","album":"Live","durationMs":60000}]}]}
            """);
        Read(3, initial);
        var sample = initial.Events.Single().Notifications!.Single();
        var song = initial.Events.Single().Media!.Single();
        var other = song with { Key = "player/2" };
        ListenerEvent Event(long id, string kind, string? reason = null) => new(id, start + id + 2, "notification",
            Notification: sample with { OccurredAt = start + id + 2, Key = "chat:2", EventKind = kind, RemoveReason = reason });
        var update = new NotificationBatch("connected", [
            Event(2, "posted"), Event(3, "updated"), Event(4, "removed", "click"),
            new(5, start + 7, "media_snapshot", Media: [song, other]),
            new(6, start + 8, "media_state", Session: song with { State = "paused" }),
            new(7, start + 9, "media_state", Session: song with { State = "paused", Artist = null, DurationMs = null, PositionMs = null, Speed = null }),
            new(8, start + 10, "media_gone", Key: song.Key),
            new(9, start + 11, "error", Scope: "media_session")]);
        SqlAt(store, "CREATE TRIGGER fail BEFORE INSERT ON media_session BEGIN SELECT RAISE(ABORT,'abort'); END");
        try { Read(12, update); throw new Exception("expected listener write failure"); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { }
        SqlAt(store, "DROP TRIGGER fail");
        Check(Rows("SELECT 1 FROM notification").Count() == 1 &&
            Rows("SELECT json_extract(value_json,'$.after') FROM _progress WHERE scope='notification'").Select(r => r.GetInt64(0)).Single() == 1,
            "a media write failure rolls back notifications and the shared queue cursor");
        Read(12, update);
        Read(13, update);
        Check(Rows("SELECT event_kind,remove_reason FROM notification ORDER BY seq").Select(r => (r.Text(0), r.Text(1)))
            .SequenceEqual([("snapshot", null), ("posted", null), ("updated", null), ("removed", "click")]) &&
            Stream().Runs().Values.Single().Confirmed == null, "listener-only capture, including redelivery, never confirms usage");
        Check(Rows($"SELECT key,state,title,artist,cleared,op FROM media_session WHERE at>={start + 8} ORDER BY seq")
            .Select(r => (r.Text(0), r.Text(1), r.Text(2), r.Text(3), r.Text(4), r.Text(5))).SequenceEqual([
                (song.Key, "paused", null, null, null, "set"), (song.Key, null, null, "", "duration_ms,position_ms,speed", "set"),
                (song.Key, null, null, null, null, "gone")]), "a single-session patch, explicit clears and removal leave the second session alone");
        Check(Rows("SELECT scope FROM _coverage WHERE mode='notify' AND evidence='read_failed'").Select(r => r.Text(0)).Single() == "media_session",
            "listener failure records the affected scope once");
        var range = new QueryRange(TimeZoneInfo.Utc, start, start + 14);
        Check(SourceTables.EventTime("android", "notification") == "occurred_at" &&
            EventQuery.Read(store, range with { To = start + 2 }, ["android"], ["notification"], null).Single() is { At: start + 1 } entry &&
            (long?)entry.Data["is_group_summary"] == 1 &&
            EventQuery.Read(store, range, ["android"], ["media_session"], null).Any(e => e.At == start + 7 && (string?)e.Data["title"] == "Song") &&
            !EventQuery.Read(store, range, ["android"], [], null).Any(e => e.Kind is "notification" or "media_session"),
            "explicit event queries use notification post time and media observation time");

        Read(16, new("not_connected", [new(10, start + 14, "media_snapshot", Media: [song, other]), new(11, start + 15, "disconnected")]));
        Read(18, new("connected", [new(12, start + 17, "connected", Media: [song])]));
        Check(Rows($"SELECT key,op,package_name,title FROM media_session WHERE at={start + 17} ORDER BY key")
            .Select(r => (r.Text(0), r.Text(1), r.Text(2), r.Text(3))).SequenceEqual([
                (song.Key, "set", "player", "Song"), (other.Key, "gone", null, null)]),
            "reconnection re-establishes unchanged fields and retires sessions missing during the gap");
        Read(19, new("permission_denied", []));
        Read(20, new("connected", [new(13, start + 20, "connected", Media: [])]), usage: true);
        Check(Read(23, new("paused", [Event(14, "posted") with { ObservedAt = start + 22 },
            Event(15, "updated") with { ObservedAt = start + 23 }]), pause: true, usage: true) &&
            Rows("SELECT count(*) FROM notification").Select(r => r.GetInt64(0)).Single() == 5 &&
            new[] { "usage", "location", "wifi", "notification", "media_session" }.All(name => Reasons(name)[^1] == "paused"),
            "pause drains only observations before the cutoff and closes all channels");
        Check(Reasons("notification").SequenceEqual(["permission_denied", "available", "disconnected", "not_connected",
            "available", "permission_denied", "available", "paused"]) && Reasons("notification").SequenceEqual(Reasons("media_session")),
            "permission and connection changes apply to both listener channels");
        Read(25, new("connected", [new(16, start + 25, "connected", Media: [song])]), pause: false);
        Check(Stream().Runs().Values.Last().Confirmed == null && Reasons("media_session")[^1] == "available",
            "resume without usage access");
        SqlAt(store, "UPDATE _runs SET collector_identity='older' WHERE stopped_at IS NULL");
        Read(26, new("connected", []));
        Check(Rows($"SELECT name FROM channel WHERE at={start + 26} AND available=1 AND mode='notify' ORDER BY name")
            .Select(r => r.Text(0)).SequenceEqual(["media_session", "notification"]) &&
            Stream().Runs().Values.Last().Confirmed == null, "an empty queue still opens both listener channels in the new run");
        Check(Stream().Paths.All(path => SegmentChecker.Check(path).Valid), "contract with notifications and media sessions");
    }

    private static void Sensors(Store store)
    {
        const long start = 1_800_000_000_000;
        var fixes = new LocationBatch("1", "available", "notify", []);
        var offline = new WifiSnapshot(start, false, "", "");
        var home = new WifiSnapshot(start, true, "Home", "12:34:56:78:90:ab");
        var hidden = new WifiSnapshot(start, true, null, null, "permission_denied");
        var usage = new[] { new UsageSample(start, "RESUMED", "a", "A"), new UsageSample(start + 50, "RESUMED", "b", "B") };
        LocationSample Point(long id, long at) => new(id, start + at + 1, start + at, (at + 1000) * 1_000_000,
            id == 0 ? "fused" : "network", id == 0 ? "poll" : "passive", 31.1, 121.4);
        var press = new TouchLine(1, "press", start + 55, 0, 0, 10, 20, null, null, null, null, null, null);
        TouchLine Alive(long at) => new(0, "alive", start + at, null, null, null, null, null, null, null, null, null, null);
        bool Read(long at, LocationBatch batch, WifiSnapshot wifi, bool allowed = true, bool? pause = null) =>
            AndroidCollector.Capture(store, start + at, allowed, pause, new(start + at, (at + 1000) * 1_000_000, "UTC"),
                (from, to) => new(usage.Where(e => e.Time >= from && e.Time < to).ToArray(), [], []),
                after => at < 60 || !allowed ? null : after == 0 ? [press, Alive(at)] : [Alive(at)],
                sensors: paused => new(batch, paused ? null : wifi with { ObservedAt = start + at }));
        FactStream Stream() => FactStream.Read(store, "android").Single();
        IEnumerable<SqliteDataReader> Rows(string sql) => SegmentRows.Read(Stream().Paths, sql);
        long Count(string table) => Rows($"SELECT count(*) FROM {table}").Sum(r => r.GetInt64(0));
        string[] Channels(string name) => [.. Rows($"SELECT available,reason FROM channel WHERE name='{name}' ORDER BY seq")
            .Select(r => r.GetInt64(0) == 1 ? "available" : r.GetString(1))];

        Read(0, fixes with { Samples = [Point(0, -1)] }, offline);
        var point = Point(1, 2) with { AccuracyM = 8, IsMock = true };
        Read(10, fixes with { Samples = [point, Point(0, 2), Point(0, 5)] }, home);
        Read(20, fixes with { Samples = [point with { Id = 2, Latitude = 32 }, Point(3, 12)], PollError = "timeout" }, home, allowed: false);
        Check(Rows($"SELECT fixed_at-{start},at-fixed_at,trigger FROM location ORDER BY seq")
            .Select(r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2))).SequenceEqual([(2L, 1L, "passive"), (5, 1, "poll"), (12, 1, "passive")]),
            "stale, cross-provider and repeated fixes are skipped, new stationary measurements survive usage revocation");
        Check(Rows($"SELECT 1 FROM _coverage WHERE scope='location' AND mode='poll' AND evidence='read_failed' AND detail='timeout' AND start_at=end_at AND end_at={start + 20}").Any(),
            "a failed poll leaves evidence without closing the passive channel");
        Read(30, fixes with { State = "permission_denied" }, hidden with { Ssid = "<unknown ssid>", Bssid = "02:00:00:00:00:00" }, allowed: false);
        Read(40, fixes with { State = "location_disabled" }, offline, allowed: false);
        Check(Stream().Runs().Values.Single() is { Confirmed: start + 10, Stop: null } &&
            Channels("usage").SequenceEqual(["available", "permission_denied"]), "sensor-only writes leave the usage watermark untouched");
        Check(Rows("SELECT ssid,bssid,unknown FROM wifi ORDER BY seq").Select(r => (r.Text(0), r.Text(1), r.Text(2)))
            .SequenceEqual([("", "", null), (home.Ssid, home.Bssid, null), (null, null, "bssid,ssid"), ("", "", null)]) &&
            Channels("wifi").SequenceEqual(["available", "permission_denied", "available"]),
            "disconnected, connected, unchanged, redacted and disconnected again");
        var range = new QueryRange(TimeZoneInfo.Utc, start, start + 41);
        Check(SourceTables.EventTime("android", "location") == "fixed_at" &&
            EventQuery.Read(store, range with { From = start + 2, To = start + 3 }, ["android"], ["location"], null).Single() is { At: start + 2 } entry &&
            (long?)entry.Data["is_mock"] == 1 && (double?)entry.Data["accuracy_m"] == 8, "location query uses fix time, not receipt time");
        Check(EventQuery.Read(store, range, ["android"], ["wifi"], null).Count() == 4 &&
            !EventQuery.Read(store, range, ["android"], [], null).Any(e => e.Kind is "wifi" or "location"), "sensor rows are opt-in");

        Read(50, fixes with { Samples = [Point(0, 49)] }, home);
        Check(Count("location") == 3 && Channels("location")[^1] == "available", "recovery excludes the disabled interval");
        Read(60, fixes with { State = "permission_denied" }, hidden);
        var day = PhoneDay.Read(store, start, start + 60, start + 60);
        Check(day is { UsedMs: 20, Taps: 1, Paused: false, Gaps: [{ From: start + 10, End: start + 50, Reason: "interrupted" }] },
            "location revocation leaves touches and usage intact, usage recovery preserves the gap");
        Read(65, fixes with { Mode = "poll" }, home);
        Read(70, fixes, hidden with { Ssid = home.Ssid });
        Check(Channels("wifi")[^1] == "available" && Rows("SELECT ssid,bssid,unknown FROM wifi ORDER BY seq DESC LIMIT 1")
            .Any(r => r.IsDBNull(0) && r.IsDBNull(1) && r.Text(2) == "bssid"), "only the missing BSSID changes when the SSID remains readable");
        Check(Channels("location").Take(3).SequenceEqual(["available", "permission_denied", "location_disabled"]) &&
            Rows("SELECT mode FROM channel WHERE name='location' AND available=1 ORDER BY seq DESC LIMIT 2")
                .Select(r => r.Text(0)).SequenceEqual(["notify", "poll"]), "location outages and recovery from polling to passive updates");
        var pending = fixes with { Samples = [Point(4, 75), Point(5, 79), Point(6, 81)] };
        Check(Read(80, pending, home, pause: true) && Read(85, fixes, home) &&
            Channels("touch")[^1] != "available" && new[] { "usage", "location", "wifi" }.All(name => Channels(name)[^1] == "paused") &&
            Stream().Runs().Values.All(run => run.Stop != null), "pause closes all channels and stays idle");
        Read(90, fixes with { Samples = [Point(0, 85)] }, home, allowed: false, pause: false);
        Check(Rows("SELECT fixed_at FROM location ORDER BY seq").Select(r => r.GetInt64(0) - start).SequenceEqual([2L, 5, 12, 75]) &&
            Stream().Runs().Values.Last().Confirmed == null, "only fixes received before the pause survive, with no implicit usage coverage");

        // Re-delivery after a lost acknowledgement can exceed the cache of recent fixes.
        var queued = fixes with { Samples = [.. Enumerable.Range(100, 80).Select(i => Point(i, i))] };
        Read(190, queued, home, allowed: false);
        Read(200, queued, home, allowed: false);
        Check(Count("location") == 84, "a whole queue replayed after commit is idempotent");
        Read(210, fixes with { BootId = "2", Samples = [Point(180, 179) with { FixedAt = start + 209, ObservedAt = start + 210 },
            Point(0, 178) with { FixedAt = start + 211, ObservedAt = start + 212 }] }, home, allowed: false);
        Check(Count("location") == 85 && Stream().Runs().Values.Last().Confirmed == null &&
            Rows($"SELECT 1 FROM location WHERE fixed_at={start + 209}").Any(),
            "elapsed realtime can repeat across boots, queued fixes survive and stale polls use the new boundary");
        var native = AndroidCollector.DecodeSensors("""
            {"location":{"bootId":"2","state":"available","mode":"notify","samples":[
              {"id":181,"observedAt":1800000000215,"fixedAt":1800000000214,"elapsedRealtimeNs":123456789012345,
               "provider":"gps","trigger":"passive","latitude":31.1,"longitude":121.4,"speedMps":0.5,"isMock":false}]},
             "wifi":{"observedAt":1800000000215,"connected":true,"unavailableReason":"permission_denied"}}
            """);
        Check(native.Location.Samples.Single() is { SpeedMps: 0.5, AccuracyM: null, ElapsedRealtimeNs: 123456789012345 } &&
            native.Wifi is { Connected: true, Ssid: null, Bssid: null }, "native readings preserve absent values and nanoseconds");
        Read(220, native.Location, home);
        try
        {
            AndroidCollector.Capture(store, start + 230, true, null, new(start + 230, 0, "UTC"),
                (_, _) => new([], [], []), _ => null, sensors: _ => throw new IOException("queue"));
            throw new Exception("expected failed sensor read");
        }
        catch (IOException) { }
        Check(Stream().Runs().Values.Last().Confirmed == start + 230, "sensor failure does not block usage replay");
        Check(Stream().Paths.All(path => SegmentChecker.Check(path).Valid), "contract with location and Wi-Fi");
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

    private static void MediaPlaybackUsage(Store store)
    {
        const long start = 1_800_000_000_000, minute = 60_000;
        var events = new List<UsageSample>();
        void Read(long offset) => AndroidCollector.Capture(store, start + offset, true, null,
            new(start + offset, offset * 1_000_000, "UTC"),
            (from, end) => new([.. events.Where(e => e.Time >= from && e.Time < end)], [],
                events.Select(e => e.PackageName).Where(p => p != "").Distinct().ToDictionary(p => p, p => (string?)p)),
            _ => null);
        Read(0);
        // Media playback alone must not imply the screen is on.
        events.Add(new(start + minute, "MEDIA_START", "tv.danmaku.bili", ""));
        events.Add(new(start + 2 * minute, "MEDIA_STOP", "tv.danmaku.bili", ""));
        Read(3 * minute);
        var stream = FactStream.Read(store, "android").Single();
        var states = new List<Interval<PresenceState>>();
        new AndroidStream(new(TimeZoneInfo.Utc, start, start + 3 * minute), states.Add, _ => { }).Read(stream);
        Check(states.Select(s => s.Value.Name).SequenceEqual(["unknown"]), "media playback alone does not infer screen on");

        // On the launcher, media playback events must not reset the 5-minute idle timer.
        events.Add(new(start + 4 * minute, "SCREEN_ON", "", ""));
        events.Add(new(start + 4 * minute, "RESUMED", "com.miui.home", "Launcher"));
        events.Add(new(start + 7 * minute, "MEDIA_START", "tv.danmaku.bili", ""));
        events.Add(new(start + 10 * minute, "MEDIA_STOP", "tv.danmaku.bili", ""));
        Read(11 * minute);
        states.Clear();
        new AndroidStream(new(TimeZoneInfo.Utc, start + 4 * minute, start + 11 * minute), states.Add, _ => { }).Read(FactStream.Read(store, "android").Single());
        Check(states.Select(s => ((s.Start - start) / minute, (s.End - start) / minute, s.Value.Name))
            .SequenceEqual([(4L, 9L, "active"), (9L, 11L, "idle")]), "media playback events do not reset launcher idle");
    }
}
