using System.Text.Json.Nodes;
using Orisumi.Capture.Segments;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static class AgentEvents
{
    internal static void Read(string source, IReadOnlyList<FactStream> streams, EventSink events)
    {
        var sessions = events.Emits(source) && events.Wants("session");
        var messages = events.Emits(source) && events.Wants("message");
        var tools = events.Emits(source) && events.Wants("tool");
        if (!sessions && !messages && !tools && !events.NeedsIdleFacts && !events.NeedsAttention) return;
        var range = events.Range;
        var metadata = new AgentMetadata();
        metadata.Read(source, [.. streams.Select(s => s.Paths)], folders: sessions || messages);
        if (tools)
            foreach (var tool in AgentTools.Read(source, streams, metadata, range)) EmitTool(events, tool);
        if (events.NeedsAttention) events.Agents.Add(source, metadata);
        if (events.NeedsIdleFacts)
            events.Accompanying.AddRange(AgentTurns.Read(source, streams, range, metadata).Select(AccompanyingFact.Agent));
        if (!sessions && !messages) return;

        var lines = SaidMessages.Lines(SourceTables.IsShared(source) ? null : events.Facts, source, streams, metadata, range, replies: messages, agents: false);
        if (messages)
        {
            if (sessions) lines = lines.ToArray();
            foreach (var line in lines)
            {
                var m = line.Message;
                events.Add(source, "message", m.At, m.Text, m.Stamp, new()
                {
                    ["role"] = m.Reply ? "assistant" : "user", ["session"] = line.Root, ["title"] = line.Info.Title,
                    ["cwd"] = line.Info.Cwd, ["via"] = line.Via
                }, fullText: m.Text);
            }
        }
        if (sessions)
            foreach (var session in AgentSessions.Read(source, streams, range, metadata, lines))
                events.Add(source, "session", session.Start, session.Title ?? session.Cwd, session.First, new()
                {
                    ["id"] = session.Id, ["title"] = session.Title, ["cwd"] = session.Cwd, ["git_branch"] = session.Branch,
                    ["prompts"] = session.Prompts, ["subagents"] = session.Subagents, ["last_ref"] = session.Last.ToString()
                }, session.End);
    }

    private static void EmitTool(EventSink events, Event<AgentTool> entry)
    {
        var (session, _, tool, input, end, exitCode, server, index) = entry.Value;
        var data = new JsonObject { ["tool"] = tool, ["session"] = session };
        if (server != null) data["server"] = server;
        if (index != null) data["index"] = index;
        if (input.Length > 0) data[tool == "CommandExecution" ? "command" : "arguments"] = EventText.Summary(input);
        if (exitCode != null) data["exit_code"] = exitCode;
        events.Add(entry.Stamp!.Ref.Source, "tool", entry.At, input.Length == 0 ? tool : $"{tool} {input}", entry.Stamp, data, end, input);
    }
}
