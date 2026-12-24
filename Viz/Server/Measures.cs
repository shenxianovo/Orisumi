using System.Text.RegularExpressions;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Viz;

internal static class Measures
{
    private static string Id(string source, string root) => $"{source} {root}";
    private static string Folder(string? cwd) => cwd?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";

    private static object Message(SaidEntry row) => new
    {
        id = row.Ref, row.At, key = row.Source, talk = Id(row.Source, row.Session), row.Title,
        folder = Folder(row.Cwd), mine = row.Role == "user",
        text = Regex.Replace(row.Text, @"</?pasted_content[^>]*>\s*", "").Trim()
    };

    internal static object Messages(Store store, ViewRange view) =>
        SaidQuery.Read(store, view.Range, [], null, replies: false, agents: false, around: null, context: 0)!.Select(Message);

    internal static object Conversation(Store store, string reference, TimeZoneInfo zone) =>
        (SaidQuery.Read(store, new(zone, long.MinValue, long.MaxValue), [], null, replies: true, agents: false,
            around: reference, context: 2000) ?? throw new InvalidDataException($"在查询范围内找不到对应的消息：{reference}")).Select(Message);

    private readonly record struct Control(string Device, string Source, long? Code = null, long? Scan = null,
        bool? Extended = null, long? Button = null);

    internal static object Read(Store store, ViewRange view)
    {
        var range = view.Range;
        var minute = (view.Start(view.First.AddDays(1)) - range.From) / (double)ViewRange.Bins / 5;
        // Send each device and key code once. The rows stay in playback order across devices.
        var controls = new Dictionary<Control, int>();
        var presses = new List<double?[]>();
        foreach (var (at, press, stamp) in InputQuery.Read(store, range))
        {
            var source = stamp!.Ref.Source;
            var control = press switch
            {
                KeyPress k => new Control(k.Device, source, k.Code, k.ScanCode, k.Extended),
                MousePress m => new Control(m.Device, source, Button: m.Button),
                _ => throw new InvalidOperationException()
            };
            if (!controls.TryGetValue(control, out var index)) controls.Add(control, index = controls.Count);
            presses.Add(press is MousePress mouse ? [at, index, mouse.HeldMs, mouse.X, mouse.Y] : [at, index, press.HeldMs]);
        }

        var agents = AgentQuery.Read(store, range).ToArray();
        // Each device reported a session at its first activity per civil date. The last report supplies its title.
        var about = agents.SelectMany(agent => agent.Activity
            .GroupBy(e => (e.Value.Root, TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(e.At), view.Zone).Date))
            .Select(g => new { id = Id(agent.Source, g.Key.Root), agent.Device, at = g.Min(e => e.At), g.First().Value }))
            .OrderBy(s => s.at).ThenBy(s => s.Device, StringComparer.Ordinal)
            .GroupBy(s => s.id, (_, g) => g.Last())
            .ToDictionary(s => s.id, s => new { title = s.Value.Title ?? "", folder = Folder(s.Value.Cwd) });

        var calls = agents.SelectMany(agent => agent.Tools.Select(e => new
            {
                id = Id(agent.Source, e.Value.Root), e.At, agent.Device, reference = e.Stamp!.Ref.ToString()
            }))
            .OrderBy(e => e.At).ThenBy(e => e.Device, StringComparer.Ordinal).ThenBy(e => e.reference, StringComparer.Ordinal)
            .GroupBy(e => e.id).ToDictionary(g => g.Key, g => g.GroupBy(e => (int)((e.At - range.From) / minute))
                .Select(bucket => new[] { bucket.Key, bucket.Count() }));
        return new { controls = controls.Keys, presses, about, calls };
    }
}
