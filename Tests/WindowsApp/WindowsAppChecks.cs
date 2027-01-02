using System.Drawing;
using Orisumi.App;

internal static class WindowsAppChecks
{
    internal static async Task Run()
    {
        var watchRoot = Directory.CreateTempSubdirectory("orisumi-tray-");
        try
        {
            var app = Path.Combine(watchRoot.FullName, "app");
            var executable = Path.Combine(app, "host", "orisumi-app.exe");
            var installedTray = AppConfiguration.Parse([], executable);
            Check(installedTray is { Installed: true, IsWindow: false } && installedTray.Store == watchRoot.FullName &&
                installedTray.Cli == Path.Combine(app, "host", "orisumi.exe") && installedTray.Executable == executable,
                "installed tray finds the adjacent CLI and its store");
            Check(AppConfiguration.Parse(["window"], executable) == installedTray with { IsWindow = true },
                "window alone uses the installed defaults");
            Check(!AppConfiguration.Parse(["--store", watchRoot.FullName], executable).Installed, "options mean not installed");
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Refresh() => changed.TrySetResult();
            Check(Tray.WatchManifest(installedTray, Refresh) is null, "missing app directory falls back to timer");
            Directory.CreateDirectory(app);
            Check(Tray.WatchManifest(installedTray with { Installed = false }, Refresh) is null, "checkout does not watch");
            using var watcher = Tray.WatchManifest(installedTray, Refresh);
            Check(watcher is { EnableRaisingEvents: true, Filter: "manifest.json" }, "installed tray watches manifest");
            var manifest = Path.Combine(app, "manifest.json");
            File.WriteAllText(manifest + ".new", "{}");
            File.Move(manifest + ".new", manifest);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { watchRoot.Delete(recursive: true); }

        // A checkout's CLI can be in a different directory from the app.
        var checkout = Path.GetFullPath("bin/orisumi-app.exe");
        var hostCli = Path.GetFullPath("other host/orisumi.exe");
        foreach (var options in new string[][] { ["--cli", hostCli], ["--cli", hostCli, "--store", Path.GetFullPath("my store")] })
        {
            var tray = AppConfiguration.Parse(options, checkout);
            Check(tray is { IsWindow: false, Installed: false } && tray.Executable == checkout && tray.Cli == hostCli &&
                tray.Store == options.ElementAtOrDefault(3), "tray keeps the app, CLI and store paths distinct");
            var window = AppConfiguration.Parse(tray.WindowArguments, tray.Executable);
            Check(window == tray with { IsWindow = true } && window.Key == tray.Key, "window uses the tray's CLI and instance");
        }
        foreach (var arguments in new string[][] { [], ["window"], ["--cli"], ["--cli", "a", "--cli", "b"], ["--other", "x"],
            ["window", "--cli"], ["--cli", "a", "window"], ["window", "window", "--cli", "a"] })
            Check(Throws(() => AppConfiguration.Parse(arguments, checkout)), $"rejects [{string.Join(' ', arguments)}] from a checkout");

        // The tray's words, from the file every shell reads, and the day `capture today` reports.
        var today = Today.Parse("""
            {"instance":"dev","store":"C:\\s","build_identity":"1234abcd5678","display_version":"dev · 1234abcd","generated_at_utc_ms":1000000,
             "health":"attention","headline":"wrong","headline_count":1,"loaded":true,"day":{"start":0,"end":1,"hours":[0,1]},"collectors":[
              {"name":"windows","health":"attention","state":"channel_down","channel":"input","channels":[
                {"scope":"window_title","down":null},{"scope":"input","down":"permission_denied"}]},
              {"name":"codex","health":"ok","state":"capturing","channel":null,"channels":[]},
              {"name":"claude","health":"stopped","state":"not_loaded","channel":null,"channels":[]}]}
            """);
        Shell Speaking(params string[] preferred) => Shell.Open("Host/Shell", preferred);
        var english = Speaking("en-US");
        Check(today is { BuildIdentity: "1234abcd5678", Health: Health.Attention, Loaded: true } && today.Collectors[2].Health == Health.Stopped, "parses the day");
        Check(Speaking("fr-FR", "ja-JP", "en-US").LanguageName == "ja" && Speaking("zh-Hans-CN").LanguageName == "zh" &&
            Speaking("ko-KR").LanguageName == "en" && Speaking().LanguageName == "en", "the first of the person's languages, else English");
        Check(english.Sentence(today) == "1 needs attention" && english.Count("wrong", 2) == "2 need attention" &&
            Speaking("zh-CN").Sentence(today) == "1 个来源有问题", "the headline in words");
        Check(string.Join("|", today.Collectors.Select(english.Doing)) == "Keyboard & mouse · No access|Recording|Stopped", "what each source is doing");
        Check(english.Code("some_new_code") == "Some new code" && english.Source("some_source") == "Some source", "a code no one has worded stays readable");
        Check(english.Detail("小米云请求失败：Timeout") is null && Speaking("zh-CN").Detail("小米云请求失败：Timeout") == "小米云请求失败" &&
            english.Detail("permission_denied") == "No access", "a collector's own text shows only to those who read it");

        Check(Shell.Title("prod") == "Orisumi" && Shell.Title("dev") == "Orisumi Dev" && Shell.Title("lab") == "Orisumi (lab)" && Shell.Title(null) == "Orisumi", "titles");
        Check(english.SpanText(0) == "0 min" && english.SpanText(300) == "1 s" && english.SpanText(42_000) == "42 s" && english.SpanText(65 * 60_000) == "1.1 h", "a span takes its largest unit");

        // The window's day, a real one: the macOS app is tested on the same file.
        var look = Look.Open("Host/Shell");
        var json = File.ReadAllText("Host/Platforms/MacOS/App/Tests/OrisumiAppTests/Fixtures/today.json");
        var day = Today.Parse(json);
        Check(day.BuildIdentity == "fixture", "the shared day identifies the installed build");
        Check(look.Of("claude") == Paint.Parse("#ff5a2b") && look.Of("codex").Bright && !look.Of("macos").Bright && look.Of("some_source") == look.Other &&
            look.Dark.Speck.Alpha is > 0.12f and < 0.14f, "paints");
        foreach (var size in new SizeF[] { new(476, 488), new(696, 538), new(1500, 900) })
            foreach (var open in day.Collectors.Select(source => source.Name).Prepend(null))
            {
                var one = new DayLayout(day, english, look, size, open);
                Check(one.Rows.Count == day.Collectors.Count && one.Rows[0].Opened == open is not null, "every source has a row, the opened one is first");
                Check(one.Rows.TrueForAll(row => row.Tall >= 8), $"{open ?? "all"} at {size} stay tall enough");
                Check(one.Rows[^1].Top + one.Rows[^1].Box <= size.Height - DayLayout.Foot + 0.5f, $"{open ?? "all"} at {size} keep clear of the hours");
                Check(one.Rows.Zip(one.Rows.Skip(1)).All(pair => pair.First.Track + pair.First.Tall < pair.Second.Track - 4), $"{open ?? "all"} at {size} don't touch");
            }
        var closed = new DayLayout(day, english, look, new(636, 528), null);
        var top = closed.Rows[0];
        Check(top.Source.Name == "macos", "the computer comes first");
        var tip = closed.TipAt(new(100, top.Track + 10));
        Check(tip is not null && tip.Title == $"{Shell.Clock(top.Source.Runs[0][0])} – {Shell.Clock(top.Source.Runs[0][1])}" && tip.Area.Height == top.Tall, "a box says from when to when");
        Check(closed.TipAt(new(630, top.Track + 10)) is null && closed.TipAt(new(100, top.Track - 12)) is null, "the future and the floor say nothing");
        Check(closed.TipAt(new(closed.X(closed.Now) - 3, top.Track + 10))!.Title.EndsWith("now", StringComparison.Ordinal), "the last box reaches the present");
        Check(closed.Name(top.Source, 60, 60).OnBox && !closed.Name(top.Source, 700, 700).OnBox, "a name stands on a box it fits on");
        long hour = 3_600_000;
        (float X, bool OnBox) Named(params long[][] runs) => closed.Name(new() { Runs = runs }, 100, 100);
        Check(Named([day.Day.Start + 23 * hour, day.Day.Start + 23 * hour + hour / 2]) == (13, false) && Named([day.Day.Start, day.Day.Start + hour]).X > closed.X(day.Day.Start + hour) &&
            Named() == (13, false), "beside a short box, where the belt is open");
        var opened = new DayLayout(day, english, look, new(636, 528), "macos");
        var lane = opened.Lanes.Find(one => one.Channel.Scope == "windows")!;
        Check(opened.TipAt(new(opened.X(lane.Channel.Off[0].Start), lane.Top + 4))?.More == "Read failed", "a gap answers before what it interrupts");
        var stoppedDay = Today.Parse($$"""
            {"generated_at_utc_ms":80000000,"day":{"start":0,"end":86400000,"hours":[0,86400000]},"collectors":[
              {"name":"claude","health":"stopped","state":"not_loaded","stopped_utc_ms":60000000,"runs":[[0,60000000]]}]}
            """);
        var after = new DayLayout(stoppedDay, english, look, new(636, 528), null);
        Check(after.TipAt(new(after.X(after.Now) - 6, after.Rows[0].Track + 5))?.More == "Stopped", "after a source stopped, its row says so");

        // What a new installation still needs, and the floor that shows it.
        Today Setup(bool loaded, bool seen, bool refused = false) => Today.Parse($$"""
            {"store":"C:\\Orisumi","loaded":{{(loaded ? "true" : "false")}},"extension":{"directory":"C:\\x","refused":{{(refused ? "true" : "false")}}},"collectors":[
              {"name":"windows","health":"ok","state":"capturing","seen":{{(seen ? "true" : "false")}}},{"name":"browser","health":"ok","state":"waiting"},
              {"name":"codex","health":"attention","state":"not_running"}]}
            """);
        Check(Guide.Of(Setup(false, false), chrome: true) is { Next: Guide.Step.Start, Number: 1, Count: 2 }, "first it has to be started");
        Check(Guide.Of(Setup(true, false), chrome: true) is { Next: Guide.Step.Browser, Number: 2, Elsewhere: false }, "then the browser");
        Check(Guide.Of(Setup(true, true), chrome: false) is { Next: null, Count: 1 }, "without Chrome there is nothing to connect");
        Check(Guide.Of(Setup(false, true), chrome: true) is { Next: Guide.Step.Start, Fresh: false } && Guide.Of(Setup(false, false), chrome: true).Fresh,
            "nothing can be connected while capture is stopped, but only a computer without records opens the window");
        Check(Guide.Of(Setup(true, true, refused: true), chrome: true).Elsewhere && Guide.Of(day, chrome: true).Next is null, "an extension from another folder, and everything connected");
        var unstarted = Guide.Of(Setup(false, false), chrome: true).Board(Setup(false, false));
        Check(unstarted.Collectors.TrueForAll(source => source is { Health: Health.Stopped, Runs.Length: 0 }), "before the start nothing is connected");
        var board = Guide.Of(Setup(true, true), chrome: true).Board(Setup(true, true));
        Check(string.Join(' ', board.Collectors.Select(source => $"{source.State}/{source.Runs.Length}")) == "capturing/1 unconnected/0 not_running/0", "connected, not connected, and wrong");

        if (!OperatingSystem.IsWindows()) { Console.WriteLine("Window checks passed."); return; }

        // The icon: colour, faded gray, the attention dot and the instance tag.
        var mascot = Path.GetFullPath("Host/Platforms/Windows/App/Icon/AppIcon.png");
        using (var plain = new TrayIcons(mascot, tagged: false))
        using (var tagged = new TrayIcons(mascot, tagged: true))
        {
            foreach (var size in new[] { 16, 20, 24, 32 })
            {
                var ok = plain.Render(Health.Ok, size);
                var faded = plain.Render(Health.Stopped, size);
                var attention = plain.Render(Health.Attention, size);
                var tag = tagged.Render(Health.Ok, size);
                Check(ok.Length == size * size * 4, $"{size}px has every pixel");
                // Pixels, not one spot: the middle of the mascot is her white hair.
                var pixels = Enumerable.Range(0, size * size).Select(i => i * 4).ToList();
                Check(pixels.Any(i => ok[i + 3] == 255 && Math.Max(ok[i], Math.Max(ok[i + 1], ok[i + 2])) - Math.Min(ok[i], Math.Min(ok[i + 1], ok[i + 2])) > 100),
                    $"{size}px keeps colour");
                Check(pixels.All(i => faded[i] == faded[i + 1] && faded[i + 1] == faded[i + 2] && faded[i + 3] <= 141), $"{size}px fades to translucent gray");
                var dot = (int)(size - 3.5 * size / 16.0); // the dot's centre, lower right
                var corner = (dot * size + dot) * 4;
                Check(attention[corner + 2] > 200 && attention[corner + 1] is > 100 and < 190 && attention[corner] < 80, $"{size}px dot is orange: {Px(attention, corner)}");
                var unit = size / 16.0;
                int At(double x, double y) => ((int)(y * unit) * size + (int)(x * unit)) * 4;
                var indigo = At(1.6, 4.5);
                Check(tag[indigo + 2] < 120 && tag[indigo] > 170, $"{size}px tag is indigo: {Px(tag, indigo)}");
                var letter = At(3.6, 4.5);
                Check(tag[letter] > 200 && tag[letter + 1] > 200 && tag[letter + 2] > 200, $"{size}px tag has a white D: {Px(tag, letter)}");
                var stoppedTag = tagged.Render(Health.Stopped, size);
                Check(stoppedTag[indigo + 3] > 200, $"{size}px tag stays visible when stopped: {Px(stoppedTag, indigo)}");
                Check(plain.Get(Health.Attention, size) != 0, $"{size}px makes an icon");
            }
        }

        // Installing a host moves the running tray's directory away; an icon file held open would block the move.
        var moving = Directory.CreateTempSubdirectory("orisumi-app-check-");
        try
        {
            var host = Path.Combine(moving.FullName, "host");
            Directory.CreateDirectory(host);
            File.Copy(mascot, Path.Combine(host, "AppIcon.png"));
            using var running = new TrayIcons(Path.Combine(host, "AppIcon.png"), tagged: false);
            running.Get(Health.Ok, 16);
            Directory.Move(host, Path.Combine(moving.FullName, "retired"));
            running.Get(Health.Stopped, 24);
        }
        finally { moving.Delete(recursive: true); }

        // A CLI that hangs, and one that ends while something it started keeps its output open.
        foreach (var body in OperatingSystem.IsWindows()
            ? new[] { "@ping -n 6 127.0.0.1 >nul", "@start /b ping -n 6 127.0.0.1" } : ["#!/bin/sh\nsleep 6", "#!/bin/sh\nsleep 6 &"])
        {
            var hanging = Path.Combine(Path.GetTempPath(), $"orisumi-app-check-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(hanging, body + Environment.NewLine);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hanging, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { await new Cli(AppConfiguration.Parse(["--cli", hanging], checkout), reading: 1).Today(); throw new Exception("a hanging CLI answered"); }
            catch (CliException late) { Check(late.Message.Contains("within 1 seconds", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(4), $"a CLI that hangs: {late.Message}"); }
            finally { File.Delete(hanging); }
        }

        Console.WriteLine("Windows app checks passed.");

        static string Px(byte[] pixels, int index) => $"BGRA {pixels[index]},{pixels[index + 1]},{pixels[index + 2]},{pixels[index + 3]}";

        static bool Throws(Action action)
        {
            try { action(); return false; }
            catch (ArgumentException) { return true; }
        }
    }
}
