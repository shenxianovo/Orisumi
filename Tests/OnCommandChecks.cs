#!/usr/bin/env dotnet
#:project ../Tools/Dev/Orisumi.Dev.csproj
#:include Fixtures/TemporaryGit.cs
#:property AssemblyName=OnCommandChecks
#:property PublishAot=false

using System.Text;
using Orisumi.Dev;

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
    var script = "";
    var exit = 0;
    var verified = true;
    var pushTarget = mirror;
    using var output = new StringWriter();
    async Task<int> Run(params string[] arguments)
    {
        output.GetStringBuilder().Clear();
        return await OnCommand.Run(arguments, output, default, async (args, stream, token) =>
        {
            calls++;
            Check(args is ["-o", "BatchMode=yes", "-p", "2200", "user@fixture.invalid", "pwsh",
                "-NoProfile", "-NonInteractive", "-EncodedCommand", _], "ssh options");
            script = Encoding.Unicode.GetString(Convert.FromBase64String(args[^1]));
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
        }, async (_, commit, token) =>
        {
            await Repository.Query("git", local, token, ["push", "--force", pushTarget, $"{commit}:refs/heads/sync"]);
        });
    }

    foreach (string[] invalid in new string[][] { [], ["--env"], ["--env", "=x", "mirror"], ["--env=bad-key=x", "mirror"],
        ["--env", "KEY", "mirror"], ["--env=KEY=x"] })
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
    Check(script.Contains("Set-Location -LiteralPath 'E:/Work/O''Neil' -ErrorAction Stop") &&
        script.Contains("orisumi-on.lock") &&
        script.Contains("远端工作区有未提交改动，已拒绝覆盖") && script.Contains("git --no-optional-locks status --porcelain=v1 --untracked-files=all") &&
        script.Contains($"git checkout --no-overwrite-ignore --detach {head}") && !script.Contains("git checkout -f") && !script.Contains("git clean") &&
        script.Contains("git rev-parse 'HEAD^{tree}'") && script.Contains(tree) && !script.Contains("& orisumi-dev"), "remote verification");

    File.WriteAllText("tracked", "staged\n");
    await Git("add", "tracked");
    File.WriteAllText("tracked", "worktree\n");
    File.WriteAllText("untracked", "new\n");
    index = File.ReadAllBytes(".git/index");
    exit = 23;
    Check(await Run("--env", "A_2=one='two'", "--env=B=", "--", "mirror", "check", "--help") == exit && calls == 2, "remote exit");
    tree = await Remote("rev-parse", "sync^{tree}");
    Check(await Remote("rev-parse", "sync^") == head && await Git("rev-parse", "HEAD") == head &&
        index.SequenceEqual(File.ReadAllBytes(".git/index")), "temporary commit parent and unchanged local HEAD/index");
    Check(await Remote("show", "sync:tracked") == "worktree" && await Remote("show", "sync:untracked") == "new" &&
        await Remote("show", "sync:tracked.ignored") == "keep" && await Remote("ls-tree", "sync", "other.ignored") == "", "worktree snapshot");
    Check(script.Contains(tree) && script.Contains("$env:A_2 = 'one=''two'''") && script.Contains("$env:B = ''") &&
        script.Contains("@('check', '--help')") && script.Contains("& orisumi-dev @commandArgs") &&
        output.ToString().TrimEnd() == $"progress{Environment.NewLine}mirror {tree}: check 退出码 23", "command, env and final line");
    Check(await Run("mirror", "release", "--dev-store", "a’s b'$", "-c", "--json", "--", "") == exit &&
        script.Contains("@('release', '--dev-store', 'a’’s b''$', '-c', '--json', '--', '')"), "remote options and empty argument");
    Check(await Remote("rev-parse", "sync") == head, "a release sends the commit, without unfinished work");
    Check(await Run("mirror", "release", "--verify") == exit && await Remote("rev-parse", "sync^{tree}") == tree,
        "pre-release verification uses the working tree including untracked changes");
    const string envKey = "remote.mirror.orisumiEnv";
    await Git("config", "--add", envKey, "A_2=default");
    await Git("config", "--add", envKey, "B=O'Neil=two ");
    Check(await Run("mirror", "release", "--local") == exit && await Remote("rev-parse", "sync^{tree}") == tree &&
        script.Contains("$env:A_2 = 'default'") && script.Contains("$env:B = 'O''Neil=two '"),
        "local releases sync working changes and inherit all device environment entries");
    Check(await Run("--env", "A_2=override", "mirror", "check") == exit &&
        script.Contains("$env:A_2 = 'override'") && !script.Contains("'default'") && script.Contains("$env:B = 'O''Neil=two '"),
        "command-line values override only the named device setting");
    await Git("config", "--add", envKey, "bad-key=x");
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
    Console.WriteLine("Remote parsing, sync snapshots, SSH script, arguments and exit status passed.");

    async Task<string> Git(params string[] args) => (await Repository.Query("git", local, default, args)).TrimEnd();
    Task<string> Remote(params string[] args) => Git(["-C", mirror, .. args]);
}
finally
{
    Environment.CurrentDirectory = previous;
    TemporaryGit.Delete(temp);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
