using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Query;

internal sealed class TitleRules(List<TitleRules.Rule> rules)
{
    internal sealed record Rule(string Field, string? AppId, Regex Pattern, string Replacement, int Index);

    internal static TitleRules Read(Store store) =>
        Rules.Body(store, "rule/titles") is { } json ? Parse(json) : new([]);

    internal static TitleRules Parse(string json)
    {
        var index = 0;
        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            Rules.CheckProperties(document.RootElement, "rules");
            if (!document.RootElement.TryGetProperty("rules", out var entries) || entries.ValueKind != JsonValueKind.Array)
                throw new JsonException("rules 必须是数组。");
            var rules = new List<Rule>();
            foreach (var entry in entries.EnumerateArray())
            {
                Rules.CheckProperties(entry, "field", "app_id", "pattern", "replacement", "why");
                if (entry.TryGetProperty("why", out var why) && why.ValueKind != JsonValueKind.String)
                    throw new JsonException("why 必须是字符串。");
                var field = Required(entry, "field");
                if (field is not ("window_title" or "tab_title"))
                    throw new JsonException($"未知的 field：{field}");
                string? appId = null;
                if (entry.TryGetProperty("app_id", out var identifier))
                {
                    if (field != "window_title" || identifier.ValueKind != JsonValueKind.String)
                        throw new JsonException("app_id 只能用于 window_title，且必须是字符串。");
                    appId = identifier.GetString();
                }
                var pattern = new Regex(Required(entry, "pattern"), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                rules.Add(new(field, appId, pattern, Required(entry, "replacement"), index++));
            }
            return new(rules);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"rule/titles 规则索引 {index}：{error.Message}", error);
        }

        static string Required(JsonElement rule, string key) =>
            rule.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw new JsonException($"{key} 必须是字符串。");
    }

    internal string? Apply(string field, string? title, string? appId = null)
    {
        if (title is null) return null;
        foreach (var rule in rules)
        {
            if (rule.Field != field || rule.AppId is not null && rule.AppId != appId) continue;
            try { title = rule.Pattern.Replace(title, rule.Replacement); }
            catch (RegexMatchTimeoutException error)
            {
                throw new InvalidDataException($"rule/titles 规则索引 {rule.Index}：标题匹配超时。", error);
            }
        }
        return title;
    }
}
