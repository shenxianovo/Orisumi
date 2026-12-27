using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal sealed record DaySession(string Source, string Id, string? Title, string? Cwd, string? Branch,
    long Start, long End, long Prompts, int Subagents, FactStamp First, FactRef Last)
{
    internal IReadOnlyList<Observer> ObservedBy { get; init; } = [];
}

internal static class AgentSessions
{
    private sealed record Event(long At, FactStamp Stamp)
    {
        internal FactRef Ref => Stamp.Ref;
        internal long Observed => Stamp.At;
    }

    private sealed class Session
    {
        internal Event? First, Last;
        internal List<FactStamp>? Observations;
        internal long Prompts;
        internal HashSet<string> Children { get; } = [];
        internal (long At, string? Branch)? ClaudeBranch;

        internal void Include(Event item)
        {
            if (First == null || item.At < First.At || item.At == First.At && Prefer(item, First, true)) First = item;
            if (Last == null || item.At > Last.At || item.At == Last.At && Prefer(item, Last, false)) Last = item;
        }

        private static bool Prefer(Event item, Event prior, bool first)
        {
            if (item.Ref.Stream == prior.Ref.Stream)
                return first ? item.Ref.Seq < prior.Ref.Seq : item.Ref.Seq > prior.Ref.Seq;
            return item.Observed < prior.Observed || item.Observed == prior.Observed &&
                string.CompareOrdinal(item.Ref.Stream, prior.Ref.Stream) < 0;
        }
    }

    // Even continuous event output reports sessions separately for each local date.
    internal static IEnumerable<DaySession> Read(string source, IReadOnlyList<FactStream> streams,
        QueryRange range, AgentMetadata metadata, IEnumerable<SaidMessages.Line> messages, bool overview = false)
    {
        var sessions = new Dictionary<(DateOnly Date, string Root), Session>();
        Session Include(string root, Event item)
        {
            var key = (range.DateAt(item.At), root);
            if (!sessions.TryGetValue(key, out var session)) sessions.Add(key, session = new());
            session.Include(item);
            return session;
        }

        foreach (var line in messages)
        {
            var m = line.Message;
            if (!m.Reply) Include(line.Root, new(m.At, m.Stamp)).Prompts++;
        }

        // Session activity includes non-message events and child sessions, even when there are no prompts.
        foreach (var (at, item, stamp) in AgentQuery.Activity(source, streams, metadata, range))
        {
            var session = Include(item.Root, new(at, stamp!));
            if (SourceTables.IsShared(source)) (session.Observations ??= []).Add(stamp!);
            if (overview) continue;
            if (item.Root != item.Session) session.Children.Add(item.Session);
            else if (source == "claude" && item.Branch != null && !(session.ClaudeBranch?.At > at))
                session.ClaudeBranch = (at, item.Branch);
        }

        foreach (var ((_, root), session) in sessions)
        {
            var info = metadata.Get(root);
            var branch = source == "claude" ? session.ClaudeBranch?.Branch : info.Branch;
            var first = session.First!;
            var last = session.Last!;
            yield return new(source, root, info.Title, info.Cwd, branch, first.At, last.At, session.Prompts,
                session.Children.Count, session.Observations == null ? first.Stamp :
                    first.Stamp.WithObservations(session.Observations), last.Ref);
        }
    }
}
