using Orisumi.Core;

namespace Orisumi.Query;

public static class EventQuery
{
    public static IEnumerable<EventEntry> Read(Store store, QueryRange range, string[] sources, string[] kinds, string? match) =>
        SourceReaders.Events(store, range, sources, kinds, match)
            .OrderBy(e => e.At).ThenBy(e => e.Device, StringComparer.Ordinal)
            .ThenBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.Ref, StringComparer.Ordinal);
}
