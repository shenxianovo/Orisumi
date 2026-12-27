using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class OnCommand
{
    internal const string Description = "同步工作树到 Git 远端，核对 tree 后可运行远端 orisumi-dev。";

    internal static async Task<int> Run(string[] arguments, TextWriter output, CancellationToken token,
        Func<string[], string, TextWriter, CancellationToken, Task<int>>? ssh = null,
        Func<string, string, CancellationToken, Task>? push = null)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inPlace = false;
        var detach = false;
        string? wait = null;
        var i = 0;
        while (i < arguments.Length && arguments[i].StartsWith('-'))
        {
            var option = arguments[i++];
            if (option == "--") break;
            if (option is "-h" or "--help")
            {
                output.WriteLine($"""
                    {Description}

                    用法：orisumi-dev on [--env KEY=VAL]... [--in-place] [--detach] [--] <device> [command...]
                          orisumi-dev on --wait <jobId> <device>

                    <device> 是当前仓库的 SSH remote 名。省略命令时只同步。
                    环境变量默认取自 git config remote.<device>.orisumiEnv，可重复传 --env 覆盖。
                    环境变量只对远端命令生效。设备名之后的参数原样传给 orisumi-dev。
                    远端命令默认使用两个独立工作树之一。只同步、正式构建和发布或 --in-place 使用主检出，有未提交改动时停止。
                    --detach 在后台运行并打印作业号。--wait 从头读取作业日志，返回命令退出码。

                    orisumi-dev on windows-pc
                    orisumi-dev on windows-pc check Instance
                    orisumi-dev on --env HTTPS_PROXY=http://127.0.0.1:7897 windows-pc release publish 6.3.0
                    """);
                return 0;
            }
            if (option == "--in-place") { inPlace = true; continue; }
            if (option == "--detach") { detach = true; continue; }
            if (option == "--wait")
            {
                if (wait is not null || i == arguments.Length || !Regex.IsMatch(arguments[i], @"\A[A-Za-z0-9_][A-Za-z0-9_-]*\z"))
                    throw new ArgumentException("--wait 需要一个有效的作业号。");
                wait = arguments[i++];
                continue;
            }
            var assignment = option switch
            {
                "--env" when i < arguments.Length => arguments[i++],
                "--env" => "",
                _ when option.StartsWith("--env=", StringComparison.Ordinal) => option[6..],
                _ => throw new ArgumentException($"未知选项 {option}。用法见 orisumi-dev on --help。"),
            };
            Assign(overrides, assignment, "--env");
        }
        if (i == arguments.Length || string.IsNullOrWhiteSpace(arguments[i]) || arguments[i].StartsWith('-'))
            throw new ArgumentException("请指定设备名。用法见 orisumi-dev on --help。");
        var device = arguments[i++];
        var command = arguments[i..];
        if (wait is not null && (command.Length != 0 || detach || inPlace))
            throw new ArgumentException("--wait 不能与远端命令、--detach 或 --in-place 一起使用。");
        if (detach && command.Length == 0) throw new ArgumentException("--detach 需要远端命令。");
        inPlace |= command.Length == 0;
        var checkout = Repository.Require();
        async Task<string> Git(params string[] args) => (await Repository.Query("git", checkout, token, args)).TrimEnd();

        string[] urls;
        try
        {
            urls = (await Git("remote", "get-url", "--push", "--all", device))
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (IOException error)
        {
            throw new InvalidDataException($"""
                无法读取 Git remote {device}，请先配置：
                git remote add {device} <host>:<远端仓库路径>
                git config remote.{device}.receivepack 'git receive-pack'
                """, error);
        }
        if (urls.Length != 1)
            throw new InvalidDataException($"Git remote {device} 必须恰好只有一个推送地址，当前有 {urls.Length} 个。");
        var (host, path, port) = ParseRemote(urls[0]);
        if (wait is not null) return await Execute(new { script = Script("wait"), path, job = wait }, output);

        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var key = $"remote.{device}.orisumiEnv";
        using var values = new StringWriter();
        var status = await RunProcess.Run("git", ["config", "--null", "--get-all", key], values, token, directory: checkout);
        token.ThrowIfCancellationRequested();
        if (status is not (0 or 1)) throw new IOException($"git config --get-all {key} 退出码 {status}。");
        if (status == 0)
            foreach (var assignment in values.ToString().Split('\0')[..^1])
                Assign(environment, assignment, key);
        foreach (var (name, value) in overrides) environment[name] = value;

        var head = await Git("rev-parse", "HEAD");
        // Official builds and publishing use the pushed commit, and stay in place so bin/release stays reusable across retries.
        var release = command is ["release", "build" or "publish", ..] && !command.Contains("--local");
        inPlace = inPlace || release;
        var tree = release ? await Git("rev-parse", head + "^{tree}") : await Repository.WorkTree(checkout, token);
        var clean = release || (await Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).Length == 0;
        if (clean && await Git("rev-parse", head + "^{tree}") != tree)
            throw new InvalidDataException("本地工作树与 HEAD 的 tree 不一致，已停止同步。");
        var commit = clean ? head : await Git("commit-tree", tree, "-p", head, "-m", "orisumi-dev on sync");
        var temporaryRef = inPlace ? null : $"refs/orisumi-on/runs/{Guid.NewGuid():N}";
        var refspec = $"{commit}:{temporaryRef ?? "refs/heads/sync"}";
        if (push is null) await Git("push", "--force", device, refspec);
        else await push(device, refspec, token);

        using var stream = new RemoteOutput(output);
        var code = await Execute(new
        {
            script = Script("on"), runner = detach ? Script("runner") : null,
            path, commit, tree, temporaryRef, environment, command,
        }, stream);
        if (!stream.Verified)
        {
            if (code == 0) throw new InvalidDataException("未收到远端 tree 核验结果。");
            return code;
        }
        if (stream.NeedsNewline) output.WriteLine();
        if (detach) return code;
        if (command.Length > 0) output.WriteLine($"{device} {tree}: {command[0]} 退出码 {code}");
        else if (code == 0) output.WriteLine($"{device} {tree}: synced");
        return code;

        Task<int> Execute(object request, TextWriter writer)
        {
            // Keep arguments and environment out of the remote login shell and its command-line length limit.
            var entry = Convert.ToBase64String(Encoding.Unicode.GetBytes(Script("entry")));
            var input = JsonSerializer.Serialize(request);
            string[] options = port is null ? [] : ["-p", port];
            string[] sshArgs = ["-o", "BatchMode=yes", .. options, host, "pwsh", "-NoProfile", "-NonInteractive",
                "-EncodedCommand", entry];
            return ssh is null ? RunProcess.Run("ssh", sshArgs, writer, token, input: input) : ssh(sshArgs, input, writer, token);
        }
    }

    private static string Script(string name)
    {
        using var reader = new StreamReader(typeof(OnCommand).Assembly.GetManifestResourceStream($"Remote.{name}.ps1")!);
        return reader.ReadToEnd();
    }

    private static void Assign(Dictionary<string, string> environment, string assignment, string option)
    {
        var separator = assignment.IndexOf('=');
        if (separator < 1 || !assignment[..separator].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"{option} 需要 KEY=VAL，KEY 只能包含字母、数字和下划线。");
        environment[assignment[..separator]] = assignment[(separator + 1)..];
    }

    internal static (string Host, string Path, string? Port) ParseRemote(string url)
    {
        var ssh = url.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase);
        if (!ssh && Regex.IsMatch(url, @"^[A-Za-z]:[/\\]"))
            throw new InvalidDataException("Git remote 需要 SSH 地址（host:path 或 ssh://[user@]host[:port]/path）。");
        var match = Regex.Match(url, ssh
            ? @"\Assh://(?<host>[^\s/:]+)(?::(?<port>[0-9]+))?(?<path>/.+)\z"
            : @"\A(?<host>[^\s/:\\]+):(?<path>(?!//).+)\z", RegexOptions.IgnoreCase);
        var host = match.Groups["host"].Value;
        var path = match.Groups["path"].Value;
        var port = match.Groups["port"].Success ? match.Groups["port"].Value : null;
        if (!match.Success || host.StartsWith('-') || port is not null && (!ushort.TryParse(port, out var number) || number == 0))
            throw new InvalidDataException("Git remote 需要 SSH 地址（host:path 或 ssh://[user@]host[:port]/path）。");
        if (ssh)
        {
            path = Uri.UnescapeDataString(path);
            if (Regex.IsMatch(path, "^/[A-Za-z]:/")) path = path[1..];
        }
        return (host, path, port);
    }

    // The record separator distinguishes a failing remote command from a failed checkout in the same SSH session.
    private sealed class RemoteOutput(TextWriter output) : TextWriter
    {
        public override Encoding Encoding => output.Encoding;
        internal bool Verified { get; private set; }
        internal bool NeedsNewline { get; private set; }

        public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            var marker = Verified ? -1 : buffer.Span.IndexOf((char)30);
            if (marker >= 0)
            {
                output.Write(buffer.Span[..marker]);
                buffer = buffer[(marker + 1)..];
                Verified = true;
            }
            if (!buffer.IsEmpty) NeedsNewline = buffer.Span[^1] != '\n';
            return output.WriteAsync(buffer, cancellationToken);
        }
    }
}
