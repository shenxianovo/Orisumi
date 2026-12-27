using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;
using Orisumi.Dev;

internal static class OnCommandChecks
{
    internal static async Task Run()
    {
        Check(OnCommand.ParseRemote("windows-pc:E:/Code/Orisumi") == ("windows-pc", "E:/Code/Orisumi", null), "scp Windows");
        Check(OnCommand.ParseRemote("host:/code/repo") == ("host", "/code/repo", null), "scp Unix");
        Check(OnCommand.ParseRemote("ssh://windows-pc/E:/Code/Orisumi") == ("windows-pc", "E:/Code/Orisumi", null), "SSH Windows");
        Check(OnCommand.ParseRemote("ssh://user@host:2222/path/to/repo") == ("user@host", "/path/to/repo", "2222"), "SSH Unix");
        foreach (var url in new[] { "https://host/repo", "file:///repo", "/local/path", "E:/Code/Orisumi", @"E:\Code\Orisumi", "host:", "ssh://host:99999/repo", "-option:path" })
        {
            try { OnCommand.ParseRemote(url); throw new Exception($"accepted {url}"); }
            catch (InvalidDataException) { }
        }

        var previous = Environment.CurrentDirectory;
        var temp = Directory.CreateTempSubdirectory("orisumi-on-");
        try
        {
            var local = temp.CreateSubdirectory("local").FullName;
            var mirror = temp.CreateSubdirectory("bare mirror").FullName;
            Environment.CurrentDirectory = local;
            Directory.CreateDirectory("Tools/Dev");
            File.WriteAllText("Tools/Dev/Orisumi.Dev.csproj", "<Project />");
            File.WriteAllText("Orisumi.slnx", "<Solution />");
            File.WriteAllText("tracked", "original\n");
            File.WriteAllText(".gitignore", "*.ignored\n");
            File.WriteAllText("tracked.ignored", "keep\n");
            File.WriteAllText("other.ignored", "skip\n");
            await Git("init", "-q");
            await Git("config", "user.name", "On Checks");
            await Git("config", "user.email", "on@example.invalid");
            await Git("add", ".");
            await Git("add", "-f", "tracked.ignored");
            await Git("-c", "commit.gpgsign=false", "commit", "-qm", "fixture");
            await Git("init", "--bare", "-q", mirror);
            await Git("remote", "add", "mirror", "ssh://user@fixture.invalid:2200/E:/Work/O'Neil");

            var calls = 0;
            JsonElement request = default;
            var refs = new HashSet<string>();
            string? temporaryRef = null;
            bool InPlace() => request.GetProperty("temporaryRef").ValueKind == JsonValueKind.Null;
            string? Env(string key) => request.GetProperty("environment").GetProperty(key).GetString();
            bool CommandIs(params string[] expected) =>
                request.GetProperty("command").EnumerateArray().Select(item => item.GetString()).SequenceEqual(expected);
            var exit = 0;
            var verified = true;
            var pushTarget = mirror;
            var pushed = "";
            var pushes = 0;
            var waiting = false;
            using var output = new StringWriter();
            async Task<int> Run(params string[] arguments)
            {
                output.GetStringBuilder().Clear();
                return await OnCommand.Run(arguments, output, default, async (args, input, stream, token) =>
                {
                    calls++;
                    Check(args is ["-o", "BatchMode=yes", "-p", "2200", "user@fixture.invalid", "pwsh",
                        "-NoProfile", "-NonInteractive", "-EncodedCommand", _] && args[^1].Length < 8100, "ssh options and command length");
                    var entry = Encoding.Unicode.GetString(Convert.FromBase64String(args[^1]));
                    Check(entry.Contains("ConvertFrom-Json -AsHashtable -DateKind String") && entry.Contains("ReadToEnd()"), "JSON input");
                    request = JsonSerializer.Deserialize<JsonElement>(input);
                    Check(request.GetProperty("path").GetString() == "E:/Work/O'Neil", "literal remote path");
                    if (!waiting)
                    {
                        Check(request.GetProperty("commit").GetString() == pushed &&
                            request.GetProperty("temporaryRef").GetString() == temporaryRef, "script checks out the pushed commit and owns its ref");
                    }
                    if (waiting)
                    {
                        await stream.WriteAsync("日志\u001e".AsMemory(), token);
                        return exit;
                    }
                    if (verified)
                    {
                        await stream.WriteAsync("\u001e".AsMemory(), token);
                        if (exit != 0)
                        {
                            await stream.WriteAsync("progress".AsMemory(), token);
                            Check(output.ToString() == "progress", "stream during execution");
                        }
                    }
                    return exit;
                }, async (_, refspec, token) =>
                {
                    pushes++;
                    var parts = refspec.Split(':');
                    pushed = parts[0];
                    temporaryRef = parts[1] == "refs/heads/sync" ? null : parts[1];
                    if (temporaryRef is not null)
                        Check(Regex.IsMatch(temporaryRef, "^refs/orisumi-on/runs/[a-f0-9]{32}$") && refs.Add(temporaryRef),
                            "unique temporary ref " + temporaryRef);
                    await Repository.Query("git", local, token, ["push", "--force", pushTarget, refspec]);
                });
            }

            foreach (string[] invalid in new string[][] { [], ["--env"], ["--env", "=x", "mirror"], ["--env=bad-key=x", "mirror"],
                ["--env", "KEY", "mirror"], ["--env=KEY=x"], ["--detach", "mirror"], ["--wait"], ["--wait", "mirror"],
                ["--wait", "../bad", "mirror"], ["--wait", "a", "--wait", "b", "mirror"], ["--wait", "a", "mirror", "check"],
                ["--detach", "--wait", "a", "mirror"], ["--wait", "a", "--in-place", "mirror"] })
            {
                try { await Run(invalid); throw new Exception("invalid arguments accepted"); }
                catch (ArgumentException) { }
            }
            try { await Run("missing"); throw new Exception("missing remote accepted"); }
            catch (InvalidDataException e) when (e.Message.Contains("git remote add missing") && e.Message.Contains("remote.missing.receivepack")) { }
            Check(await Run("--help") == 0 && output.ToString().Contains("orisumi-dev on") && calls == 0, "local help");

            var head = await Git("rev-parse", "HEAD");
            var tree = await Git("rev-parse", "HEAD^{tree}");
            var index = File.ReadAllBytes(".git/index");
            Check(await Run("mirror") == 0 && calls == 1 && output.ToString().TrimEnd() == $"mirror {tree}: synced", "sync only");
            Check(await Remote("rev-parse", "refs/heads/sync") == head && index.SequenceEqual(File.ReadAllBytes(".git/index")), "clean HEAD and index");
            Check(InPlace() && request.GetProperty("tree").GetString() == tree && CommandIs(), "sync verifies the main checkout");
            Check(await Run("mirror", "check") == 0 && !InPlace() && pushed == head &&
                await Run("mirror", "check") == 0 && !InPlace() && pushed == head && refs.Count == 2, "independent refs for identical commits");

            File.WriteAllText("tracked", "staged\n");
            await Git("add", "tracked");
            File.WriteAllText("tracked", "worktree\n");
            File.WriteAllText("untracked", "new\n");
            index = File.ReadAllBytes(".git/index");
            exit = 23;
            Check(await Run("--env", "A_2=one='two'", "--env=B=", "--", "mirror", "check", "--help") == exit, "remote exit");
            Check(!InPlace() && await Remote("rev-parse", "sync") == head, "isolated checkout leaves sync alone");
            tree = await Remote("rev-parse", pushed + "^{tree}");
            Check(await Remote("rev-parse", pushed + "^") == head && await Git("rev-parse", "HEAD") == head &&
                index.SequenceEqual(File.ReadAllBytes(".git/index")), "temporary commit parent and unchanged local HEAD/index");
            Check(await Remote("show", pushed + ":tracked") == "worktree" && await Remote("show", pushed + ":untracked") == "new" &&
                await Remote("show", pushed + ":tracked.ignored") == "keep" && await Remote("ls-tree", pushed, "other.ignored") == "", "worktree snapshot");
            Check(request.GetProperty("tree").GetString() == tree && Env("A_2") == "one='two'" && Env("B") == "" &&
                CommandIs("check", "--help") &&
                output.ToString().TrimEnd() == $"progress{Environment.NewLine}mirror {tree}: check 退出码 23", "command, env and final line");
            foreach (var operation in new[] { "build", "publish" })
                Check(await Run("mirror", "release", operation, "--dev-store", "a’s b'$") == exit &&
                    CommandIs("release", operation, "--dev-store", "a’s b'$") && InPlace() && pushed == head,
                    $"{operation} uses HEAD in the main checkout for bin/release reuse");
            foreach (var operation in new[] { "plan", "verify" })
                Check(await Run("mirror", "release", operation) == exit && !InPlace() && await Remote("rev-parse", pushed + "^{tree}") == tree,
                    $"{operation} uses the working tree including untracked changes");
            const string envKey = "remote.mirror.orisumiEnv";
            await Git("config", "--add", envKey, "A_2=default");
            await Git("config", "--add", envKey, "B=O'Neil=two ");
            Check(await Run("mirror", "release", "build", "--local") == exit && !InPlace() && await Remote("rev-parse", pushed + "^{tree}") == tree &&
                Env("A_2") == "default" && Env("B") == "O'Neil=two ", "local releases sync working changes and inherit device environment");
            Check(await Run("--env", "A_2=override", "mirror", "check") == exit && Env("A_2") == "override" && Env("B") == "O'Neil=two ",
                "command-line values override only the named device setting");
            exit = 0;
            Check(await Run("--in-place", "mirror", "check") == 0 && InPlace() &&
                await Remote("rev-parse", "sync") == pushed, "in-place uses the protected main checkout");
            const string iso = "2026-12-27T03:04:05Z";
            string[] literals = ["check", "Windows compile", iso, "", "a’s b'$", "中\\文\"引号", "--", "@file"];
            Check(await Run(["--detach", "--env", "A_2=" + iso, "mirror", .. literals]) == 0 &&
                Env("A_2") == iso && CommandIs(literals) && !InPlace() && !output.ToString().Contains("退出码"),
                "detached JSON preserves literal arguments, including ISO timestamps");
            var script = request.GetProperty("script").GetString()!;
            var runner = request.GetProperty("runner").GetString()!;
            Check(script.Contains("Invoke-CimMethod") && script.Contains("Win32_Process") && script.Contains("slot-2") &&
                script.Contains(".handoff") && script.Contains("update-ref -d $temporaryRef $commit") &&
                runner.Contains("ConvertFrom-Json -AsHashtable -DateKind String") && runner.Contains("ReadAllText($params.owner)") &&
                runner.Contains("git rev-parse 'HEAD^{tree}'") && runner.Contains("Publish 'exit.code'"), "embedded slot and runner scripts");
            Check(await Run("--in-place", "--detach", "mirror", "check") == 0 && InPlace() &&
                request.GetProperty("runner").GetString() == runner, "detached main checkout");
            await Git("config", "--add", envKey, "bad-key=x");
            var beforeWait = pushes;
            waiting = true;
            exit = 37;
            Check(await Run("--wait", "abc123", "mirror") == 37 && output.ToString() == "日志\u001e" && pushes == beforeWait &&
                request.GetProperty("job").GetString() == "abc123" && request.GetProperty("script").GetString()!.Contains("CopyTo($stdout)"),
                "wait streams raw logs and exits without syncing or reading env");
            waiting = false;
            try { await Run("mirror", "check"); throw new Exception("invalid configured key accepted"); }
            catch (ArgumentException error) when (error.Message.Contains(envKey)) { }
            await Git("config", "--unset-all", envKey);
            verified = false;
            exit = 1;
            Check(await Run("mirror", "check") == 1 && output.ToString() == "", "no command summary before verification");

            var before = calls;
            await Git("remote", "set-url", "--add", "--push", "mirror", "ssh://user@fixture.invalid:2200/E:/Work/O'Neil");
            await Git("remote", "set-url", "--add", "--push", "mirror", "ssh://user@second.invalid/repo");
            try { await Run("mirror", "check"); throw new Exception("multiple push URLs accepted"); }
            catch (InvalidDataException e) when (e.Message.Contains("推送地址")) { }
            await Git("config", "--unset-all", "remote.mirror.pushurl");
            pushTarget = Path.Combine(temp.FullName, "missing");
            try { await Run("mirror", "check"); throw new Exception("push should fail"); }
            catch (IOException e) when (e.Message.Contains("git push")) { }
            Check(calls == before, "SSH after failed push");
            if (OperatingSystem.IsWindows()) await WindowsScripts();

            async Task WindowsScripts()
            {
                var main = temp.CreateSubdirectory("remote O'Neil").FullName;
                var tools = temp.CreateSubdirectory("fake tools").FullName;
                await Git("clone", "-q", "--no-local", local, main);
                await Git("remote", "add", "loopback", "fixture:" + main);
                File.WriteAllText(Path.Combine(tools, "orisumi-dev.ps1"), """
                    @{ command = $args; stamp = $env:STAMP } | ConvertTo-Json -Compress
                    exit 23
                    """);
                const string other = "refs/orisumi-on/runs/other";
                string? own = null;
                async Task<int> Execute(params string[] args)
                {
                    output.GetStringBuilder().Clear();
                    return await OnCommand.Run(args, output, default, (ssh, input, writer, token) =>
                        RunProcess.Run("pwsh", ssh[4..], writer, token, input: input), async (_, refspec, token) =>
                    {
                        var parts = refspec.Split(':');
                        own = parts[1];
                        await Git("push", "--force", main, refspec, $"{parts[0]}:{other}");
                    });
                }

                string[] command = ["--env", $"PATH={tools};{Environment.GetEnvironmentVariable("PATH")}", "--env", "STAMP=" + iso, "loopback", .. literals];
                foreach (var detached in new[] { false, true })
                {
                    var code = await Execute(detached ? ["--detach", .. command] : command);
                    Check(own is not null && await Git("-C", main, "for-each-ref", "--format=%(refname)", "refs/orisumi-on/runs") == other,
                        "remove only this run's ref, preserving a concurrent ref to the same commit");
                    if (detached)
                    {
                        var job = Regex.Match(output.ToString(), @"job ([0-9a-f]{32}) ");
                        Check(code == 0 && job.Success, "launch detached runner: " + output);
                        code = await Execute("--wait", job.Groups[1].Value, "loopback");
                    }
                    Check(code == 23, $"remote exit {code}: {output}");
                    var line = output.ToString().Split('\n').Single(line => line.StartsWith('{'));
                    var echoed = JsonSerializer.Deserialize<JsonElement>(line);
                    Check(echoed.GetProperty("stamp").GetString() == iso &&
                        echoed.GetProperty("command").EnumerateArray().Select(item => item.GetString()).SequenceEqual(literals),
                        "PowerShell preserved environment and argv through JSON");
                }
            }

            Console.WriteLine("Remote parsing, sync snapshots, SSH script, arguments and exit status passed.");

            async Task<string> Git(params string[] args) => (await Repository.Query("git", local, default, args)).TrimEnd();
            Task<string> Remote(params string[] args) => Git(["-C", mirror, .. args]);
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            DeleteFixture(temp);
        }
    }
}
