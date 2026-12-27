using Orisumi.Capture.Segments;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Query;

public static class SaidQuery
{
    // A missing anchor is distinct from a successful read with no messages.
    public static IEnumerable<SaidEntry>? Read(Store store, QueryRange range, string[] sources, string? session,
        bool replies, bool agents, string? around, int context)
    {
        var anchor = around == null ? null : FactRef.Parse(around);
        var devices = FactDevice.Read(store).ToArray();
        var byStream = FactDevice.ByStream(devices);
        var lines = Lines(devices, range, sources, session, replies, agents, anchor);
        // ChatGPT context follows the branch even if the server's creation times are out of order.
        if (anchor?.Source != "chatgpt")
            lines = lines.OrderBy(line => line.Message.At).ThenBy(line => line.Device, StringComparer.Ordinal)
                .ThenBy(line => line.Message.Ref.ToString(), StringComparer.Ordinal);
        IEnumerable<SaidMessages.Line> selected = lines;
        if (around != null)
        {
            var rows = anchor == null ? [] : lines.ToArray();
            var index = Array.FindIndex(rows, line => line.Message.Anchor);
            if (index < 0) return null;
            selected = rows[Math.Max(0, index - context)..(int)Math.Min(rows.Length, (long)index + context + 1)];
        }
        return selected.Where(line => line.Visible || line.Message.Anchor)
            .Select(line => new SaidEntry(line.Message.At, line.Device, line.DeviceName, line.Message.Ref.Source,
                line.Root, line.Info.Title, line.Info.Cwd, line.Message.Reply ? "assistant" : "user", line.Via,
                line.Message.Text, line.Message.Ref.ToString(),
                line.Device == null ? Observer.Resolve(line.Message.Stamp, byStream) : []));
    }

    private static IEnumerable<SaidMessages.Line> Lines(IReadOnlyList<FactDevice> devices, QueryRange range,
        string[] sources, string? session, bool replies, bool agents, FactRef? anchor)
    {
        foreach (var (device, source, streams) in AgentQuery.Groups(devices))
        {
            if (sources.Length > 0 && !sources.Contains(source)) continue;
            string? anchorSession = null;
            if (anchor != null)
            {
                if (source != anchor.Source || streams.FirstOrDefault(s => s.Id == anchor.Stream)?.SegmentFor(anchor.Seq) is not { } path) continue;
                using var db = SegmentRows.Open(path);
                using var cmd = db.CreateCommand();
                var sql = source switch
                {
                    "claude" => "SELECT session FROM event WHERE seq=$p0",
                    "codex" => "SELECT thread FROM item WHERE seq=$p0",
                    "chatgpt" => "SELECT substr(key,1,instr(key,'/')-1) FROM message WHERE seq=$p0",
                    _ => "SELECT coalesce(conversation,substr(key,1,instr(key,'/')-1)) FROM step WHERE seq=$p0"
                };
                anchorSession = cmd.Scalar(sql, anchor.Seq) as string;
                if (anchorSession == null) continue;
            }
            var metadata = new AgentMetadata();
            metadata.Read(source, [.. streams.Select(s => s.Paths)]);
            var filter = session == null ? null : metadata.Root(session);
            if (anchorSession != null)
            {
                var root = metadata.Root(anchorSession);
                if (filter != null && filter != root) continue;
                filter = root;
            }
            var family = filter == null ? null : metadata.Family(filter);
            foreach (var line in SaidMessages.Lines(device, source, streams, metadata, range, replies, agents, anchor, family))
                yield return line;
        }
    }
}
