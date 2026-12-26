namespace Orisumi.Capture.Schemas;

// Input declarations describe what a parser understands today. They never enter a StreamSchema.
public sealed record Variant(string Path, string Value, string Reason, string[] Read, string[]? Ignored = null)
{
    public bool IsIgnored { get; private init; }
    public string ObjectPath { get; init; } = Path == "type" ? Value : $"{Path}={Value}";

    public static Variant Ignore(string path, string value, string reason) =>
        new(path, value, reason, []) { IsIgnored = true };
}

public sealed record KnownObject(string Path, string[] Read, string[]? Ignored = null);
public sealed record CapturedKind(string Table, string? Column = null);

public abstract record DriftPolicy
{
    public sealed record BreakingOnly(string Reason) : DriftPolicy;
    public sealed record NotApplicable(string Reason) : DriftPolicy;
    public sealed record Declared(Variant[] Variants, KnownObject[] Objects, CapturedKind[] Kinds) : DriftPolicy
    {
        public IEnumerable<string> Paths => Variants.Select(v => v.Path).Distinct();
        private readonly Dictionary<(string, string), Variant> exact = Variants.Where(v => !v.Value.EndsWith('*'))
            .ToDictionary(v => (v.Path, v.Value));
        private readonly Variant[] prefixes = Variants.Where(v => v.Value.EndsWith('*')).OrderByDescending(v => v.Value.Length).ToArray();
        private readonly Dictionary<string, HashSet<string>> fields = Objects.Concat(
            Variants.Where(v => !v.IsIgnored && (v.Read.Length > 0 || v.Ignored is { Length: > 0 }))
                .Select(v => new KnownObject(v.ObjectPath, v.Read, v.Ignored)))
            .DistinctBy(o => o.Path).ToDictionary(o => o.Path, o => o.Read.Concat(o.Ignored ?? []).ToHashSet(StringComparer.Ordinal));

        public Variant? Match(string path, string value)
        {
            if (exact.TryGetValue((path, value), out var match)) return match;
            foreach (var v in prefixes)
                if (v.Path == path && value.AsSpan().StartsWith(v.Value.AsSpan()[..^1], StringComparison.Ordinal)) return v;
            return null;
        }

        internal bool ChecksFields(string path) => fields.ContainsKey(path);
        internal bool KnowsObject(string path) => fields.ContainsKey(path) || Variants.Any(v => v.ObjectPath == path);
        internal bool Knows(string path, string field) => fields.TryGetValue(path, out var keys) && keys.Contains(field);
    }
}

public static partial class DriftSchemas
{
    public static DriftPolicy? For(string source) => source switch
    {
        "android" => Android,
        "claude" => Claude,
        "codex" => Codex,
        "chatgpt" => ChatGpt,
        "antigravity" => Antigravity,
        "x" => X,
        "xiaomi" => Xiaomi,
        "bilibili" => Bilibili,
        "valorant" or "vrchat" => new DriftPolicy.BreakingOnly("The collector parses selected log lines without an exhaustive event vocabulary."),
        "macos" or "windows" => new DriftPolicy.BreakingOnly("Native probes report failures of required platform contracts."),
        "browser" => new DriftPolicy.NotApplicable("The extension and receiver own the browser delivery protocol."),
        "sync" => new DriftPolicy.NotApplicable("Sync records its own transfers."),
        "statements" => new DriftPolicy.NotApplicable("Statements are written directly by the user or agent."),
        _ => null
    };
}
