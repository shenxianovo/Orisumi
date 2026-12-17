using System.Text.Json;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Observation = Orisumi.Collectors.Browser.BrowserDatabase.Observation;

namespace Orisumi.Collectors.Browser;

internal static class BilibiliDatabase
{
    internal static Action<Observation> Prepare(string kind, JsonElement data) => kind switch
    {
        "schema" when data.Has("schema") => SiteSignals.Signal(data.Field("schema"), Schema),
        "diagnostic" => SiteSignals.Signal(data, Diagnostic),
        _ => throw new InvalidDataException("kind")
    };

    private static Action<Observation> Schema(JsonElement schema)
    {
        var variants = schema.Field("variants").Elements().Select(item =>
        {
            var path = item.Text("path");
            var value = item.Text("value");
            if (path == null || !DriftSchemas.Bilibili.Paths.Contains(path)) throw new InvalidDataException("path");
            if (!DriftProbe.IsName(value)) throw new InvalidDataException("value");
            return (path, value, shape: SiteSignals.Shape(item));
        }).ToArray();
        return o =>
        {
            foreach (var (path, value, shape) in variants)
                new DriftProbe(o.Round, value, observedAt: o.Time).Variant(path, value, shape);
        };
    }

    private static Action<Observation> Diagnostic(JsonElement data)
    {
        if (data.Text("evidence") != "schema_broken" || data.Text("reason") != "hook")
            throw new InvalidDataException("diagnostic");
        return o => new DriftProbe(o.Round, "hook", observedAt: o.Time).Broken("hook");
    }
}
