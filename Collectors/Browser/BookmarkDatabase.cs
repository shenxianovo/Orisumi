using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class BookmarkDatabase
{
    internal static void Capture(Observation o)
    {
        var prefix = $"{o.Browser}/{o.Profile}/";
        string Key(JsonElement item) => item.Text("id") is { Length: > 0 } id ? prefix + id : throw new InvalidDataException("missing bookmark ID");
        SnapshotState Read(JsonElement node)
        {
            var parent = node.Text("parentId");
            var url = node.Text("url");
            var fields = new Dictionary<string, object?> { ["node_kind"] = parent == null ? "root" : url == null ? "folder" : "bookmark",
                ["parent"] = parent == null ? "" : prefix + parent, ["title"] = node.Text("title"), ["url"] = url ?? "" };
            if (node.Field("dateAdded") is { ValueKind: JsonValueKind.Number } added) fields["added_at"] = (long)added.GetDouble();
            if (node.Field("dateLastUsed") is { ValueKind: JsonValueKind.Number } used) fields["last_used_at"] = (long)used.GetDouble();
            return Observation.Fields(fields);
        }
        var data = o.Data;
        switch (o.Kind)
        {
            case "snapshot":
                var items = new Dictionary<string, SnapshotState>();
                foreach (var node in data.Elements()) items[Key(node)] = Read(node);
                o.Reconcile("bookmark", items, prefix, true);
                o.FinishSnapshot();
                break;
            case "created": o.Patch("bookmark", Key(data), Read(data.Field("node"))); break;
            case "changed":
                var change = data.Field("change");
                var fields = new Dictionary<string, object?>();
                foreach (var name in new[] { "url", "title" }) if (change.Has(name)) fields[name] = change.Text(name);
                o.Patch("bookmark", Key(data), Observation.Fields(fields));
                break;
            case "moved":
                var parent = data.Text("parentId") ?? throw new InvalidDataException("missing bookmark parent");
                o.Patch("bookmark", Key(data), Observation.Fields(new() { ["parent"] = prefix + parent }));
                break;
            case "removed":
                var children = o.Round.GetStates("bookmark", k => k.StartsWith(prefix, StringComparison.Ordinal))
                    .ToLookup(p => p.Value.Values.GetValueOrDefault("parent") as string, p => p.Key);
                var pending = new Stack<string>();
                pending.Push(Key(data));
                while (pending.TryPop(out var key))
                {
                    if (o.Round.GetState("bookmark", key) == null) continue;
                    o.Gone("bookmark", key);
                    foreach (var child in children[key]) pending.Push(child);
                }
                break;
            default: throw new InvalidDataException("invalid bookmark event");
        }
    }
}
