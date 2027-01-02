namespace Orisumi.App;

/// What a new installation still needs, in the order the window asks for it. It goes by the state alone, so a step that
/// was done in some other way is passed over. Guide.swift is the same for macOS, with a permission in between.
/// `Fresh` is a computer on which nothing was ever recorded.
internal sealed record Guide(int Number, int Count, Guide.Step? Next, bool Elsewhere, bool Fresh)
{
    internal enum Step { Start, Browser }

    /// Written once everything was set up or put off. From then on the window shows the day, whatever goes missing later.
    internal static string Done(Today today) => Path.Combine(today.Store, "state", "guide.done");

    /// `chrome` is whether it is installed.
    internal static Guide Of(Today today, bool chrome)
    {
        var all = new List<(Step Step, bool Done)> { (Step.Start, today.Loaded) };
        if (today.Extension is not null && chrome && today.Collectors.Find(source => source.Name == "browser") is { } browser) all.Add((Step.Browser, browser.Seen));
        var at = all.FindIndex(step => !step.Done);
        return new(at < 0 ? all.Count : at + 1, all.Count, at < 0 ? null : all[at].Step, today.Extension is { Refused: true },
            !today.Loaded && !today.Collectors.Exists(source => source is { Name: "windows", Seen: true }));
    }

    /// The sources as what is connected and what isn't: a whole box, a hatched one, or a dashed one before the start.
    /// There is no day to show yet. Sync records nothing of its own and is off until it is set up.
    internal Today Board(Today today)
    {
        const long now = 1000;
        return today.With(new(0, now, []), now, today.Collectors.FindAll(source => source.Name != "sync").ConvertAll(source =>
            Next == Step.Start ? Row(source, Health.Stopped, "not_loaded")
            : source is { Name: "browser", Seen: false } ? Row(source, Health.Attention, "unconnected")
            // Started, but without anything to record from yet, such as a program that isn't installed.
            : source is { Seen: false, Health: Health.Ok } ? Row(source, Health.Stopped, source.State)
            : Row(source, source.Health == Health.Attention ? Health.Attention : Health.Ok, source.State)));

        static Source Row(Source source, Health health, string state) => new()
        {
            Name = source.Name, Health = health, State = state, Seen = source.Seen,
            SinceUtcMs = health == Health.Ok ? 0 : null, StoppedUtcMs = health == Health.Ok ? null : 0, Runs = health == Health.Ok ? [[0, now]] : [],
        };
    }
}
