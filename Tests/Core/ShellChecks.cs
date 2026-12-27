using Orisumi.Cli.Capture;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class ShellChecks
{
    internal static int Run()
    {
        // The words and paints the Mac, Windows and Android shells share (Host/Shell) are complete.
        var root = Environment.CurrentDirectory;
        using var text = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Host/Shell/text.json")));
        using var look = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Host/Shell/look.json")));
        var problems = new List<string>();
        var words = new Dictionary<string, HashSet<string>>();
        var languages = text.RootElement.GetProperty("languages").GetArrayLength();
        foreach (var group in text.RootElement.EnumerateObject().Where(group => group.Name != "languages"))
        {
            words[group.Name] = [];
            foreach (var entry in group.Value.EnumerateObject())
            {
                var key = $"{group.Name}.{entry.Name}";
                if (!words[group.Name].Add(entry.Name)) problems.Add($"{key} is there twice");
                var all = entry.Value.EnumerateArray().Select(word => word.GetString()!).ToArray();
                if (all.Length != languages) problems.Add($"{key} has {all.Length} of {languages} languages");
                // Only the counter for "times" says nothing in English.
                if (all.Any(string.IsNullOrWhiteSpace) && key != "ui.times") problems.Add($"{key} is empty in a language");
                if (all.Select(word => word.Split("{}").Length).Distinct().Count() > 1) problems.Add($"{key} has {{}} in some languages only");
            }
        }

        // Every collector has a name and a paint.
        var paints = look.RootElement.GetProperty("sources").EnumerateArray().Select(source => source.GetProperty("name").GetString()!).ToHashSet();
        foreach (var collector in Directory.EnumerateDirectories(Path.Combine(root, "Collectors")).Where(path => Directory.EnumerateFiles(path, "*.csproj").Any()))
        {
            var name = Path.GetFileName(collector).ToLowerInvariant();
            if (!words["source"].Contains(name)) problems.Add($"source.{name} has no words");
            if (name != "android" && !paints.Contains(name)) problems.Add($"{name} has no paint");
        }
        // Both sides have the same paints, and every state and headline the CLI reports has words.
        if (!Keys("dark").SequenceEqual(Keys("light"))) problems.Add("dark and light name different paints");
        foreach (var code in CaptureStatus.ProblemCodes.Concat(CaptureToday.StateCodes).Concat(CaptureToday.Issues)) Known("code", code);
        foreach (var code in CaptureToday.HeadlineCodes) Known("ui", code);
        foreach (var channel in CaptureToday.ChannelOrder) Known("channel", channel);

        // A word a shell asks for by a wrong name would show as the name itself, and one nobody asks for is left over.
        var shells = Directory.EnumerateFiles(Path.Combine(root, "Host/Platforms"), "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".swift" or ".cs" or ".kt" && !Regex.IsMatch(path, @"[\\/](bin|obj|\.build|build|Tests|test)[\\/]"))
            .Select(File.ReadAllText).ToArray();
        foreach (Match call in shells.SelectMany(source => Regex.Matches(source, @"(?:\b(?:say|Say|Named|figure)|[Ss]hell\.[Cc]ount)\(([^()]*)\)")))
            foreach (Match match in Regex.Matches(call.Groups[1].Value, "\"([a-z_]+)\"")) Known("ui", match.Groups[1].Value);
        foreach (var key in words["ui"])
        {
            var stem = Regex.Replace(key, "_one$", "");
            if (!CaptureToday.HeadlineCodes.Contains(stem) && !shells.Any(source => source.Contains($"\"{stem}\"", StringComparison.Ordinal)))
                problems.Add($"ui.{key} is used nowhere");
        }

        // The phone has words of its own. Its problems are named where they are found, and its gaps by their evidence.
        var phone = Directory.EnumerateFiles(Path.Combine(root, "Host/Platforms/Android"), "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".cs" or ".kt" && !Regex.IsMatch(path, @"[\\/](bin|obj|build|test)[\\/]")).Select(File.ReadAllText).ToArray();
        foreach (Match match in phone.SelectMany(source => Regex.Matches(source, @"[Ss]hell\.(phone|code)\(""([a-z_]+)"""))) Known(match.Groups[1].Value, match.Groups[2].Value);
        var evidence = phone.Append(File.ReadAllText(Path.Combine(root, "Collectors/Android/AndroidCollector.cs"))).ToArray();
        foreach (var key in words["phone"].Where(key => key.StartsWith("gap_", StringComparison.Ordinal)
            ? !evidence.Any(source => source.Contains($"\"{key[4..]}\"", StringComparison.Ordinal)) && !evidence.Any(source => source.Contains($"'{key[4..]}'", StringComparison.Ordinal))
            : !phone.Any(source => source.Contains($"\"{key}\"", StringComparison.Ordinal))))
            problems.Add($"phone.{key} is used nowhere");
        // Before its first frame the phone shows the window's own paints.
        foreach (var (side, folder) in new[] { ("light", "values"), ("dark", "values-night") })
        {
            var styles = File.ReadAllText(Path.Combine(root, "Host/Platforms/Android/App/src/main/res", folder, "styles.xml"));
            foreach (var (name, paint) in new[] { ("ground", "near"), ("ink", "ink") })
                if (!styles.Contains($"<color name=\"{name}\">{look.RootElement.GetProperty(side).GetProperty(paint).GetString()}</color>", StringComparison.Ordinal))
                    problems.Add($"{folder}/styles.xml: {name} is not {side}.{paint}");
        }

        // The system picks the phone's language among those the app has resources in, and English is the one for everyone else.
        foreach (var language in text.RootElement.GetProperty("languages").EnumerateArray().Select(language => language.GetString()!))
        {
            var file = Path.Combine(root, "Host/Platforms/Android/App/src/main/res", language == "en" ? "values" : $"values-{language}", "language.xml");
            if (!File.Exists(file) || !File.ReadAllText(file).Contains($">{language}</string>", StringComparison.Ordinal)) problems.Add($"{language} is not in the phone's resources");
        }

        foreach (var problem in problems) Console.Error.WriteLine(problem);
        if (problems.Count > 0) return 1;
        Console.WriteLine($"PASS: {words.Values.Sum(group => group.Count)} texts in {languages} languages, {paints.Count} paints");
        return 0;

        void Known(string group, string key) { if (!words[group].Contains(key)) problems.Add($"{group}.{key} has no words"); }
        IEnumerable<string> Keys(string side) => look.RootElement.GetProperty(side).EnumerateObject().Select(paint => paint.Name).Order();
    }
}
