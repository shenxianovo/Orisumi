using Orisumi.Capture.Segments;

namespace Orisumi.Cli.Migrate;

internal sealed partial class V5Database
{
    private static Dictionary<string, object?> Usage(V5Row r) => r.Fields("response_id", "recorded_at=recorded_at_utc_ms", "model",
        "input_tokens=total_input_tokens", "cache_read_tokens=cache_read_input_tokens", "cache_write_tokens=cache_write_input_tokens",
        "output_tokens=total_output_tokens", "reasoning_tokens=reasoning_output_tokens");

    private void Claude(V5SegmentBuilder w)
    {
        var sessions = Index("sessions", "session_id");
        var contents = Index("event_contents", "observation_id");
        var sources = Index("source_records", "observation_id");
        var referenced = new HashSet<string>();
        foreach (var r in Rows("source_file_events"))
        {
            var key = r.Key("source_id");
            var fields = r.Fields("path=source_path", "kind", "file_identity", "previous_offset", "observed_length");
            w.Add(r.Run, r.At, r.Id("event_id"), round =>
                round.WriteState("source_file", key, "set", r.At, "replay", fields, fields.Where(p => p.Value == null).Select(p => p.Key)));
        }
        foreach (var table in new[] { "transcript_events", "session_title_observations", "response_token_usage_observations" })
        foreach (var r in Rows(table))
        {
            var id = r.Key("observation_id");
            var src = sources.GetValueOrDefault(id);
            var run = src?.Run ?? w.FirstRun;
            var session = r.Key("session_id");
            referenced.Add(session);
            var eventAt = r.Number("created_at_utc_ms") ?? r.Number("recorded_at_utc_ms");
            var at = Math.Max(eventAt ?? w.Start(run), w.Start(run));
            w.Add(run, at, r.Id("observation_id"), round =>
            {
                var properties = new Dictionary<string, object?>();
                if (round.GetState("session", session) == null)
                    properties["parent_session"] = sessions.GetValueOrDefault(session)?.Text("parent_session_id") ?? "";
                if (table == "session_title_observations")
                {
                    var field = r.Key("kind") == "custom" ? "custom_title" : "ai_title";
                    properties[field] = r.Text("title");
                    round.WriteState("session", session, "set", at, "replay", properties, properties[field] == null ? [field] : null);
                    return;
                }
                if (properties.Count > 0) round.WriteState("session", session, "set", at, "replay", properties);
                if (table == "transcript_events")
                {
                    var fields = r.Fields("uuid", "parent_uuid", "row_type", "block_type", "created_at=created_at_utc_ms", "cwd", "git_branch",
                        "entrypoint", "response_id", "prompt_source", "permission_mode", "tool_use_id", "is_sidechain", "agent_id");
                    fields["session"] = session;
                    fields["content"] = contents.GetValueOrDefault(id)?.Text("payload_json");
                    fields["src"] = src?.Text("source_path") is { Length: > 0 } path ? Path.GetFileName(path.Replace('\\', '/')) + ":" + src.Key("source_line") : null;
                    round.WriteEvent("event", at, fields, eventAtUtcMs: eventAt);
                }
                else
                {
                    var fields = Usage(r);
                    fields["session"] = session;
                    round.WriteEvent("usage", at, fields, eventAtUtcMs: eventAt);
                }
            });
        }
        foreach (var (id, r) in sessions.Where(s => !referenced.Contains(s.Key)))
            w.Add(w.FirstRun, w.Start(w.FirstRun), 0, round => round.WriteState("session", id, "set", w.Start(w.FirstRun), "replay",
                new Dictionary<string, object?> { ["parent_session"] = r.Text("parent_session_id") ?? "" }));
    }

    private void Codex(V5SegmentBuilder w)
    {
        var threads = Index("threads", "thread_id");
        var rollouts = Index("rollouts", "rollout_id");
        var contents = Index("event_contents", "event_id");
        var observations = Index("database_observations", "observation_id");
        var referenced = new HashSet<string>();
        var referencedTurns = new HashSet<(string Thread, string Turn)>();
        Dictionary<string, object?> Static(string id)
        {
            var r = threads.GetValueOrDefault(id);
            var fields = r?.Fields("created_at=created_at_utc_ms", "cwd", "git_branch", "git_sha", "git_origin_url", "source", "originator") ?? [];
            fields["parent_thread"] = r?.Text("parent_thread_id") ?? "";
            return fields;
        }
        foreach (var r in Rows("source_file_events"))
        {
            var key = rollouts.GetValueOrDefault(r.Key("rollout_id"))?.Text("name") ?? r.Key("rollout_id");
            var fields = r.Fields("path=source_path", "kind", "file_identity", "previous_offset", "observed_length");
            w.Add(r.Run, r.At, r.Id("event_id"), round =>
                round.WriteState("source_file", key, "set", r.At, "replay", fields, fields.Where(p => p.Value == null).Select(p => p.Key)));
        }
        foreach (var (table, field, column) in new[] { ("thread_name_observations", "name", "name"),
            ("thread_archive_observations", "archived", "archived"), ("thread_pin_observations", "pinned", "is_pinned") })
        foreach (var r in Rows(table))
        {
            var id = r.Key("thread_id");
            referenced.Add(id);
            var obs = observations[r.Key("database_observation_id")];
            var at = obs.Id("started_at_utc_ms");
            w.Add(obs.Run, at, r.Order, round =>
            {
                var fields = round.GetState("thread", id) == null ? Static(id) : [];
                fields[field] = r.Optional(column);
                round.WriteState("thread", id, "set", at, "poll", fields, fields[field] == null ? [field] : null);
            });
        }
        foreach (var table in new[] { "rollout_events", "response_token_usage_events" })
        foreach (var r in Rows(table))
        {
            var thread = r.Key("thread_id");
            referenced.Add(thread);
            var eventAt = r.Number("completed_at_utc_ms") ?? r.Number("recorded_at_utc_ms") ?? r.Number("started_at_utc_ms");
            var at = Math.Max(eventAt ?? w.Start(r.Run), w.Start(r.Run));
            var item = table == "rollout_events";
            var turnId = r.Text("turn_id");
            var kind = item ? r.Text("kind") : null;
            var content = item ? contents.GetValueOrDefault(r.Key("event_id"))?.Text("payload_json") : null;
            var fields = item ? r.Fields("kind", "item_id", "item_type", "call_id", "recorded_at=recorded_at_utc_ms",
                "started_at=started_at_utc_ms", "completed_at=completed_at_utc_ms") : Usage(r);
            fields["thread"] = thread;
            fields["turn_id"] = turnId;
            if (item)
            {
                fields["content"] = content;
                if (r.Optional("rollout_id") != null)
                    fields["src"] = rollouts[r.Key("rollout_id")].Key("name") + ":" + r.Key("source_line");
            }
            else fields["total_tokens"] = r.Number("total_tokens");
            var started = item ? r.Number("started_at_utc_ms") : null;
            var completed = item ? r.Number("completed_at_utc_ms") : null;
            var recorded = item ? r.Number("recorded_at_utc_ms") : null;
            if (item && turnId is { Length: > 0 } && kind is "turn_started" or "turn_completed" or "turn_aborted" or "turn_context")
                referencedTurns.Add((thread, turnId));
            w.Add(r.Run, at, r.Id("event_id"), round =>
            {
                if (round.GetState("thread", thread) == null) round.WriteState("thread", thread, "set", at, "replay", Static(thread));
                if (item && turnId is { Length: > 0 } && kind is "turn_started" or "turn_completed" or "turn_aborted" or "turn_context")
                {
                    var turnKey = $"{thread}/{turnId}";
                    var tf = new Dictionary<string, object?>();
                    if (round.GetState("turn", turnKey) == null) tf["thread"] = thread;
                    if (kind == "turn_context") tf["context_json"] = content;
                    else if (kind == "turn_started")
                    {
                        tf["started_at"] = started ?? recorded;
                        tf["status"] = "started";
                    }
                    else
                    {
                        if (started != null && round.GetState("turn", turnKey)?.Values.ContainsKey("started_at") != true)
                            tf["started_at"] = started;
                        tf["ended_at"] = completed ?? recorded;
                        tf["status"] = kind == "turn_completed" ? "completed" : "aborted";
                    }
                    round.WriteState("turn", turnKey, "set", at, "replay", tf, eventAtUtcMs: eventAt);
                }
                round.WriteEvent(item ? "item" : "usage", at, fields, eventAtUtcMs: eventAt);
            });
        }
        foreach (var r in Rows("turns"))
        {
            var thread = r.Key("thread_id");
            var turnId = r.Key("turn_id");
            if (referencedTurns.Contains((thread, turnId))) continue;
            referenced.Add(thread);
            var started = r.Number("started_at_utc_ms");
            var at = Math.Max(started ?? w.Start(w.FirstRun), w.Start(w.FirstRun));
            var run = w.RunForTime(at);
            w.Add(run, at, 0, round =>
            {
                if (round.GetState("thread", thread) == null) round.WriteState("thread", thread, "set", at, "replay", Static(thread));
                var tf = new Dictionary<string, object?> { ["thread"] = thread };
                if (started != null) tf["started_at"] = started;
                round.WriteState("turn", $"{thread}/{turnId}", "set", at, "replay", tf, eventAtUtcMs: started);
            });
        }
        foreach (var id in threads.Keys.Except(referenced))
            w.Add(w.FirstRun, w.Start(w.FirstRun), 0, round => round.WriteState("thread", id, "set", w.Start(w.FirstRun), "replay", Static(id)));
    }
}
