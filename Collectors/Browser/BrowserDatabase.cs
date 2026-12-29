using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Capture.Hosting;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Core;

namespace Orisumi.Collectors.Browser;

internal sealed class BrowserDatabase : IDisposable
{
    internal const int Protocol = 2;
    internal static readonly Collector Collector = new("browser", typeof(BrowserDatabase).Assembly);
    private readonly SegmentStreamWriter writer;
    private readonly SegmentStreamWriter xWriter;
    private readonly XDatabase.Context xContext;
    private readonly SegmentStreamWriter bilibiliWriter;
    private readonly string browser;
    private readonly string profile;
    private readonly string queue;
    private readonly string browserSession;
    private string DeliveryKey => $"delivery:{profile}:{queue}";
    private long? timeoutStarted;

    internal sealed record Config(string Browser, string ProfileId, string BrowserSession, string ExtensionIdentity);
    internal sealed record DeliveryProgress(long Sequence, HashSet<long> Rejected);
    internal sealed record SnapshotProgress(string BrowserSession, long Run, long At);

    internal BrowserDatabase(string store, Hello hello, long now)
    {
        if (hello.ProfileId == Guid.Empty || hello.QueueId == Guid.Empty || hello.BrowserSession == Guid.Empty ||
            string.IsNullOrWhiteSpace(hello.ExtensionIdentity) || hello.Browser is not ("chrome" or "edge"))
            throw new InvalidDataException("invalid browser connection identity");
        browser = hello.Browser;
        profile = hello.ProfileId.ToString();
        queue = hello.QueueId.ToString();
        browserSession = hello.BrowserSession.ToString();
        var config = new Config(browser, profile, browserSession, hello.ExtensionIdentity);
        var configJson = JsonSerializer.Serialize(config, BrowserJson.Default.Config);
        SegmentStreamWriter Open(StreamSchema schema) => new(store, schema, Collector.Identity, lockIdentity: profile, configJson: configJson);
        writer = Open(BrowserSchema.Schema);
        try
        {
            writer.Run(round =>
            {
                HistoryDatabase.Initialize(round, profile, now);
                if (hello.ExtensionIdentity != Collector.Identity)
                    round.WriteCoverage("browser", "connection", now, now, "extension_identity_mismatch",
                        $"extension={hello.ExtensionIdentity}, receiver={Collector.Identity}");
                return 0;
            }, confirm: false);
            xWriter = Open(XSchema.Schema);
            xContext = new(new Store(store), xWriter.StreamId);
            try { bilibiliWriter = Open(BilibiliSchema.Schema); }
            catch (Exception error) { xWriter.Stop(error); throw; }
        }
        catch (Exception error) { writer.Stop(error); throw; }
    }

    internal sealed record Hello(Guid ProfileId, Guid QueueId, Guid BrowserSession, string ExtensionIdentity, string Browser);
    internal sealed record Delivery(long Sequence, long ObservedAtUtcMs, Guid BrowserSession,
        string Scope, string Kind, JsonElement Data);
    internal sealed record Reply(bool Ok = true, long? Sequence = null, HistoryDatabase.Range? History = null, string? Error = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Rejected = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Protocol = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReceiverIdentity = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Reload = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Articles = null);

    private DeliveryProgress Progress(SegmentRound r) => r.GetProgress(DeliveryKey) is string json
        ? JsonSerializer.Deserialize(json, BrowserJson.Default.DeliveryProgress)! : new(0, []);

    private void Confirm(SegmentRound r, long sequence, DeliveryProgress previous) =>
        r.SetProgress(DeliveryKey, JsonSerializer.Serialize(previous with { Sequence = sequence }, BrowserJson.Default.DeliveryProgress));

    internal Reply Receive(JsonElement payload, long now, out bool polledTabs)
    {
        polledTabs = false;
        // The queue is ordered. Each destination commits its own subsequence with its facts.
        var scope = payload.Text("scope");
        var target = scope switch { "x" => xWriter, "bilibili" => bilibiliWriter, _ => writer };
        var validScope = target != writer || scope is "tabs" or "bookmarks" or "downloads" or "history";
        try
        {
            var entry = payload.Deserialize(BrowserJson.Default.Delivery) ?? throw new InvalidDataException("missing browser delivery");
            if (entry.Sequence <= 0 || entry.ObservedAtUtcMs <= 0 || entry.BrowserSession == Guid.Empty ||
                !validScope || entry.Scope != scope || string.IsNullOrEmpty(entry.Kind))
                throw new InvalidDataException("invalid browser delivery");
            var captureSite = scope switch
            {
                "x" or "bilibili" when entry.Kind == "sync" => CaptureSync(entry, now),
                "x" => XDatabase.Prepare(entry.Kind, entry.Data, xContext),
                "bilibili" => BilibiliDatabase.Prepare(entry.Kind, entry.Data),
                _ => null
            };
            var snapshot = entry is { Scope: "tabs", Kind: "snapshot" } && entry.BrowserSession.ToString() == browserSession;
            var clearsTimeout = false;
            var reply = target.Run(round =>
            {
                var progress = Progress(round);
                if (progress.Rejected.Contains(entry.Sequence))
                {
                    round.SuppressConfirm();
                    return new Reply(Sequence: entry.Sequence, Rejected: true);
                }
                if (entry.Sequence > progress.Sequence)
                {
                    var resumed = snapshot && timeoutStarted.HasValue && entry.ObservedAtUtcMs >= timeoutStarted.Value;
                    if (resumed)
                    {
                        CloseTimeout(round, entry.ObservedAtUtcMs, recovered: true);
                        clearsTimeout = true;
                    }
                    var change = new Observation(round, browser, profile, entry, resumed);
                    if (captureSite != null) captureSite(change);
                    else if (entry.Kind == "read_failed")
                        round.WriteCoverage(entry.Scope, "read", change.Time, change.Time, "read_failed",
                            entry.Data.ValueKind == JsonValueKind.String ? entry.Data.GetString() : throw new InvalidDataException("invalid browser read failure"));
                    else switch (entry.Scope)
                    {
                        case "tabs": TabDatabase.Capture(change); break;
                        case "bookmarks": BookmarkDatabase.Capture(change); break;
                        case "downloads": DownloadDatabase.Capture(change); break;
                        case "history": HistoryDatabase.Capture(change); break;
                    }
                    Confirm(round, entry.Sequence, progress);
                }
                else if (snapshot && timeoutStarted.HasValue)
                {
                    // An acknowledged snapshot predates the outage and cannot restore current state.
                    snapshot = false;
                }
                if (snapshot && timeoutStarted.HasValue && !clearsTimeout)
                {
                    // A backlogged snapshot sampled before timeoutStarted cannot prove recovery.
                    snapshot = false;
                }
                return new Reply(Sequence: entry.Sequence, History: entry is { Scope: "history", Kind: "range" }
                    ? HistoryDatabase.Next(round, profile, now) : null);
            }, observedThrough: now, confirm: entry.Kind != "read_failed", failureScope: entry.Scope);
            polledTabs = snapshot && !reply.Rejected;
            if (clearsTimeout) timeoutStarted = null;
            return reply;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException or OverflowException)
        {
            if (payload.Field("sequence") is not { ValueKind: JsonValueKind.Number } number ||
                !number.TryGetInt64(out var sequence) || sequence <= 0) throw;
            var rejectedScope = validScope ? scope! : "browser";
            var observedAt = payload.Field("observedAtUtcMs");
            var at = observedAt.ValueKind == JsonValueKind.Number && observedAt.TryGetInt64(out var stamp) && stamp > 0 ? stamp : now;
            return target.Run(round =>
            {
                var progress = Progress(round);
                if (sequence <= progress.Sequence) return new Reply(Sequence: sequence, Rejected: progress.Rejected.Contains(sequence));
                // Do not archive rejected page messages.
                if (target != writer) SiteSignals.Rejected(round, rejectedScope, profile, browserSession, payload, at, error);
                else
                {
                    round.WriteEvent("rejected_delivery", at, new Dictionary<string, object?> { ["profile_id"] = profile, ["queue_id"] = queue,
                        ["sequence"] = sequence, ["scope"] = rejectedScope, ["payload_json"] = payload.GetRawText(), ["error"] = error.Message });
                    round.WriteCoverage(rejectedScope, "delivery", at, at, "delivery_rejected", error.Message);
                }
                progress.Rejected.Add(sequence);
                Confirm(round, sequence, progress);
                return new Reply(Sequence: sequence, Rejected: true);
            }, confirm: false);
        }
    }

    private Action<Observation> CaptureSync(Delivery entry, long now)
    {
        var sync = SiteData.Sync(entry.Data, entry.Scope);
        // Commit the browser copy first. A retry after either commit is safe in both streams.
        writer.Run(round =>
        {
            sync(new Observation(round, browser, profile, entry, resumed: false), browserCopy: true);
            return 0;
        }, observedThrough: now);
        return o => sync(o, browserCopy: false);
    }

    internal Reply PollHistory(long now) =>
        writer.Run(r => new Reply(History: HistoryDatabase.Next(r, profile, now)), confirm: false);

    internal Reply PollArticles(string account) => new(Articles: xContext.MissingArticles(account));

    internal void SnapshotTimeout(long started)
    {
        writer.Run(r => r.WriteChannel(started, "tabs", available: 0, mode: "snapshot", reason: "snapshot_timeout"), confirm: false);
        timeoutStarted = started;
    }

    private long CloseTimeout(SegmentRound round, long at, bool recovered)
    {
        var start = timeoutStarted!.Value;
        if (recovered) round.WriteChannel(at, "tabs", available: 1);
        return round.WriteCoverage("tabs", "snapshot", start, Math.Max(start, at), "snapshot_timeout");
    }

    internal void Stop(long now, Exception? error)
    {
        try
        {
            if (timeoutStarted.HasValue) writer.Run(r => CloseTimeout(r, now, false), confirm: false);
            timeoutStarted = null;
        }
        finally { StopWriters(error); }
    }

    private void StopWriters(Exception? error)
    {
        try { bilibiliWriter.Stop(error); }
        finally
        {
            try { xWriter.Stop(error); }
            finally { writer.Stop(error); }
        }
    }

    public void Dispose() => StopWriters(null);

    internal sealed class Observation(SegmentRound round, string browser, string profile, Delivery entry, bool resumed)
    {
        internal SegmentRound Round => round;
        internal string Browser => browser;
        internal string Profile => profile;
        internal string Session { get; } = entry.BrowserSession.ToString();
        internal long Time => entry.ObservedAtUtcMs;
        internal string Kind => entry.Kind;
        internal JsonElement Data => entry.Data;
        private bool snapshotDiffers;
        private long? obs;

        internal void Gone(string kind, string key)
        {
            if (round.GetState(kind, key) == null) return;
            var seq = round.WriteState(kind, key, "gone", Time, Kind, obsSeq: obs);
            obs ??= seq;
        }

        internal void Patch(string kind, string key, SnapshotState item, long? requestedAt = null, long? observedAt = null)
        {
            var old = round.GetState(kind, key);
            var diff = Difference(old, item);
            if (old != null && !Changed(diff)) return;
            var values = requestedAt.HasValue
                ? new Dictionary<string, object?>(diff.Values) { [FieldObservation.RequestedAtColumn] = requestedAt }
                : diff.Values;
            var seq = round.WriteState(kind, key, "set", observedAt ?? Time, Kind, values, diff.Unknown, diff.Cleared, obsSeq: obs);
            obs ??= seq;
        }

        internal void Reconcile(string kind, Dictionary<string, SnapshotState> items, string prefix, bool reuse, bool writeCoverage = true)
        {
            bool Scope(string key) => key.StartsWith(prefix, StringComparison.Ordinal);
            var old = round.GetStates(kind, Scope);
            snapshotDiffers |= old.Count != items.Count || items.Any(p =>
                !old.TryGetValue(p.Key, out var state) || Changed(Difference(state, p.Value), kind == "bookmark" ? "last_used_at" : null));
            obs = round.ReconcileSnapshot(kind, entry.Scope, Time, items, keyInScope: Scope, reuseAcrossRuns: reuse,
                obsSeq: obs, writeCoverage: writeCoverage);
        }

        internal void FinishSnapshot()
        {
            var key = $"snapshot:{profile}:{entry.Scope}";
            if (snapshotDiffers && !resumed && round.GetProgress(key) is string json)
            {
                var previous = JsonSerializer.Deserialize(json, BrowserJson.Default.SnapshotProgress)!;
                if (entry.Scope != "tabs" || previous.BrowserSession == Session)
                    round.WriteCoverage(entry.Scope, "snapshot", Math.Min(previous.At, Time), Time, "reconciliation_changed");
            }
            round.SetProgress(key, JsonSerializer.Serialize(new SnapshotProgress(Session, round.RunId, Time), BrowserJson.Default.SnapshotProgress));
        }

        internal static SnapshotState Fields(Dictionary<string, object?> fields, string[]? cleared = null) =>
            new(fields, fields.Where(p => p.Value == null).Select(p => p.Key).ToArray(), cleared);

        private static SnapshotState Difference(SegmentState? old, SnapshotState item) => new(
            item.Values.Where(p => p.Value != null && !Equals(old?.Values.GetValueOrDefault(p.Key), p.Value)).ToDictionary(),
            item.Unknown?.Where(f => old?.Unknown.Contains(f) != true).ToArray(),
            item.Cleared?.Where(f => old == null || !old.Values.TryGetValue(f, out var v) || v != null).ToArray());

        private static bool Changed(SnapshotState diff, string? ignore = null) =>
            diff.Values.Keys.Any(k => k != ignore) || diff.Unknown?.Any(k => k != ignore) == true ||
            diff.Cleared?.Any(k => k != ignore) == true;
    }
}

internal static class ChromeValue
{
    internal static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    internal static bool Has(this JsonElement value, string name) => value.Field(name).ValueKind != JsonValueKind.Undefined;
    internal static string? Text(this JsonElement value, string name) => value.Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    internal static int? Integer(this JsonElement value, string name) => value.Field(name) is { ValueKind: JsonValueKind.Number } field ? field.GetInt32() : null;
    internal static long RequiredInteger(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } field
            ? field.GetInt64() : throw new InvalidDataException($"missing browser {name}");

    internal static JsonElement.ArrayEnumerator Elements(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw new InvalidDataException("expected browser array");

    internal static bool? Flag(this JsonElement value, string name) => value.Field(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
