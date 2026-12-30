using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class TabDatabase
{
    internal static void Capture(Observation o)
    {
        var browser = $"{o.Profile}/{o.Session}";
        var data = o.Data;
        string Window(long id) => $"{browser}/w/{id}";
        string Tab(long id) => $"{browser}/t/{id}";
        string? Focus(string field) => data.Field(field).ValueKind switch
        {
            JsonValueKind.Null => "", JsonValueKind.Undefined => null, _ => Window(Id(data, field))
        };
        Dictionary<string, object?> BrowserFields() => new() { ["browser"] = o.Browser, ["profile_id"] = o.Profile, ["browser_session"] = o.Session };
        Dictionary<string, object?> WindowFields(long id) => new() { ["browser_key"] = browser, ["window_id"] = id };
        string? Read(string kind, string key, string field) => o.Round.GetState(kind, key)?.Values.GetValueOrDefault(field) as string;
        void Patch(string kind, string key, Dictionary<string, object?> fields) => o.Patch(kind, key, Observation.Fields(fields));
        void SetFocus(string? window)
        {
            var fields = BrowserFields();
            fields["focused_window"] = window;
            Patch("browser", browser, fields);
        }
        void SetWindow(long id, string? active, bool mentionsActive)
        {
            var fields = WindowFields(id);
            if (mentionsActive) fields["active_tab"] = active;
            Patch("window", Window(id), fields);
        }
        Dictionary<string, object?> TabFields(JsonElement tab, string window) =>
            new() { ["window"] = window, ["url"] = tab.Text("url"), ["title"] = tab.Text("title") };
        void Created(JsonElement tab)
        {
            var key = Tab(Id(tab, "id"));
            var owner = Id(tab, "windowId");
            var active = tab.Flag("active");
            SetWindow(owner, active == true ? key : null, active == true || active == false && Read("window", Window(owner), "active_tab") == key);
            Patch("tab", key, TabFields(tab, Window(owner)));
        }
        void Depart(string key, bool removed)
        {
            if (Read("tab", key, "window") is { Length: > 0 } window && Read("window", window, "active_tab") == key)
                Patch("window", window, new() { ["active_tab"] = null });
            if (removed) o.Gone("tab", key);
            else Patch("tab", key, new() { ["window"] = "" });
        }

        switch (o.Kind)
        {
            case "snapshot":
                var windows = new Dictionary<long, string?>();
                var tabs = new Dictionary<string, SnapshotState>();
                foreach (var window in data.Field("windows").Elements()) windows[Id(window, "id")] = "";
                foreach (var tab in data.Field("tabs").Elements())
                {
                    var key = Tab(Id(tab, "id"));
                    var owner = Id(tab, "windowId");
                    windows.TryAdd(owner, "");
                    if (tab.Flag("active") == true) windows[owner] = key;
                    else if (tab.Flag("active") == null && windows[owner] == "") windows[owner] = null;
                    tabs[key] = Observation.Fields(TabFields(tab, Window(owner)));
                }
                var browserFields = BrowserFields();
                browserFields["focused_window"] = Focus("focusedWindowId");
                var prefix = o.Profile + "/";
                o.Reconcile("browser", new() { [browser] = Observation.Fields(browserFields) }, prefix, false, writeCoverage: false);
                o.Reconcile("window", windows.ToDictionary(p => Window(p.Key), p =>
                {
                    var fields = WindowFields(p.Key);
                    fields["active_tab"] = p.Value;
                    return Observation.Fields(fields);
                }), prefix, false, writeCoverage: false);
                o.Reconcile("tab", tabs, prefix, false, writeCoverage: true);
                o.FinishSnapshot();
                break;
            case "window_created":
                var created = Id(data, "id");
                SetWindow(created, null, false);
                if (data.Flag("focused") == true) SetFocus(Window(created));
                break;
            case "window_removed":
                var removed = Window(Id(data, "windowId"));
                foreach (var (key, tab) in o.Round.GetStates("tab", k => k.StartsWith(browser + "/t/", StringComparison.Ordinal)))
                    if (Equals(tab.Values.GetValueOrDefault("window"), removed)) o.Gone("tab", key);
                o.Gone("window", removed);
                if (Read("browser", browser, "focused_window") == removed) SetFocus(null);
                break;
            case "window_focus_changed": SetFocus(Focus("windowId")); break;
            case "collector_tab":
                var collector = Tab(Id(data, "tabId"));
                var marker = "collector_tab:" + collector;
                if (o.Round.GetProgress(marker) != null) break;
                o.Round.SetProgress(marker, "1");
                o.Round.WriteEvent("collector_tab", o.Time, new Dictionary<string, object?> { ["tab"] = collector });
                break;
            case "tab_created": Created(data); break;
            case "tab_removed" or "tab_detached": Depart(Tab(Id(data, "tabId")), o.Kind == "tab_removed"); break;
            case "tab_attached" or "tab_activated":
                var id = Tab(Id(data, "tabId"));
                var activated = o.Kind == "tab_activated";
                var target = Id(data, activated ? "windowId" : "newWindowId");
                SetWindow(target, id, activated);
                Patch("tab", id, new() { ["window"] = Window(target) });
                break;
            case "tab_updated":
                var change = data.Field("change");
                var update = new Dictionary<string, object?>();
                foreach (var field in new[] { "title", "url" }) if (change.Has(field)) update[field] = change.Text(field);
                Patch("tab", Tab(Id(data, "tabId")), update);
                break;
            case "tab_replaced":
                var old = Tab(Id(data, "removedTabId"));
                var replacement = Tab(Id(data, "addedTabId"));
                var previous = o.Round.GetState("tab", old);
                var previousWindow = Read("tab", old, "window");
                var wasActive = previousWindow != null && Read("window", previousWindow, "active_tab") == old;
                o.Gone("tab", old);
                if (wasActive) Patch("window", previousWindow!, new() { ["active_tab"] = replacement });
                if (data.Field("tab").ValueKind == JsonValueKind.Object) Created(data.Field("tab"));
                else if (previous != null) Patch("tab", replacement, new() { ["window"] = previousWindow });
                break;
            default: throw new InvalidDataException("invalid tab event");
        }
    }

    private static long Id(JsonElement value, string name) => value.Integer(name) is >= 0 and var id ? id :
        throw new InvalidDataException($"missing browser {name}");
}
