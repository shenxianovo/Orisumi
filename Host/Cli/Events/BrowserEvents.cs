using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class BrowserEvents
{
    internal static void Read(IReadOnlyList<FactStream> streams, EventSink events, Store store)
    {
        var range = events.Range;
        if (events.Wants("visit"))
        {
            foreach (var (at, v, stamp) in BrowserQuery.Visits(events.Facts, range, streams, store: store))
            {
                var data = new JsonObject
                {
                    ["browser"] = v.Browser, ["profile_id"] = v.Profile, ["url"] = v.Url,
                    ["title"] = v.Title, ["transition"] = v.Transition
                };
                if (v.TitleObservedAt is long observed) data["title_observed_at"] = range.Format(observed);
                events.Add("browser", "visit", at, v.Title is { Length: > 0 } ? v.Title : v.Url, stamp, data);
            }
        }
        if (events.Wants("download"))
            foreach (var (start, d, stamp) in BrowserQuery.Downloads(events.Facts.Key, range, streams))
                events.Add("browser", "download", start, d.Summary, stamp,
                    new() { ["url"] = d.Url, ["path"] = d.Path, ["state"] = d.State });
        if (!events.Wants("bookmark_added") && !events.Wants("bookmark_used")) return;
        foreach (var (at, b, stamp) in BrowserQuery.Bookmarks(events.Facts.Key, range, streams))
        {
            if (!events.Wants(b.Kind)) continue;
            events.Add("browser", b.Kind, at, b.Summary, stamp, new()
            {
                ["browser"] = b.Browser, ["profile_id"] = b.Profile, ["url"] = b.Url, ["title"] = b.Title
            });
        }
    }
}
