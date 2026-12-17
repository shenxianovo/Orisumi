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
    // Normalize both in-memory comparison and persisted key with the same rule so Unicode case folding never diverges.
    internal string CanonicalName => Name.ToUpperInvariant();
    public bool Equals(AccessKey other) => Packaged == other.Packaged && StringComparer.Ordinal.Equals(CanonicalName, other.CanonicalName);
    public override int GetHashCode() => HashCode.Combine(Packaged, StringComparer.Ordinal.GetHashCode(CanonicalName));
}
internal readonly record struct AccessValues(long? Start, long? Stop);
internal sealed record AccessSample(AccessKey Key, AccessValues Values);

internal interface IMediaSource
{
    void Start(Action<string> broken);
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
    private readonly Dictionary<(string Channel, string Endpoint, string Handle), AudioObject> sessions = [];
    private readonly Dictionary<string, CameraSample> devices = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Capability, AccessKey Key), AccessValues> entries = [];
    private readonly Dictionary<(uint Pid, long Created), string> applicationsByBirth = [];
    private readonly HashSet<AudioObject> unlinked = [];
    private bool applicationsChanged;
    private readonly HashSet<string> snapshots = [];
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static string CameraKey(string iface) => iface.ToUpperInvariant();
    private static string AccessEntryId(string capability, AccessKey key) =>
        $"{capability}/{(key.Packaged ? "pkg" : "nonpkg")}/{key.CanonicalName}";

    private void InterruptMedia(string reason)
    {
        media?.Stop();
        foreach (var session in sessions.Values) Gone("audio_session", session.Id, reason);
        foreach (var key in devices.Keys) Gone("camera", key, reason);
        foreach (var (capability, accessKey) in entries.Keys) Gone("capability_access", AccessEntryId(capability, accessKey), reason);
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
            // Retire stale tracked objects and start a new comparison segment on the first complete list.
            foreach (var key in sessions.Keys.Where(k => k.Channel == channel).ToArray())
                if (sessions.Remove(key, out var session)) { unlinked.Remove(session); Gone("audio_session", session.Id, "interrupted"); }
            if (channel == "camera")
            {
                foreach (var key in devices.Keys) Gone("camera", key, "interrupted");
                devices.Clear();
            }
            if (channel is "camera_access" or "microphone_access")
            {
                var capability = channel == "camera_access" ? "webcam" : "microphone";
                foreach (var key in entries.Keys.Where(k => k.Capability == capability).ToArray())
                {
                    Gone("capability_access", AccessEntryId(capability, key.Key), "interrupted");
                    entries.Remove(key);
                }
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
            Set("audio_session", session.Id, "link", new() { ["process"] = id });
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
        var fields = new Dictionary<string, object?>();
        if (previous == null || facts != (previous with { Running = facts.Running }) || process != previousProcess || app != previousApp)
        {
            fields["direction"] = direction;
            fields["endpoint"] = facts.Endpoint;
            fields["endpoint_name"] = facts.EndpointName;
            fields["session_identifier"] = facts.Identifier;
            fields["session_instance"] = facts.Instance;
            fields["pid"] = (long?)facts.Pid;
            fields["launched_at"] = process?.Created is long created ? DateTimeOffset.FromFileTime(created).ToUnixTimeMilliseconds() : null;
            fields["executable_path"] = process?.Path;
            fields["app_id"] = process?.Aumid;
            fields["app_name"] = process?.Name;
            fields["elevated"] = process?.Elevated;
            fields["process"] = app ?? "";
        }
        if (previous == null || previous.Running != sample.Running) fields[direction + "_active"] = sample.Running;
        if (fields.Count != 0) Set("audio_session", session.Id, previous == null ? kind : "changed", fields);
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
        Gone("audio_session", session.Id, "disappeared");
    }

    private void ReadCameras()
    {
        var read = media!.Cameras();
        var kind = MediaCoverage("camera", read);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sample in read.Items)
        {
            var camKey = CameraKey(sample.Interface);
            seen.Add(camKey);
            devices.TryGetValue(camKey, out var old);
            var facts = old == null ? sample : old with { Instance = old.Instance ?? sample.Instance, Name = old.Name ?? sample.Name };
            if (old == facts) continue;
            devices[camKey] = facts;
            Set("camera", camKey, kind,
                new() { ["uid"] = facts.Interface, ["instance_id"] = facts.Instance, ["name"] = facts.Name });
        }
        if (!read.Complete) return;
        foreach (var key in devices.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            Gone("camera", key, "disappeared");
            devices.Remove(key);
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
            if (!fresh && entry == sample.Values) continue;
            entries[key] = sample.Values;
            var inUse = sample.Values.Stop == 0;
            var values = new Dictionary<string, object?> { ["capability"] = capability, ["is_packaged"] = sample.Key.Packaged,
                ["entry_key"] = sample.Key.Name, ["started_ft"] = sample.Values.Start,
                ["in_use"] = sample.Values.Stop == null ? null : inUse };
            if (!inUse) values["stopped_ft"] = sample.Values.Stop;
            var id = AccessEntryId(capability, sample.Key);
            var at = Now;
            pending.Add(round => round.WriteState("capability_access", id, "set", at, fresh ? kind : "changed", values,
                values.Where(p => p.Value == null).Select(p => p.Key), clearedFields: inUse ? ["stopped_ft"] : null));
        }
        if (!read.Complete) return;
        foreach (var key in entries.Keys.Where(k => k.Capability == capability && !seen.Contains(k.Key)).ToArray())
        {
            Gone("capability_access", AccessEntryId(capability, key.Key), "removed");
            entries.Remove(key);
        }
    }
}
