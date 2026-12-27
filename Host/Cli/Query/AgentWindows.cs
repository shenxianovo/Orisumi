using Orisumi.Capture.Segments;
using System.Text.Json.Nodes;
using Orisumi.Query;

namespace Orisumi.Cli;

// Terminals and assistant apps show the session's title in the window title. An equal title on the same device names the session.
internal sealed class AgentWindows
{
    private static readonly string[] Separators = [" — ", " | ", " - "];
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string? App, string Title), FoundSession?> found = [];

    private sealed record FoundSession(string Source, string Id);

    private static string[] Sources(string? app) => app switch
    {
        "com.apple.Terminal" or "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App" => ["claude", "codex", "antigravity"],
        "com.anthropic.claudefordesktop" => ["claude"],
        "com.openai.codex" or "OpenAI.Codex_2p2nqsd0c76g0!App" => ["codex", "chatgpt"],
        "com.google.antigravity" => ["antigravity"],
        _ => []
    };

    internal void Add(string source, AgentMetadata metadata) => sessions[source] = metadata.RootsByTitle();

    // A title can identify a local window only if that host cached the conversation.
    internal void AddChatGpt(IReadOnlyList<FactStream> streams)
    {
        var metadata = new AgentMetadata();
        metadata.Read("chatgpt", [.. streams.Select(s => s.Paths)], folders: false);
        Add("chatgpt", metadata);
    }

    internal JsonObject? Data(Attention attention) => Find(attention.App, attention.Title) is not { } session ? null
        : new() { ["source"] = session.Source, ["id"] = session.Id };

    private FoundSession? Find(AppInfo app, string? title)
    {
        var sources = Sources(app.Id);
        if (sources.Length == 0 || string.IsNullOrEmpty(title)) return null;
        if (found.TryGetValue((app.Id, title), out var known)) return known;
        FoundSession? result = null;
        string? named = null;
        foreach (var candidate in Candidates(title))
        {
            // A part of the title already matched, such as a session named after the first half of another's title.
            if (named?.Contains(candidate, StringComparison.Ordinal) == true) continue;
            var matches = sources.SelectMany(source => Named(source, candidate).Select(id => new FoundSession(source, id))).Distinct().ToArray();
            if (matches.Length == 0) continue;
            // Several sessions share the title, or the folder is also a session's title: the window does not say which one it was.
            if (named != null || matches.Length > 1)
            {
                result = null;
                break;
            }
            (named, result) = (candidate, matches[0]);
        }
        return found[(app.Id, title)] = result;
    }

    private IEnumerable<string> Named(string source, string candidate)
    {
        if (!sessions.TryGetValue(source, out var titles)) return [];
        // Antigravity cuts long titles off.
        if (source == "antigravity" && candidate.EndsWith("...", StringComparison.Ordinal))
            return titles.Where(t => t.Key.StartsWith(candidate[..^3], StringComparison.Ordinal)).SelectMany(t => t.Value);
        return titles.GetValueOrDefault(candidate) ?? [];
    }

    // The folder comes before the title or after it, the process or application last. Try the longest text first,
    // because a title can contain a separator itself.
    private static IEnumerable<string> Candidates(string title)
    {
        var starts = new List<int> { 0 };
        var ends = new List<int> { title.Length };
        foreach (var separator in Separators)
            for (var at = title.IndexOf(separator, StringComparison.Ordinal); at >= 0;
                 at = title.IndexOf(separator, at + 1, StringComparison.Ordinal))
            {
                starts.Add(at + separator.Length);
                ends.Add(at);
            }
        // One part may precede the title and two may follow it.
        return from start in starts.Order().Take(2)
               from end in ends.OrderDescending().Take(3)
               where start < end
               orderby end - start descending
               select title[start..end].Trim() into text
               where text.Length > 0
               select text;
    }
}
