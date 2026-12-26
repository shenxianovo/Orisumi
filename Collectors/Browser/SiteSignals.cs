using System.Text;
using System.Text.Json;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class SiteSignals
{
    // Only parsing failures of optional attachments can be downgraded.
    // Write failures still roll the whole observation back.
    internal static Action<Observation> Signal(JsonElement data, Func<JsonElement, Action<Observation>> parse, string? optionalAt = null)
    {
        try
        {
            if (Encoding.UTF8.GetByteCount(data.GetRawText()) > 64 * 1024) throw new InvalidDataException("schema");
            return parse(data);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or JsonException)
        {
            if (optionalAt == null)
            {
                if (error is InvalidDataException) throw;
                throw new InvalidDataException("schema", error);
            }
            return o => new DriftProbe(o.Round, optionalAt, observedAt: o.Time).Broken("schema_payload");
        }
    }

    internal static JsonElement Shape(JsonElement data) =>
        data.Field("shape") is { ValueKind: JsonValueKind.Object } shape ? shape : throw new InvalidDataException("shape");

    internal static void Rejected(SegmentRound round, string scope, string profile, string session, JsonElement payload, long at, Exception error)
    {
        if (payload.Field("browserSession") is { ValueKind: JsonValueKind.String } id &&
            id.TryGetGuid(out var original) && original != Guid.Empty) session = original.ToString();
        var kind = payload.Text("kind");
        Coverage(round, scope, profile, session, at, "delivery_rejected", DriftProbe.IsName(kind) ? kind! : "unknown",
            error is InvalidDataException && DriftProbe.IsName(error.Message) ? error.Message : "envelope", "");
    }

    // Run problems are evidence over time: record each once per browser session, not once per collector identity.
    internal static void Coverage(SegmentRound round, string scope, string profile, string session, long at, string evidence,
        string operation, string? field, string extra)
    {
        var key = $"diagnostic:{profile}:{session}:{evidence}:{operation}";
        if (round.GetProgress(key) != null) return;
        round.SetProgress(key, "1");
        var detail = operation + (field == null ? "" : $" field={field}") + extra;
        round.WriteCoverage(scope, evidence == "delivery_rejected" ? "delivery" : "web", at, at, evidence, detail);
    }
}
