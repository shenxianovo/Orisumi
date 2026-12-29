using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class ActivityEvents
{
    internal static JsonObject? RemoteData(this AttentionSpan span) => span.Remote is not { } remote ? null
        : new() { ["device"] = remote.Key, ["device_name"] = remote.Name };

    internal static void Emit(EventSink events, ActivitySummary desktop)
    {
        var facts = desktop.Device;
        if (events.Wants("presence"))
            foreach (var span in PresenceSpan.Split(desktop.States, events.Accompanying))
                events.Add(facts.Platform, "presence", span.Start, span.State, span.Stamp, span.Data(), span.End);
        if (!events.Wants("attention")) return;
        foreach (var span in desktop.Attention)
        {
            var (app, title, tab) = span.Value;
            var data = new JsonObject
            {
                ["active_ms"] = span.Active, ["remote_ms"] = span.Deducted,
                ["app"] = app.Name, ["app_id"] = app.Id, ["title"] = title
            };
            if (span.RemoteData() is { } remote) data["remote"] = remote;
            if (ActivityQuery.IsBrowser(facts.Platform, app))
                data["tab"] = tab == null ? null : new JsonObject { ["url"] = tab.Url, ["title"] = tab.Title };
            if (events.Agents.Data(span.Value) is { } agent) data["agent"] = agent;
            var summary = string.Join(" — ", new[] { app.Name, title, tab?.Title }.Where(s => !string.IsNullOrEmpty(s)));
            events.Add(facts.Platform, "attention", span.Start, summary, span.Stamp, data, span.End);
        }
    }
}
