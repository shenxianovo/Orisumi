using Orisumi.Capture.Segments;

namespace Orisumi.Collectors.Windows;

internal sealed record ProcessFacts(string Id, uint Pid, long? Created, string? Path, string? Aumid, string? Name, bool? Elevated);
internal sealed record AppSample(ProcessFacts Process, bool? Taskbar);
internal sealed record Zone(string Id, string Kind);
internal readonly record struct Session(bool? Active, bool? Locked);
internal interface IDesktopSource
{
    nint Foreground();
    bool WindowExists(nint hwnd);
    ProcessFacts? Owner(nint hwnd);
    string? Title(nint hwnd);
    IReadOnlyList<AppSample> Applications();
    Session Session();
    long? IdleMilliseconds();
    bool KeyDown(int vk);
    Zone? TimeZone();
    long MonotonicNanoseconds();
}

internal sealed record Batch(long Through, List<Action<SegmentRound>> Facts)
{
    internal void Commit(SegmentStreamWriter writer) => writer.Run(round =>
    {
        foreach (var write in Facts) write(round);
        return 0;
    }, observedThrough: Through);
}

// All comparisons and sequence allocation belong to the window thread. Batches own immutable observations.
internal sealed partial class WindowsObservations(IDesktopSource source, bool windows, long threshold, bool input = false,
    IMediaSource? media = null, MediaOptions options = default)
{
    private List<Action<SegmentRound>> pending = [];
    private long sequence;
    private readonly Dictionary<string, object?> last = [];
    private readonly Dictionary<string, ProcessFacts> identities = [];
    private readonly HashSet<string> publishedIdentities = [];
    private readonly Dictionary<string, bool?> running = [];
    private readonly Dictionary<string, (bool Available, string Reason)> availability = [];
    private readonly Dictionary<(string Scope, uint? Pid, string Operation), int> failures = [];
    private nint focused;
    private string? focusId;
    private bool sleeping;
    private bool? sessionActive;
    private bool inputRegistered;
    private readonly record struct Press(long Sequence, long At, int Modifiers);
    private readonly Dictionary<(ushort Vk, ushort Scan, bool Extended), Press> keysDown = [];
    private readonly HashSet<(ushort Vk, ushort Scan, bool Extended)> seenUp = [];
    internal bool Observing { get; private set; }
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal Batch Flush()
    {
        var batch = new Batch(Now, pending);
        pending = [];
        return batch;
    }

    internal void Start()
    {
        var started = Now;
        pending.Add(round =>
        {
            foreach (var table in new[] { "window", "focus", "process", "audio_session", "camera", "capability_access" })
                foreach (var key in round.GetStates(table).Keys)
                    round.WriteState(table, key, "gone", started, "interrupted");
        });
        var session = source.Session();
        Lock(session.Locked);
        SessionChanged(session.Active);
        // A running thread is evidence that the system is awake.
        Sleep(false);
    }

    internal void SessionChanged(bool? active)
    {
        sessionActive = active;
        if (!Changed("session", active)) return;
        Channel("user_session", active.HasValue);
        Set("system", "", "session", new() { ["user_active"] = active });
        UpdateObservation();
    }

    internal void Sleep(bool asleep)
    {
        sleeping = asleep;
        if (!Changed("sleep", asleep)) return;
        Channel("system_sleep", true);
        Set("system", "", asleep ? "sleep" : "wake", new() { ["asleep"] = asleep });
        UpdateObservation();
    }

    internal void Destroyed(nint hwnd)
    {
        if (hwnd == 0 || hwnd != focused) return;
        last.Remove("focus");
        Foreground(source.Foreground());
    }

    private void UpdateObservation()
    {
        var active = sessionActive == true && !sleeping;
        if (Observing == active && last.ContainsKey("initialized")) return;
        last["initialized"] = true;
        Observing = active;
        if (!active)
        {
            var reason = sleeping ? "system_sleep" : "session_inactive";
            InterruptMedia(reason);
            ReleaseKeys();
            foreach (var id in running.Keys.ToArray()) Gone("process", id, reason);
            foreach (var channel in (windows
                ? new[] { "applications", "windows", "window_title", "afk", "time_zone", "clock" }
                : ["applications", "afk", "time_zone", "clock"]).Concat(input ? ["input"] : []))
                Channel(channel, false, reason);
            foreach (var key in new[] { "foreground", "focus", "title", "afk", "zone" }) last.Remove(key);
            running.Clear();
            publishedIdentities.Clear();
            focusId = null;
            focused = 0;
            return;
        }
        Channel("applications", true);
        Method("applications", "notification");
        Method("taskbar_windows", "snapshot");
        if (windows)
        {
            Method("windows", "notification");
            Method("window_title", "snapshot");
        }
        Method("afk", "snapshot");
        if (input)
        {
            Channel("input", inputRegistered, inputRegistered ? null : "register_failed");
            if (inputRegistered) Method("input", "notification");
        }
        Applications(initial: true);
        Foreground(source.Foreground());
        var activePids = publishedIdentities.Select(id => identities[id].Pid).ToHashSet();
        foreach (var id in identities.Keys.Where(id => !publishedIdentities.Contains(id)).ToArray())
            if (identities.Remove(id, out var retired) && !activePids.Contains(retired.Pid))
                ForgetProcessFailures(retired.Pid);
        Idle();
        TimeZone();
        Clock(initial: true);
        media?.Start(Broken);
        RefreshMedia(includeAccess: true);
    }

    internal void Lock(bool? locked) => State("screen_lock", "locked", locked);
    internal void Display(bool? asleep) => State("display_sleep", "display_asleep", asleep);

    private void State(string channel, string table, bool? state)
    {
        var initial = !last.ContainsKey(channel);
        Channel(channel, state.HasValue);
        if (Changed(channel, state)) Set("system", "", initial ? "snapshot" : "transition", new() { [table] = state });
    }

    internal void Applications(bool initial = false)
    {
        if (!Observing) return;
        var current = source.Applications();
        var present = new HashSet<string>();
        foreach (var app in current)
        {
            present.Add(app.Process.Id);
            var exists = running.TryGetValue(app.Process.Id, out var taskbar);
            Identity(app.Process);
            if (!exists || app.Taskbar != taskbar)
                Set("process", app.Process.Id, initial ? "snapshot" : exists ? "changed" : "appeared", new() { ["on_taskbar"] = app.Taskbar });
            running[app.Process.Id] = app.Taskbar;
        }
        foreach (var id in running.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            Gone("process", id, "disappeared");
            running.Remove(id);
            publishedIdentities.Remove(id);
            if (identities.Remove(id, out var retired) && !current.Any(app => app.Process.Pid == retired.Pid))
                ForgetProcessFailures(retired.Pid);
        }
        LinkApplications();
    }

    internal void Foreground(nint hwnd)
    {
        if (!Observing) return;
        (hwnd, var process) = Live(hwnd);
        var exists = hwnd != 0;
        if (process != null)
        {
            Identity(process);
            if (!running.ContainsKey(process.Id)) Applications();
            LinkApplications();
        }
        var initial = !last.ContainsKey("foreground");
        var at = Now;
        // Rows of one foreground change share the first row's observation, so a reader never pairs the new
        // process with the old window. The writes keep their order relative to the channel rows in between.
        long? obs = null;
        void Shared(long seq) => obs ??= seq;
        if (Changed("foreground", (exists, process?.Id)))
        {
            var processVia = initial ? "snapshot" : "activated";
            var foreground = exists ? process?.Id : "";
            pending.Add(round => Shared(Put(round, "focus", "", processVia, at, new() { ["process"] = foreground }, obs)));
        }
        if (!windows) return;
        var initialFocus = !last.ContainsKey("focus");
        if (!Changed("focus", (hwnd, exists, process?.Id))) return;
        var via = initialFocus ? "snapshot" : "focus_changed";
        if (focusId is { } ended) pending.Add(round => Shared(round.WriteState("window", ended, "gone", at, via, obsSeq: obs)));
        focused = hwnd;
        focusId = exists ? Guid.NewGuid().ToString("N") : null;
        Channel("windows", true);
        var title = exists ? source.Title(hwnd) : null;
        var vanished = exists && title == null && !source.WindowExists(hwnd);
        if (!vanished) Channel("window_title", title != null, exists ? null : "no_focused_window");
        if (vanished) focusId = null;
        var id = focusId;
        var owner = process?.Id;
        if (!vanished)
            pending.Add(round =>
            {
                if (id != null) Shared(Put(round, "window", id, via, at,
                    new() { ["process"] = owner, ["hwnd"] = (long)hwnd, ["title"] = title }, obs));
                Shared(Put(round, "focus", "", via, at, new() { ["window"] = id ?? "" }, obs));
            });
        last["title"] = title;
    }

    // A window can be destroyed before its notification is handled or between reads: the foreground has moved on,
    // so read it once more. A second destroyed window counts as no foreground window.
    private (nint Hwnd, ProcessFacts? Process) Live(nint hwnd, bool retry = true)
    {
        if (hwnd == 0) return (0, null);
        if (source.WindowExists(hwnd))
        {
            var process = source.Owner(hwnd);
            if (process != null || source.WindowExists(hwnd)) return (hwnd, process);
        }
        return retry ? Live(source.Foreground(), retry: false) : (0, null);
    }

    internal void Title(nint hwnd)
    {
        if (Observing && focusId != null && hwnd == focused) ReadTitle(Now);
    }

    private void ReadTitle(long at)
    {
        var title = source.Title(focused);
        // A destroyed window is not a failed read; its notification or the next reconcile reads the new foreground.
        if (title == null && !source.WindowExists(focused)) return;
        Channel("window_title", title != null);
        if (Changed("title", title)) Set("window", focusId!, "title_changed", new() { ["title"] = title }, at);
    }

    internal void Reconcile(bool checkTitle)
    {
        if (!Observing) return;
        Applications();
        Foreground(source.Foreground());
        if (checkTitle) Title(focused);
        Idle();
        CheckHeldKeys();
        RefreshMedia(includeAccess: checkTitle);
    }

    // Raw Input misses a release while an elevated window has the foreground (UIPI). The system key state still sees
    // it, so a held key it reports up on two checks in a row ends with an unknown release time. Two checks keep a
    // release whose WM_INPUT is still queued from ending early. A release swallowed by another process's low-level
    // hook stays down in the system state too and is not caught.
    private void CheckHeldKeys()
    {
        // Raw Input reports Shift, Ctrl and Alt without a side; the scan code and E0 prefix give it.
        static int Sided((ushort Vk, ushort Scan, bool Extended) key) => key switch
        {
            (0x10, 0x36, _) => 0xa1,
            (0x10, _, _) => 0xa0,
            (0x11, _, var right) => right ? 0xa3 : 0xa2,
            (0x12, _, var right) => right ? 0xa5 : 0xa4,
            _ => key.Vk,
        };

        foreach (var (key, press) in keysDown.OrderBy(pair => pair.Value.Sequence).ToArray())
        {
            if (source.KeyDown(Sided(key))) seenUp.Remove(key);
            else if (!seenUp.Add(key))
            {
                keysDown.Remove(key);
                seenUp.Remove(key);
                WritePress(key, press, null);
            }
        }
    }

    internal void Idle()
    {
        if (!Observing) return;
        var idle = source.IdleMilliseconds();
        string? state = idle is null ? null : idle >= threshold ? "idle" : "active";
        var initial = !last.ContainsKey("afk");
        Channel("afk", state != null);
        if (Changed("afk", state)) Set("system", "", initial ? "snapshot" : "transition", new() { ["afk_state"] = state, ["idle_ms"] = idle });
    }

    internal void InputRegistered(bool registered) => inputRegistered = registered;

    // Raw Input reports each key's make and break; makes repeated while the key is held are not separate presses.
    internal void Key(ushort vk, ushort scan, bool extended, bool pressed)
    {
        // 255 marks the fake keys Raw Input adds around E1 sequences such as Pause.
        if (!Observing || !input || vk is 0 or 255) return;
        var key = (vk, scan, extended);
        seenUp.Remove(key);
        if (pressed)
        {
            if (!keysDown.ContainsKey(key))
                keysDown[key] = new(++sequence, Now, keysDown.Keys.Aggregate(0, (bits, held) => bits | Modifier(held.Vk)));
        }
        else if (keysDown.Remove(key, out var press)) WritePress(key, press, Now);
        Activity();
    }

    private readonly Dictionary<int, (long At, (int X, int Y)? Cursor)> mouseDown = [];

    internal void MouseButton(int button, bool pressed, (int X, int Y)? cursor)
    {
        if (!Observing || !input) return;
        var at = Now;
        if (mouseDown.Remove(button, out var down))
            WriteMouse(button, down, pressed ? null : at, pressed ? null : cursor);
        if (pressed) mouseDown[button] = (at, cursor);
        Activity();
    }

    // Moves and wheel only refresh activity; they are not stored.
    internal void Activity()
    {
        if (Observing && input && Equals(last.GetValueOrDefault("afk"), "idle")) Idle();
    }

    // Keys still held when observation ends have no seen release.
    internal void ReleaseKeys()
    {
        foreach (var (key, press) in keysDown.OrderBy(pair => pair.Value.Sequence)) WritePress(key, press, null);
        foreach (var (button, down) in mouseDown) WriteMouse(button, down, null, null);
        mouseDown.Clear();
        if (focusId is { } ended)
        {
            var at = Now;
            pending.Add(round =>
            {
                var obs = round.WriteState("window", ended, "gone", at, "interrupted");
                Put(round, "focus", "", "interrupted", at, new() { ["window"] = null }, obs);
            });
            focusId = null;
        }
        keysDown.Clear();
        seenUp.Clear();
    }

    private void WritePress((ushort Vk, ushort Scan, bool Extended) key, Press press, long? released) =>
        pending.Add(round => round.WriteEvent("key_press", press.At, new Dictionary<string, object?>
        {
            ["code"] = (long)key.Vk, ["scan_code"] = (long)key.Scan, ["is_extended"] = key.Extended, ["mods"] = press.Modifiers,
            ["held_ms"] = released is long at ? Math.Max(0, at - press.At) : null
        }, eventAtUtcMs: press.At));

    private void WriteMouse(int button, (long At, (int X, int Y)? Cursor) down, long? released, (int X, int Y)? up) =>
        pending.Add(round => round.WriteEvent("mouse_press", down.At, new Dictionary<string, object?>
        {
            ["button"] = button, ["x"] = down.Cursor?.X, ["y"] = down.Cursor?.Y, ["up_x"] = up?.X, ["up_y"] = up?.Y,
            ["held_ms"] = released is long at ? Math.Max(0, at - down.At) : null
        }, eventAtUtcMs: down.At));

    private static int Modifier(ushort vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => 1, // Shift
        0x11 or 0xA2 or 0xA3 => 2, // Ctrl
        0x12 or 0xA4 or 0xA5 => 4, // Alt
        0x5B or 0x5C => 8,         // Windows key
        _ => 0,
    };

    internal void TimeZone()
    {
        if (!Observing) return;
        var zone = source.TimeZone();
        Channel("time_zone", zone != null);
        if (Changed("zone", zone)) Set("system", "", "time_zone", new() { ["time_zone"] = zone?.Id, ["tz_kind"] = zone?.Kind });
    }

    internal void Clock(bool initial = false)
    {
        if (!Observing) return;
        Channel("clock", true);
        var monotonic = source.MonotonicNanoseconds();
        var at = Now;
        pending.Add(r => r.WriteEvent("clock", at, new Dictionary<string, object?> { ["event_kind"] = initial ? "snapshot" : "changed", ["monotonic_ns"] = monotonic }));
    }

    private void Identity(ProcessFacts p)
    {
        if (identities.TryGetValue(p.Id, out var previous))
        {
            p = previous with { Created = previous.Created ?? p.Created, Path = previous.Path ?? p.Path,
                Aumid = previous.Aumid ?? p.Aumid, Name = previous.Name ?? p.Name, Elevated = previous.Elevated ?? p.Elevated };
            if (p == previous && publishedIdentities.Contains(p.Id)) return;
        }
        identities[p.Id] = p;
        publishedIdentities.Add(p.Id);
        Set("process", p.Id, "process", new() { ["pid"] = (long)p.Pid, ["app_id"] = p.Aumid, ["app_name"] = p.Name,
            ["executable_path"] = p.Path, ["elevated"] = p.Elevated,
            ["launched_at"] = p.Created is long created ? DateTimeOffset.FromFileTime(created).ToUnixTimeMilliseconds() : null });
        RememberApplication(p);
    }

    internal void Broken(string path)
    {
        var at = Now;
        pending.Add(round => new DriftProbe(round, path, observedAt: at).Broken(path));
    }

    internal void ReadStatus(string scope, string operation, int error) => ReadStatus(scope, operation, null, error);

    internal void ReadProcessStatus(uint pid, string operation, int error) => ReadStatus("applications", operation, pid, error);

    internal void ForgetProcessFailures(uint pid)
    {
        foreach (var key in failures.Keys.Where(key => key.Pid == pid).ToArray()) failures.Remove(key);
    }

    private void ReadStatus(string scope, string operation, uint? pid, int error)
    {
        var key = (scope, pid, operation);
        if (error == 0) { failures.Remove(key); return; }
        if (failures.TryGetValue(key, out var previous) && previous == error) return;
        failures[key] = error;
        var code = error < 0 ? $"status=0x{(uint)error:X8}" : operation == "CM_Register_Notification" ? $"CONFIGRET={error}" : $"win32={error}";
        var detail = pid is null ? $"{operation}: {code}" : $"{operation} pid={pid}: {code}";
        var at = Now;
        pending.Add(round => round.WriteCoverage(scope, "read", at, at, "read_failed", detail));
    }

    private bool Channel(string channel, bool available, string? reason = null)
    {
        reason ??= available ? "sample_received" : "read_failed";
        if (availability.TryGetValue(channel, out var old) && old == (available, reason)) return false;
        availability[channel] = (available, reason);
        var at = Now;
        pending.Add(round => round.WriteChannel(at, channel, available ? 1 : 0, reason: reason));
        return true;
    }

    private void Method(string channel, string mode)
    {
        var at = Now;
        pending.Add(round => round.WriteChannel(at, channel, mode: mode));
    }

    private bool Changed(string key, object? value)
    {
        if (last.TryGetValue(key, out var previous) && Equals(previous, value)) return false;
        last[key] = value;
        return true;
    }

    private static long Put(SegmentRound round, string kind, string key, string via, long at,
        Dictionary<string, object?> values, long? obs = null) =>
        round.WriteState(kind, key, "set", at, via, values, values.Where(p => p.Value == null).Select(p => p.Key), obsSeq: obs);

    private void Set(string kind, string key, string via, Dictionary<string, object?> values, long? observed = null)
    {
        var at = observed ?? Now;
        pending.Add(round => Put(round, kind, key, via, at, values));
    }

    private void Gone(string kind, string key, string via, long? observed = null)
    {
        var at = observed ?? Now;
        pending.Add(round => round.WriteState(kind, key, "gone", at, via));
    }
}
