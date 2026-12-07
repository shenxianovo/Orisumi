using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Migrate;

internal sealed partial class V5Database
{
    private void Desktop(V5SegmentBuilder w, bool windows)
    {
        var channels = Rows("capture_channel_events").ToArray();
        foreach (var r in channels)
            w.Channel(r.Run, r.At, r.Order, r.Key("channel"), (int?)r.Number("available"), null, r.Text("reason"));
        foreach (var r in Rows("capture_method_events"))
            w.Channel(r.Run, r.At, r.Order, r.Key("channel"), null, r.Key("mode"), null);
        foreach (var r in Rows("capture_permission_events"))
            w.Add(r.Run, r.At, r.Order, round => round.WriteCoverage(r.Key("permission"), "permission", r.At, r.At, r.Key("event_kind")));

        var processes = Index("process_instances", "process_instance_id");
        var windowsById = Index("window_focus_instances", "focus_id");
        var audioId = windows ? "audio_session_id" : "audio_process_instance_id";
        var audio = Index(windows ? "audio_sessions" : "audio_process_instances", audioId);
        var cameras = Index("camera_devices", "camera_device_id");
        var capabilities = Index("capability_access_entries", "entry_id");

        Dictionary<string, object?> ProcessFields(string key)
        {
            var p = processes[key];
            var fields = p.Fields("pid", "app_name", "app_id=bundle_id", "launched_at=app_launched_at_utc_ms");
            fields["app_name"] = p.Text("app_name") ?? "";
            fields["app_id"] = windows ? p.Text("aumid") ?? "" : p.Text("bundle_id") ?? "";
            if (windows)
            {
                fields["elevated"] = p.Number("is_elevated");
                fields["executable_path"] = p.Text("executable_path") ?? "";
                fields["launched_at"] = FileTimeToUtcMs(p.Number("created_at_filetime"));
            }
            return fields;
        }
        void Objects(string table, string kind, string keyColumn, Func<string, Dictionary<string, object?>> identity,
            string? field = null, string? column = null, string? via = null)
        {
            foreach (var r in Rows(table))
            {
                var key = r.Key(keyColumn);
                var reason = via ?? r.Text("event_kind");
                w.Add(r.Run, r.At, r.Order, round =>
                {
                    if (reason is "disappeared" or "exited" or "terminated" or "gone" or "removed" or "disconnected")
                    {
                        round.WriteState(kind, key, "gone", r.At, reason);
                        return;
                    }
                    var isNew = round.GetState(kind, key) == null;
                    var values = isNew ? identity(key) : [];
                    var unknown = new HashSet<string>();
                    if (isNew && kind == "window" && values.GetValueOrDefault("process") == null) unknown.Add("process");
                    if (field != null)
                    {
                        values[field] = r.Optional(column!);
                        if (values[field] == null) unknown.Add(field);
                    }
                    round.WriteState(kind, key, "set", r.At, reason, values, unknown.Count > 0 ? unknown : null);
                });
            }
        }
        Objects("running_app_observations", "process", "process_instance_id", ProcessFields);
        Objects("application_activation_policy_observations", "process", "process_instance_id", ProcessFields, "policy", "activation_policy", "policy");
        Objects("taskbar_window_observations", "process", "process_instance_id", ProcessFields, "on_taskbar", "has_taskbar_window", "taskbar");
        Dictionary<string, object?> Window(string key) => windowsById[key].Fields("process=process_instance_id", "hwnd");
        Objects("window_title_observations", "window", "focus_id", Window, "title", "title", "title");

        foreach (var (table, field, has, id) in new[] { ("foreground_app_events", "process", "has_app", "process_instance_id"),
            ("focused_window_events", "window", "has_window", "focus_id") })
        foreach (var r in Rows(table))
        {
            var via = r.Text("event_kind");
            // v5 allows has_app=1 with process_instance_id=NULL (e.g. elevated/inaccessible foreground process on Windows):
            // treat that as unknown rather than throwing.
            var key = r.Number(has) switch { 0 => "", 1 => r.Optional(id) == null ? null : r.Key(id), _ => null };
            w.Add(r.Run, r.At, r.Order, round =>
            {
                if (key is { Length: > 0 } && round.GetState(field, key) == null)
                {
                    var fields = field == "window" ? Window(key) : ProcessFields(key);
                    if (fields.GetValueOrDefault("process") is string { Length: > 0 } process && round.GetState("process", process) == null)
                        round.WriteState("process", process, "set", r.At, via, ProcessFields(process));
                    var unknown = field == "window" && fields.GetValueOrDefault("process") == null ? new[] { "process" } : null;
                    round.WriteState(field, key, "set", r.At, via, fields, unknown);
                }
                round.WriteState("focus", "", "set", r.At, via, new Dictionary<string, object?> { [field] = key }, key == null ? [field] : null);
            });
        }

        foreach (var (table, field, column) in new[] { ("afk_events","afk_state","state"), ("screen_lock_events","locked","is_locked"),
            ("display_sleep_events","display_asleep","is_asleep"), ("system_sleep_events","asleep","event_kind"),
            ("user_session_events","user_active","event_kind"), ("time_zone_events","time_zone","time_zone_id") })
        foreach (var r in Rows(table))
        {
            var values = new Dictionary<string, object?> { [field] = r.Optional(column) };
            if (field == "asleep") values[field] = r.Text(column) == "sleep" ? 1 : 0;
            if (field == "user_active" && values[field] != null) values[field] = r.Text(column) == "session_inactive" ? 0 : 1;
            if (field == "time_zone") values["tz_kind"] = windows ? r.Text("id_kind") : "iana";
            if (field == "afk_state" && r.Number("idle_ms") is long idle) values["idle_ms"] = idle;
            w.Add(r.Run, r.At, r.Order, round => round.WriteState("system", "", "set", r.At, r.Text("event_kind") ?? "tz",
                values, values.Where(f => f.Value == null).Select(f => f.Key)));
        }
        foreach (var r in Rows("clock_events"))
            w.Add(r.Run, r.At, r.Order, round => round.WriteEvent("clock", r.At, r.Fields("event_kind", "monotonic_ns")));

        Dictionary<string, object?> Audio(string key)
        {
            var r = audio[key];
            var fields = r.Fields("direction", "endpoint_name", "endpoint=endpoint_id", "pid", "executable_path",
                windows ? "app_id=aumid" : "app_id=bundle_id", "app_name", "process=process_instance_id",
                "object_id=audio_object_id", "session_identifier", "session_instance=session_instance_identifier",
                "elevated=is_elevated");
            if (windows && r.Number("created_at_filetime") is long ft) fields["launched_at"] = FileTimeToUtcMs(ft);
            fields["process"] = r.Text("process_instance_id") ?? "";
            return fields;
        }
        Objects(windows ? "audio_session_presence_events" : "audio_process_presence_events", "audio_session", audioId, Audio);
        Objects("audio_input_observations", "audio_session", audioId, Audio, "input_active", "is_running", "audio_in");
        Objects("audio_output_observations", "audio_session", audioId, Audio, "output_active", "is_running", "audio_out");
        Dictionary<string, object?> Camera(string key) => cameras[key].Fields("name=device_name",
            windows ? "uid=device_interface_id" : "uid=device_uid", "instance_id=device_instance_id", "object_id");
        Objects("camera_device_presence_events", "camera", "camera_device_id", Camera);
        Objects("camera_running_observations", "camera", "camera_device_id", Camera, "running", "is_running", "cam_run");
        foreach (var r in Rows("capability_access_observations"))
        {
            var key = r.Key("entry_id");
            w.Add(r.Run, r.At, r.Order, round =>
            {
                var fields = capabilities[key].Fields("capability", "is_packaged", "entry_key");
                foreach (var pair in r.Fields("started_ft=started_at_filetime", "in_use=is_in_use", "stopped_ft=stopped_at_filetime"))
                    fields[pair.Key] = pair.Value;
                if (r.Text("event_kind") == "removed") round.WriteState("capability_access", key, "gone", r.At, "removed");
                else round.WriteState("capability_access", key, "set", r.At, r.Text("event_kind"), fields,
                    clearedFields: r.Number("is_in_use") == 1 && r.Number("stopped_at_filetime") == null ? ["stopped_ft"] : null);
            });
        }

        foreach (var r in Rows("keyboard_presses"))
        {
            var at = r.Id("pressed_at_utc_ms");
            var values = r.Fields(windows ? "code=vk_code" : "code=key_code", "mods=modifiers_at_press", "scan_code", "is_extended");
            values["held_ms"] = r.Number("released_at_utc_ms") is long up ? Math.Max(0, up - at) : null;
            w.Add(r.Run, at, r.Order, round => round.WriteEvent("key_press", at, values));
        }
        var breaks = channels.Where(c => c.Text("channel") == "input" && c.Number("available") == 0).ToLookup(c => c.Run, c => c.Order);
        foreach (var button in Rows("mouse_button_events").GroupBy(r => (r.Run, Button: r.Id("button"))))
        {
            V5Row? down = null;
            void Press(V5Row press, V5Row? up)
            {
                var x = windows ? "x_pixels" : "x_points";
                var y = windows ? "y_pixels" : "y_points";
                var values = press.Fields("button", "x=" + x, "y=" + y);
                if (up != null && !breaks[press.Run].Any(seq => seq > press.Order && seq < up.Order))
                {
                    values["held_ms"] = Math.Max(0, up.At - press.At);
                    values["up_x"] = up.Optional(x);
                    values["up_y"] = up.Optional(y);
                }
                w.Add(press.Run, press.At, press.Order, round => round.WriteEvent("mouse_press", press.At, values));
            }
            foreach (var r in button.OrderBy(r => r.Order))
            {
                if (r.Text("event_kind") == "button_down")
                {
                    if (down != null) Press(down, null);
                    down = r;
                }
                else if (r.Text("event_kind") == "button_up" && down != null) { Press(down, r); down = null; }
            }
            if (down != null) Press(down, null);
        }
    }

    private static long? FileTimeToUtcMs(long? fileTime) => fileTime is long ft ? ft / 10000 - 11644473600000L : null;
}
