using Orisumi.Capture.Storage;
using Microsoft.Data.Sqlite;

namespace Orisumi.Collectors.Windows;

internal readonly record struct MediaOptions(bool Microphone, bool AudioOutput, bool Camera)
{
    internal IEnumerable<string> Channels()
    {
        if (Microphone) { yield return "microphone"; yield return "microphone_access"; }
        if (AudioOutput) yield return "audio_output";
        if (Camera) { yield return "camera"; yield return "camera_access"; }
    }
}

internal sealed record MediaRead<T>(List<T> Items, bool Complete = true);
internal sealed record AudioSample(string Endpoint, string? EndpointName, string Handle, string? Identifier,
    string? Instance, uint? Pid, bool SystemSounds, bool? Running, bool Ended = false, long? FirstObservedFiletime = null);
internal sealed record CameraSample(string Interface, string? Instance, string? Name);
internal readonly record struct AccessKey(bool Packaged, string Name)
{
    public bool Equals(AccessKey other) => Packaged == other.Packaged && StringComparer.OrdinalIgnoreCase.Equals(Name, other.Name);
    public override int GetHashCode() => HashCode.Combine(Packaged, StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
}
internal readonly record struct AccessValues(long? Start, long? Stop);
internal sealed record AccessSample(AccessKey Key, AccessValues Values);

internal interface IMediaSource
{
    void Start();
    void Stop();
    MediaRead<AudioSample> Audio(string channel);
    IReadOnlyList<ProcessFacts> ProcessChain(string channel, uint pid, ProcessFacts? known);
    MediaRead<CameraSample> Cameras();
    MediaRead<AccessSample> Access(string capability);
    AccessSample? AccessByName(string capability, AccessKey key, out bool complete);
}

internal sealed partial class WindowsObservations
{
    private sealed class AudioObject(long firstObserved)
    {
        internal readonly long FirstObserved = firstObserved;
        internal readonly string Id = NewId();
        internal AudioSample? Facts;
        internal ProcessFacts? Process;
        internal string? Application;
        internal List<ProcessFacts> Candidates = [];
    }
    private sealed class CameraObject(CameraSample facts)
    {
        internal string Id = NewId();
        internal CameraSample Facts = facts;
    }
    private sealed class AccessEntry
    {
        internal string Id = NewId();
        internal AccessValues Values;
    }

    private readonly Dictionary<(string Channel, string Endpoint, string Handle), AudioObject> sessions = [];
    private readonly Dictionary<string, CameraObject> devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Capability, AccessKey Key), AccessEntry> entries = [];
    private readonly Dictionary<(uint Pid, long Created), string> applicationsByBirth = [];
    private readonly HashSet<AudioObject> unlinked = [];
    private bool applicationsChanged;
    private readonly HashSet<string> snapshots = [];
    private bool registeredNameCollation;
    private static string NewId() => Guid.NewGuid().ToString("N");

    // Windows compares these names ignoring case, beyond the ASCII folding of SQLite NOCASE. Resolve them with Unicode case
    // differences on the writer connection; the database remains readable with stock SQLite.
    private void RegisterNameCollation(SqliteCommand command)
    {
        if (registeredNameCollation) return;
        command.Connection!.CreateCollation("windows_ordinal_ignore_case", StringComparer.OrdinalIgnoreCase.Compare);
        registeredNameCollation = true;
    }

    private void InterruptMedia(string reason)
    {
        media?.Stop();
        foreach (var channel in options.Channels()) Channel(channel, false, reason);
        sessions.Clear();
        unlinked.Clear();
        devices.Clear();
        entries.Clear();
        snapshots.Clear();
    }

    private void RefreshMedia(bool includeAccess)
    {
        foreach (var channel in options.Channels())
            if (includeAccess || !channel.EndsWith("_access", StringComparison.Ordinal)) RefreshMedia(channel);
    }

    internal void RefreshMedia(string channel)
    {
        if (!Observing || media == null) return;
        switch (channel)
        {
            case "microphone" when options.Microphone:
            case "audio_output" when options.AudioOutput: ReadAudio(channel); break;
            case "camera" when options.Camera: ReadCameras(); break;
            case "microphone_access" when options.Microphone: ReadAccess(channel, "microphone"); break;
            case "camera_access" when options.Camera: ReadAccess(channel, "webcam"); break;
        }
    }

    private string MediaCoverage<T>(string channel, MediaRead<T> read)
    {
        if (read.Complete && availability.TryGetValue(channel, out var coverage) && !coverage.Available)
        {
            // An incomplete enumeration cannot establish disappearances during the gap.
            // The first complete list starts a new comparison segment for this channel.
            foreach (var key in sessions.Keys.Where(k => k.Channel == channel).ToArray())
                if (sessions.Remove(key, out var session)) unlinked.Remove(session);
            if (channel == "camera") devices.Clear();
            if (channel is "camera_access" or "microphone_access")
            {
                var capability = channel == "camera_access" ? "webcam" : "microphone";
                foreach (var key in entries.Keys.Where(k => k.Capability == capability).ToArray()) entries.Remove(key);
            }
            snapshots.Remove(channel);
        }
        Channel(channel, read.Complete);
        var kind = snapshots.Contains(channel) ? "appeared" : "snapshot";
        if (read.Complete) snapshots.Add(channel);
        return kind;
    }

    private void RememberApplication(ProcessFacts app)
    {
        if (!options.Microphone && !options.AudioOutput) return;
        if (app.Created is long birth) applicationsByBirth[(app.Pid, birth)] = app.Id;
        applicationsChanged = true;
    }

    private void LinkApplications()
    {
        if (!applicationsChanged) return;
        applicationsChanged = false;
        foreach (var session in unlinked.ToArray())
        {
            if (FindApplication(session.Candidates) is not { } id) continue;
            session.Application = id;
            unlinked.Remove(session);
            pending.Add((c, _) => c.Execute("UPDATE audio_sessions SET process_instance_id=$p0 WHERE audio_session_id=$p1 AND process_instance_id IS NULL", id, session.Id));
        }
    }

    private static bool SameImage(ProcessFacts parent, ProcessFacts child) =>
        parent.Path != null && string.Equals(parent.Path, child.Path, StringComparison.OrdinalIgnoreCase);

    private string? FindApplication(List<ProcessFacts> chain)
    {
        foreach (var process in chain)
        {
            if (identities.ContainsKey(process.Id)) return process.Id;
            if (process.Created is long birth && applicationsByBirth.TryGetValue((process.Pid, birth), out var id)) return id;
        }
        return null;
    }

    private void ReadAudio(string channel)
    {
        var read = media!.Audio(channel);
        foreach (var sample in read.Items)
            if (sample.Ended) EndAudio(channel, sample);
        var kind = MediaCoverage(channel, read);
        var seen = new HashSet<(string, string, string)>();
        foreach (var sample in read.Items)
            if (!sample.SystemSounds && !sample.Ended) seen.Add((channel, sample.Endpoint, sample.Handle));
        if (read.Complete)
            foreach (var key in sessions.Keys.Where(k => k.Channel == channel && !seen.Contains(k)).ToArray()) EndSession(key);
        foreach (var sample in read.Items)
        {
            if (sample.SystemSounds) continue;
            var key = (channel, sample.Endpoint, sample.Handle);
            if (!sample.Ended && seen.Remove(key)) ObserveAudio(channel, sample, kind);
        }
    }

    internal void ObserveAudio(string channel, AudioSample sample, string kind = "appeared")
    {
        if (!Observing || sample.SystemSounds) return;
        var key = (channel, sample.Endpoint, sample.Handle);
        if (sample.Ended && sessions.ContainsKey(key)) { EndSession(key); return; }
        var direction = channel == "microphone" ? "input" : "output";
        var table = $"audio_{direction}_observations";
        if (!sessions.TryGetValue(key, out var session)) sessions[key] = session = new(sample.FirstObservedFiletime ?? DateTime.UtcNow.ToFileTimeUtc());
        var previous = session.Facts;
        var previousProcess = session.Process;
        var previousApp = session.Application;
        var facts = sample with {
            EndpointName = previous?.EndpointName ?? sample.EndpointName, Identifier = previous?.Identifier ?? sample.Identifier,
            Instance = previous?.Instance ?? sample.Instance, Pid = previous?.Pid ?? sample.Pid
        };
        session.Facts = facts;
        if (facts.Pid is uint pid && (session.Application == null || previousProcess is not { Created: not null,
            Path: not null, Aumid: not null, Name: not null, Elevated: not null }))
        {
            var chain = media!.ProcessChain(channel, pid, previousProcess);
            if (chain.Count > 0 && chain[0].Created <= session.FirstObserved && (previousProcess?.Created == null || chain[0].Created == previousProcess.Created))
            {
                session.Process = chain[0];
                if (session.Application == null)
                {
                    var candidates = new List<ProcessFacts> { chain[0] };
                    // Only helpers of the same executable belong to a parent: a program that explorer or a launcher
                    // started is its own app. An older parent rules out a reused PID.
                    for (var i = 1; i < chain.Count && chain[i].Created < chain[i - 1].Created && SameImage(chain[i], chain[0]); i++)
                        candidates.Add(chain[i]);
                    // An exited ancestor can still be identified by an application observation later in this run.
                    if (candidates.Count >= session.Candidates.Count) session.Candidates = candidates;
                    session.Application = FindApplication(session.Candidates);
                    if (session.Application == null) unlinked.Add(session);
                    else unlinked.Remove(session);
                }
            }
        }
        var process = session.Process;
        var app = session.Application;
        if (previous == null || facts != (previous with { Running = facts.Running }) || process != previousProcess || app != previousApp)
        {
            pending.Add((c, run) => c.Execute("""
                INSERT INTO audio_sessions VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13)
                ON CONFLICT(audio_session_id) DO UPDATE SET endpoint_name=coalesce(endpoint_name,excluded.endpoint_name),
                    session_identifier=coalesce(session_identifier,excluded.session_identifier),
                    session_instance_identifier=coalesce(session_instance_identifier,excluded.session_instance_identifier),
                    pid=coalesce(pid,excluded.pid), created_at_filetime=coalesce(created_at_filetime,excluded.created_at_filetime),
                    executable_path=coalesce(executable_path,excluded.executable_path), aumid=coalesce(aumid,excluded.aumid),
                    app_name=coalesce(app_name,excluded.app_name), is_elevated=coalesce(is_elevated,excluded.is_elevated),
                    process_instance_id=coalesce(process_instance_id,excluded.process_instance_id)
                """, session.Id, run, direction, facts.Endpoint, facts.EndpointName, facts.Identifier, facts.Instance, (long?)facts.Pid,
                process?.Created, process?.Path, process?.Aumid, process?.Name, process?.Elevated, app));
        }
        if (previous == null || previous.Running != sample.Running)
        {
            var seq = ++sequence;
            var at = Now;
            if (previous == null) Row("audio_session_presence_events", seq, at, session.Id, kind);
            Row(table, seq, at, session.Id, sample.Running);
        }
        if (sample.Ended) EndSession(key);
    }

    internal void EndAudio(string channel, AudioSample sample)
    {
        var key = (channel, sample.Endpoint, sample.Handle);
        if (sessions.ContainsKey(key)) EndSession(key);
    }

    private void EndSession((string Channel, string Endpoint, string Handle) key)
    {
        var session = sessions[key];
        sessions.Remove(key);
        unlinked.Remove(session);
        var seq = ++sequence;
        var at = Now;
        var table = key.Channel == "microphone" ? "audio_input_observations" : "audio_output_observations";
        if (session.Facts!.Running != false) Row(table, seq, at, session.Id, false);
        Row("audio_session_presence_events", seq, at, session.Id, "disappeared");
    }

    private void ReadCameras()
    {
        var read = media!.Cameras();
        var kind = MediaCoverage("camera", read);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in read.Items)
        {
            seen.Add(sample.Interface);
            var fresh = !devices.TryGetValue(sample.Interface, out var camera);
            camera ??= new(sample);
            var facts = camera.Facts with { Instance = camera.Facts.Instance ?? sample.Instance, Name = camera.Facts.Name ?? sample.Name };
            if (fresh || facts != camera.Facts)
            {
                devices[sample.Interface] = camera;
                camera.Facts = facts;
                pending.Add((c, _) =>
                {
                    RegisterNameCollation(c);
                    camera.Id = (string)c.Scalar("""
                        INSERT INTO camera_devices VALUES($p0,coalesce((SELECT device_interface_id FROM camera_devices
                            WHERE device_interface_id=$p1 COLLATE windows_ordinal_ignore_case),$p1),$p2,$p3)
                        ON CONFLICT(device_interface_id) DO UPDATE SET device_instance_id=coalesce(device_instance_id,excluded.device_instance_id),
                            device_name=coalesce(device_name,excluded.device_name) RETURNING camera_device_id
                        """, camera.Id, facts.Interface, facts.Instance, facts.Name)!;
                });
            }
            if (fresh) Presence(camera, kind);
        }
        if (!read.Complete) return;
        foreach (var key in devices.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            Presence(devices[key], "disappeared");
            devices.Remove(key);
        }

        void Presence(CameraObject camera, string change)
        {
            var seq = ++sequence;
            var at = Now;
            pending.Add((c, run) => c.InsertRow("camera_device_presence_events", [run, seq, at, camera.Id, change]));
        }
    }

    private void ReadAccess(string channel, string capability)
    {
        var listed = media!.Access(capability);
        var samples = new List<AccessSample>(listed.Items);
        var complete = listed.Complete;
        // Enumeration by index can skip the next child when an earlier child is deleted.
        // Reopen every missing known entry by name before treating it as removed.
        if (complete)
        {
            var enumerated = samples.Where(s => s.Values.Start is not <= 0).Select(s => s.Key).ToHashSet();
            foreach (var existing in entries.Keys.Where(k => k.Capability == capability && !enumerated.Contains(k.Key)))
            {
                var sample = media.AccessByName(capability, existing.Key, out var readable);
                complete &= readable;
                if (sample != null) samples.Add(sample);
            }
        }
        var read = new MediaRead<AccessSample>(samples, complete);
        var kind = MediaCoverage(channel, read);
        var seen = new HashSet<AccessKey>();
        foreach (var sample in read.Items)
        {
            var key = (capability, sample.Key);
            if (sample.Values.Start <= 0) continue;
            seen.Add(sample.Key);
            var fresh = !entries.TryGetValue(key, out var entry);
            // Only a positive start establishes an entry. An unreadable start can update an established entry.
            if (fresh && sample.Values.Start is not > 0) continue;
            if (entry == null)
            {
                entries[key] = entry = new();
                pending.Add((c, _) =>
                {
                    RegisterNameCollation(c);
                    if (c.Scalar("""
                        SELECT entry_id FROM capability_access_entries WHERE capability=$p0 AND is_packaged=$p1
                            AND entry_key=$p2 COLLATE windows_ordinal_ignore_case
                        """, capability, sample.Key.Packaged, sample.Key.Name) is string id) entry.Id = id;
                    else c.Execute("INSERT INTO capability_access_entries VALUES($p0,$p1,$p2,$p3)",
                        entry.Id, capability, sample.Key.Packaged, sample.Key.Name);
                });
            }
            if (fresh || entry.Values != sample.Values) Observe(entry, fresh ? kind : "changed", sample.Values);
            entry.Values = sample.Values;
        }
        if (!read.Complete) return;
        foreach (var key in entries.Keys.Where(k => k.Capability == capability && !seen.Contains(k.Key)).ToArray())
        {
            Observe(entries[key], "removed", default);
            entries.Remove(key);
        }

        void Observe(AccessEntry entry, string change, AccessValues values)
        {
            var seq = ++sequence;
            var at = Now;
            bool? inUse = values.Stop == null ? null : values.Stop == 0;
            pending.Add((c, run) => c.InsertRow("capability_access_observations",
                [run, seq, at, entry.Id, change, values.Start, inUse, inUse == false ? values.Stop : null]));
        }
    }
}
