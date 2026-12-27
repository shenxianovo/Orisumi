using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

internal static class FixtureTool
{
    internal static async Task<int> Run(string[] args)
    {
        var directory = AppContext.BaseDirectory;
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        var remote = Path.Combine(directory, "remote");
        switch (name, args)
        {
            case ("publish-fixture", ["build", "Host/Platforms/Android/Orisumi.App.Android.csproj", "-c", "Release", "-t:SignAndroidPackage", ..]):
                var apk = Directory.CreateDirectory("Host/Platforms/Android/bin/Release/net11.0-android/android-arm64");
                var display = args.Single(arg => arg.StartsWith("-p:ApplicationDisplayVersion=")).Split('=')[1];
                File.WriteAllText(Path.Combine(apk.FullName, "dev.orisumi-Signed.apk"), display);
                return 0;
            case ("publish-fixture", ["publish", var project, "-c", "Release", "-r", var rid, "-p:PublishAot=true",
                var numeric, var build, "-p:IncludeSourceRevisionInInformationalVersion=false", "-p:TreatWarningsAsErrors=true", "-warnaserror", "-tl:off", "--artifacts-path", var artifacts, "-o", var target]):
                if (Path.GetFileName(project) != "Orisumi.Cli.csproj") return 18;
                File.WriteAllLines(Path.Combine(directory, "published-" + Guid.NewGuid()), [target, artifacts]);
                if (File.Exists(Path.Combine(directory, "fail-publish"))) return 17;
                if (File.Exists(Path.Combine(directory, "edit-release")))
                    File.WriteAllText("edited-while-building.txt", "changed");
                if (File.Exists(Path.Combine(directory, "edit-during-publish")))
                    File.AppendAllText(Path.Combine(Path.GetDirectoryName(project)!, "edited-during-publish.txt"), "saved while building\n");
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, rid == "win-x64" ? "e_sqlite3.dll" : "libe_sqlite3.dylib"), "sqlite");
                const string executable = "orisumi";
                File.Copy(Environment.ProcessPath!, Path.Combine(target, executable + (rid == "win-x64" ? ".exe" : "")));
                foreach (var file in Directory.GetFiles(directory, "Orisumi.Tests.Dev.*"))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
                if (!numeric.StartsWith("-p:Version=") || !Version.TryParse(numeric["-p:Version=".Length..], out _)
                    || !build.StartsWith("-p:OrisumiIdentity=")) return 1;
                File.WriteAllText(Path.Combine(target, "version"), numeric["-p:Version=".Length..]);
                var identity = build["-p:OrisumiIdentity=".Length..];
                File.WriteAllText(Path.Combine(target, "describe.json"), JsonSerializer.Serialize(new
                {
                    name = "host", identity,
                }));
                return 0;
            case ("npm", ["ci"]) when File.Exists("manifest.json"):
                return 0;
            case ("node", [_, "--outDir", var output]) when File.Exists("manifest.json"):
                Directory.CreateDirectory(output);
                foreach (var script in new[] { "worker", "bridge-checks", "x-page", "x-bridge", "bilibili-page", "bilibili-bridge", "bilibili-player", "bilibili-facts" })
                    File.WriteAllText(Path.Combine(output, script + ".js"), script + "\n");
                return 0;
            case ("gh", ["api", "repos/{owner}/{repo}/releases?per_page=100", "--paginate", "--slurp"]):
                var history = Directory.EnumerateDirectories(remote, "v*").Select(folder => new
                {
                    tag_name = Path.GetFileName(folder), draft = false, prerelease = false,
                    assets = Directory.EnumerateFiles(folder).Select(file => new { name = Path.GetFileName(file), state = State(file) }),
                });
                Console.WriteLine(JsonSerializer.Serialize(new[] { history }));
                return 0;
            case ("gh", ["release", "view", var tag, "--json", "assets"]):
                Event("assets " + tag);
                var path = Path.Combine(remote, tag);
                if (!Directory.Exists(path)) return 1;
                var assets = Directory.EnumerateFiles(path).Where(file => Path.GetFileName(file) != "notes").Select(file =>
                {
                    using var stream = File.OpenRead(file);
                    return new { name = Path.GetFileName(file), state = State(file), digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream)) };
                });
                Console.WriteLine(JsonSerializer.Serialize(new { assets }));
                return 0;
            case ("gh", ["release", "create", var tag, "--target", var commit, "--title", var title, "--notes", var notes])
                when tag == title && commit == File.ReadAllText(Path.Combine(remote, "head")):
                Event("create " + tag);
                if (Directory.Exists(Path.Combine(remote, tag))) return 1;
                var push = await Process.RunAndCaptureTextAsync("git", ["push", "origin", $"{commit}:refs/tags/{tag}"], default);
                if (push.ExitStatus.ExitCode != 0) return push.ExitStatus.ExitCode;
                var release = Directory.CreateDirectory(Path.Combine(remote, tag)).FullName;
                File.WriteAllText(Path.Combine(release, "notes"), notes);
                return File.Exists(Path.Combine(remote, "race-create")) ? 1 : 0;
            case ("gh", ["release", "upload", var tag, var file, .. var options]) when options is [] or ["--clobber"]:
                var filename = Path.GetFileName(file);
                var clobber = options.Length != 0;
                Event($"upload {tag} {filename}" + (clobber ? " --clobber" : ""));
                var failure = Path.Combine(remote, "fail-upload");
                if (File.Exists(failure) && File.ReadAllText(failure) == filename)
                {
                    File.Delete(failure);
                    return 17;
                }
                var destination = Path.Combine(remote, tag, filename);
                if (!clobber && File.Exists(destination)) return 1;
                File.Copy(file, destination, overwrite: clobber);
                return 0;
            case (_, ["describe"]):
                Console.Write(File.ReadAllText(Path.Combine(directory, "describe.json")));
                return 0;
            default:
                Console.Error.WriteLine($"Unexpected fixture invocation: {name} {string.Join(' ', args)}");
                return 2;
        }

        void Event(string line) => File.AppendAllText(Path.Combine(remote, "events"), line + "\n");
        static string State(string file) => new FileInfo(file).Length == 0 ? "starter" : "uploaded";
    }
}
