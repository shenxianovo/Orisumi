using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class EventQuery
{
    internal static IEnumerable<EventEntry> Read(Store store, QueryRange range, string[] sources, string[] kinds, string? match)
    {
        if (range.From >= range.To) return [];
        var titles = new Lazy<TitleRules>(() => TitleRules.Read(store));
        // Output filters do not exclude evidence needed by another source.
        var opened = sources.ToList();
        if (sources.Contains("browser") && (kinds.Length == 0 || kinds.Contains("visit"))) opened.AddRange(["x", "bilibili"]);
        if (sources.Any(s => s is "macos" or "windows"))
        {
            if (kinds.Length == 0 || kinds.Contains("attention")) opened.AddRange(["browser", "macos", "windows", "claude", "codex", "antigravity", "chatgpt"]);
            if (kinds.Length == 0 || kinds.Contains("presence")) opened.AddRange(["claude", "codex", "antigravity", "vrchat"]);
        }
        var devices = FactDevice.Read(store, [.. opened]).ToDictionary(d => d.Key, d => new EventSink(d, range, sources, kinds, match));
        var timelines = new List<ActivitySummary>();
        foreach (var events in devices.Values)
        {
            var facts = events.Facts;
            Scan(events);
            if (ActivityQuery.HasPresence(facts) && (events.Wants("presence") || events.Wants("attention")))
                timelines.Add(ActivityQuery.ReadDevice(facts, range, events.NeedsAttention ? titles.Value : null,
                    includeTabs: true, playing: events.NeedsIdleFacts ? span =>
                    {
                        if (!span.Value.RemoteClient) events.Accompanying.Add(AccompanyingFact.Audio(span));
                    } : null));
        }
        SiteEvents.Read(devices, range);
        RemoteDesktop.Resolve(timelines.Where(s => !s.Device.IsPhone), deduct: false);
        foreach (var summary in timelines)
        {
            var events = devices[summary.Device.Key];
            if (events.Emits(summary.Device.Platform)) ActivityEvents.Emit(events, summary);
        }

        return devices.Values.SelectMany(d => d.Entries)
            .OrderBy(e => e.At).ThenBy(e => e.Device, StringComparer.Ordinal)
            .ThenBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Ref, StringComparer.Ordinal);
    }

    private static void Scan(EventSink events)
    {
        foreach (var (source, streams) in events.Facts.Sources)
        {
            var emit = events.Emits(source);
            switch (source)
            {
                case "browser" when emit: BrowserEvents.Read(streams, events); break;
                case "claude" or "codex" or "antigravity" or "chatgpt": AgentEvents.Read(source, streams, events); break;
                case "vrchat" when emit || events.NeedsIdleFacts: VRChatEvents.Read(streams, events); break;
                case "valorant" when emit: SourceEvents.Valorant(streams, events); break;
                case "xiaomi" when emit: SourceEvents.Xiaomi(streams, events); break;
            }
            if (!emit) continue;
            var covered = SourceTables.For(source);
            var desktop = source is "windows" or "macos";
            // Supplemental rows (e.g. token usage) and individual presses are opt-in.
            if (covered != null && !events.NamesAny(covered) && !(desktop && (events.Wants("key_press") || events.Wants("mouse_press")))) continue;
            bool Include(string kind) => covered == null ? events.Wants(kind) :
                events.Names(kind) && (!covered.Contains(kind) || desktop && kind is "key_press" or "mouse_press");
            foreach (var (at, row, stamp) in GenericReader.Events(source, streams, events.Range, Include))
                events.Add(source, row.Kind, at, row.Summary, stamp, row.Data);
        }
    }
}
