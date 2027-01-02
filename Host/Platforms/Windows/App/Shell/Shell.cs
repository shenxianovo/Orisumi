using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orisumi.App;

/// The words the shells of every platform share (Host/Shell/text.json), in the person's language.
/// The macOS app reads the same file in Shell.swift.
internal sealed class Shell
{
    private readonly Words words;
    internal int Language { get; }
    internal string LanguageName => words.Languages[Language];

    private Shell(Words words, int language) => (this.words, Language) = (words, language);

    /// `directory` holds text.json: beside the program when installed.
    internal static Shell Open(string directory, IEnumerable<string> preferred)
    {
        using var file = File.OpenRead(Path.Combine(directory, "text.json"));
        var words = JsonSerializer.Deserialize(file, ShellJson.Default.Words) ?? throw new JsonException("Empty text.json.");
        return new(words, Pick(preferred, words.Languages));
    }

    /// The first of the person's languages that there is, otherwise English.
    internal static int Pick(IEnumerable<string> preferred, string[] languages)
    {
        foreach (var language in preferred)
        {
            var index = Array.FindIndex(languages, name => language.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                language.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase));
            if (index >= 0) return index;
        }
        return Array.IndexOf(languages, "en");
    }

    internal string Say(string key, string value = "") => Word(words.Ui, key).Replace("{}", value, StringComparison.Ordinal);
    internal string Source(string name) => Word(words.Source, name);
    internal string Channel(string scope) => Word(words.Channel, scope);
    internal string Code(string code) => Word(words.Code, code);

    /// A count in a sentence; only English says one differently.
    internal string Count(string key, int count) =>
        Say(count == 1 && words.Ui.ContainsKey(key + "_one") ? key + "_one" : key, count.ToString(CultureInfo.InvariantCulture));

    /// A collector's detail is a code with words, or its own text. That text is Chinese or a system's error number:
    /// readers of Chinese get the sentence it opens with, the rest is in the log.
    internal string? Detail(string? text)
    {
        if (text is null) return null;
        if (words.Code.ContainsKey(text)) return Code(text);
        return LanguageName == "zh" && text.Any(letter => letter is >= '\u4e00' and <= '\u9fff') ? text.Split('：')[0] : null;
    }

    internal string Sentence(Today today) => Count(today.Headline, today.HeadlineCount);

    /// "Orisumi", with the instance's name unless it is the everyday one.
    internal static string Title(string? instance) => instance switch
    {
        null or "" or "prod" => "Orisumi",
        "dev" => "Orisumi Dev",
        _ => $"Orisumi ({instance})",
    };

    internal static string Clock(long time) =>
        DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// "19.7" and "hours": the largest unit alone.
    internal (string Number, string Unit) Span(long milliseconds)
    {
        var minutes = milliseconds / 60_000.0;
        string Whole(double number) => Math.Round(number).ToString(CultureInfo.InvariantCulture);
        if (minutes >= 60) return ((minutes / 60).ToString("0.0", CultureInfo.InvariantCulture), Say("hours"));
        return minutes >= 1 || milliseconds == 0 ? (Whole(minutes), Say("minutes")) : (Whole(Math.Max(1, minutes * 60)), Say("seconds"));
    }

    internal string SpanText(long milliseconds) { var (number, unit) = Span(milliseconds); return $"{number} {unit}"; }

    /// What a source is doing, in a few words.
    internal string Doing(Source source) =>
        source.Broken is { } down ? $"{Channel(down.Scope)} · {Detail(down.Down) ?? Code("unavailable")}" : Code(source.State);

    internal string Channel(SourceChannel channel) => channel.Profile is null ? Channel(channel.Scope) : $"{Channel(channel.Scope)} · {channel.Profile}";

    // A code no one has worded yet, such as `some_new_code`, reads as "Some new code".
    private string Word(Dictionary<string, string[]> words, string key) =>
        words.TryGetValue(key, out var all) ? all[Language]
            : key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' ');

    internal sealed class Words
    {
        public string[] Languages { get; init; } = [];
        public Dictionary<string, string[]> Source { get; init; } = [];
        public Dictionary<string, string[]> Channel { get; init; } = [];
        public Dictionary<string, string[]> Code { get; init; } = [];
        public Dictionary<string, string[]> Ui { get; init; } = [];
    }
}

internal enum Health { Ok, Attention, Stopped, Unavailable }

/// What `orisumi capture today` reports. Every rule about breaks, gaps and problems is in the CLI.
/// Times are UTC milliseconds, spans are [start, end].
internal sealed class Today
{
    public string Instance { get; init; } = "";
    public string Store { get; init; } = "";
    /// The installed host build, for the tray to notice that an update replaced it; never shown.
    public string? BuildIdentity { get; init; }
    public string DisplayVersion { get; init; } = "";
    public long GeneratedAtUtcMs { get; init; }
    public Health Health { get; init; } = Health.Unavailable;
    public string Headline { get; init; } = "";
    public int HeadlineCount { get; init; }
    /// Whether capture is set up to run, so it can be stopped.
    public bool Loaded { get; init; }
    public Day Day { get; init; } = new(0, 1, []);
    public long RecordedMs { get; init; }
    public int Breaks { get; init; }
    public long BrokenMs { get; init; }
    public int ReadFailures { get; init; }
    public List<Issue> Issues { get; init; } = [];
    public List<Source> Collectors { get; init; } = [];
    public Extension? Extension { get; init; }

    /// The version alone: where a local build came from is in `capture status`.
    internal string Version => DisplayVersion.Split(" (")[0];

    internal Today With(Day day, long now, List<Source> collectors) => new()
    {
        Instance = Instance, Store = Store, BuildIdentity = BuildIdentity, DisplayVersion = DisplayVersion, GeneratedAtUtcMs = now, Health = Health,
        Headline = Headline, HeadlineCount = HeadlineCount, Loaded = Loaded, Day = day, Collectors = collectors, Extension = Extension,
    };

    internal static Today Parse(string json) =>
        JsonSerializer.Deserialize(json, ShellJson.Default.Today) ?? throw new JsonException("Empty day.");
}

/// `Hours` is midnight, every third hour and the next midnight; not evenly spaced when the clock changes.
internal sealed record Day(long Start, long End, long[] Hours);

/// Where Chrome has to load the extension from, and whether one loaded from elsewhere is trying to connect.
internal sealed record Extension(string Directory, bool Refused);

internal sealed class Source
{
    public string Name { get; init; } = "";
    public Health Health { get; init; } = Health.Unavailable;
    public string State { get; init; } = "";
    /// Whether it has ever run on this computer.
    public bool Seen { get; init; }
    /// The channel that is down, when that is the problem.
    public string? Channel { get; init; }
    public long? SinceUtcMs { get; init; }
    public long? StoppedUtcMs { get; init; }
    public long[][] Runs { get; init; } = [];
    public List<SourceChannel> Channels { get; init; } = [];
    public List<Issue> Issues { get; init; } = [];

    internal SourceChannel? Broken => Channels.Find(channel => channel.Scope == Channel && channel.Down is not null);
    /// Since when its channel is down, while the source itself runs.
    internal long? DownSince => Broken?.Off.LastOrDefault()?.Start;
}

internal sealed class SourceChannel
{
    public string Scope { get; init; } = "";
    /// Set when the source read more than one browser profile.
    public string? Profile { get; init; }
    public long[][] On { get; init; } = [];
    public List<Gap> Off { get; init; } = [];
    public long[] Reads { get; init; } = [];
    public int ReadCount { get; init; }
    public string? Down { get; init; }
}

internal sealed record Gap(long Start, long End, string Reason);
internal sealed record Issue(long AtUtcMs, string? Source, string? Scope, string Code, string? Detail, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Shell.Words)), JsonSerializable(typeof(Today)), JsonSerializable(typeof(Look))]
internal sealed partial class ShellJson : JsonSerializerContext;
