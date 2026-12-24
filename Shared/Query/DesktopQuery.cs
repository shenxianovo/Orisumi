using Orisumi.Core;

namespace Orisumi.Query;

public sealed record AppInfo(string? Name, string? Id);
public enum ForegroundStatus { Unknown, None, Known }
public sealed record ForegroundApp(EntityKey? Process, AppInfo App, ForegroundStatus Status);
public sealed record AudioOutput(EntityKey Session, EntityKey? Process, AppInfo App, bool? Active, bool RemoteClient);

// Estimated marks imported history without idle detection.
public readonly record struct PresenceState(string Name, bool Estimated = false);

public sealed record DesktopActivity(string Device, string? DeviceName,
    IReadOnlyList<Entity<AppInfo>> Processes,
    IReadOnlyList<Interval<PresenceState>> States,
    IReadOnlyList<Interval<PresenceState>> Presence,
    IReadOnlyList<Interval<ForegroundApp>> Foreground,
    IReadOnlyList<Interval<AudioOutput>> Audio,
    IReadOnlyList<Interval<string>> Outages);

public static class DesktopQuery
{
    // Keep sessions separate even when the same app plays through several of them at once.
    public static IEnumerable<DesktopActivity> Read(Store store, QueryRange range, string? device = null)
    {
        if (range.From >= range.To) yield break;
        foreach (var facts in FactDevice.Read(store))
        {
            if (device != null && facts.Key != device) continue;
            var sources = facts.Sources.Where(s => s.Key is "macos" or "windows").ToArray();
            if (sources.Length == 0) continue;
            var processes = new List<Entity<AppInfo>>();
            var states = new List<Interval<PresenceState>>();
            var foreground = new List<Interval<ForegroundApp>>();
            var audio = new List<Interval<AudioOutput>>();
            var outages = new List<Interval<string>>();
            foreach (var (source, streams) in sources)
            foreach (var stream in streams)
            {
                if (DesktopStream.Open(source, stream, range) is not { } reader) continue;
                states.AddRange(reader.States());
                outages.AddRange(reader.Outages());
                foreground.AddRange(reader.Foreground().Select(x => x.Span));
                audio.AddRange(reader.Audio());
                processes.AddRange(reader.ReferencedProcesses);
            }
            yield return new(facts.Key, facts.Name, processes,
                states.Where(s => s.Stamp != null).OrderBy(s => s.Start).ToArray(), ActivityQuery.PresenceFor(states, range),
                Intervals.Overlay(foreground), audio.OrderBy(s => s.Start).ToArray(), outages.OrderBy(s => s.Start).ToArray());
        }
    }
}
