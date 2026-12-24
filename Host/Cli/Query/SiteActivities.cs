using Orisumi.Query;

namespace Orisumi.Cli;

internal static class SiteActivities
{
    internal static IEnumerable<Event<XQuery.Activity>> X(FactDevice[] devices, QueryRange range, Func<string, bool>? wants = null)
    {
        var inputs = devices.Where(d => d.Sources.ContainsKey("x")).ToArray();
        return inputs.Length == 0 ? [] : XQuery.Read(new("x", inputs, range, wants));
    }

    internal static IEnumerable<Event<BilibiliQuery.Activity>> Bilibili(FactDevice[] devices, QueryRange range, Func<string, bool>? wants = null)
    {
        var inputs = devices.Where(d => d.Sources.ContainsKey("bilibili")).ToArray();
        if (inputs.Length == 0 || range.From >= range.To) return [];
        // A later progress report on the same local day supersedes the earlier one even beyond --to.
        var end = range.To == long.MaxValue ? range.To : DayRange.At(range with { To = long.MaxValue }, range.To - 1).To;
        var facts = new SiteFacts("bilibili", inputs, range with { To = end }, wants);
        var activities = BilibiliQuery.Read(facts).ToLookup(e => e.Value.Watch != null);
        var watches = activities[true].GroupBy(e => (e.Value.Watch!.Key, range.DateAt(e.At)))
            .Select(group => group.MaxBy(e => e.At)!);
        return watches.Concat(activities[false]).Where(e => range.Contains(e.At));
    }
}
