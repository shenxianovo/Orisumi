using System.Text;
using System.Text.RegularExpressions;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class OnCommand
{
    internal const string Description = "同步工作树到 Git 远端，核对 tree 后可运行远端 orisumi-dev。";

    internal static async Task<int> Run(string[] arguments, TextWriter output, CancellationToken token,
        Func<string[], TextWriter, CancellationToken, Task<int>>? ssh = null,
        Func<string, string, CancellationToken, Task>? push = null)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < arguments.Length && arguments[i].StartsWith('-'))
        {
            var option = arguments[i++];
            if (option == "--") break;
            if (option is "-h" or "--help")
            {
                output.WriteLine($"""
                    {Description}

                    用法：orisumi-dev on [--env KEY=VAL]... [--] <device> [command...]

                    <device> 是当前仓库的 SSH remote 名。省略命令时只同步。
                    环境变量默认取自 git config remote.<device>.orisumiEnv，可重复传 --env 覆盖。
                    环境变量只对远端命令生效。设备名之后的参数原样传给 orisumi-dev。
                    远端工作区有未提交改动时停止同步。

                    orisumi-dev on windows-pc
                    orisumi-dev on windows-pc check Instance
                    orisumi-dev on --env HTTPS_PROXY=http://127.0.0.1:7897 windows-pc release 6.3.0
                    """);
                return 0;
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
        // Only publishing uses the pushed commit. Planning and verification include working edits.
        var release = command is ["release", ..] && !command.Contains("--plan") && !command.Contains("--verify") && !command.Contains("--local");
        var tree = release ? await Git("rev-parse", head + "^{tree}") : await Repository.WorkTree(checkout, token);
        var clean = release || (await Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).Length == 0;
        if (clean && await Git("rev-parse", head + "^{tree}") != tree)
            throw new InvalidDataException("本地工作树与 HEAD 的 tree 不一致，已停止同步。");
        var commit = clean ? head : await Git("commit-tree", tree, "-p", head, "-m", "orisumi-dev on sync");
        if (push is null) await Git("push", "--force", device, $"{commit}:refs/heads/sync");
        else await push(device, commit, token);

        var script = Script(path, commit, tree, environment, command);
        string[] options = port is null ? [] : ["-p", port];
        string[] sshArgs = ["-o", "BatchMode=yes", .. options, host, "pwsh", "-NoProfile", "-NonInteractive",
            "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))];
        using var stream = new RemoteOutput(output);
        var code = ssh is null ? await RunProcess.Run("ssh", sshArgs, stream, token)
            : await ssh(sshArgs, stream, token);
        if (!stream.Verified)
        {
            if (code == 0) throw new InvalidDataException("未收到远端 tree 核验结果。");
            return code;
        }
        if (stream.NeedsNewline) output.WriteLine();
        if (command.Length > 0) output.WriteLine($"{device} {tree}: {command[0]} 退出码 {code}");
        else if (code == 0) output.WriteLine($"{device} {tree}: synced");
        return code;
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

    private static string Script(string path, string commit, string tree, Dictionary<string, string> environment, string[] command)
    {
        var script = new StringBuilder($$"""
            [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new()
            $ErrorActionPreference = 'Stop'
            Set-Location -LiteralPath {{Quote(path)}} -ErrorAction Stop
            $gitCommon = (git rev-parse --git-common-dir).Trim()
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            $lockPath = Join-Path ([IO.Path]::GetFullPath($gitCommon, (Get-Location).Path)) 'orisumi-on.lock'
            try {
                $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            } catch {
                [Console]::Error.WriteLine('远端检出正被另一个 orisumi-dev on 使用，已停止同步')
                exit 1
            }
            try {
            function Assert-Clean {
                $changes = git --no-optional-locks status --porcelain=v1 --untracked-files=all
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                if ($changes) {
                    foreach ($line in $changes) { [Console]::Error.WriteLine($line) }
                    [Console]::Error.WriteLine('远端工作区有未提交改动，已拒绝覆盖')
                    exit 1
                }
            }
            Assert-Clean
            git checkout --no-overwrite-ignore --detach {{commit}}
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            $tree = git rev-parse 'HEAD^{tree}'
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            if ($tree.Trim() -cne '{{tree}}') {
                [Console]::Error.WriteLine("远端 tree 为 $tree，预期 {{tree}}，已停止执行")
                exit 1
            }
            Assert-Clean

            """);
        foreach (var (key, value) in environment)
            script.AppendLine($"$env:{key} = {Quote(value)}");
        script.AppendLine("[Console]::Out.Write([char]30)");
        if (command.Length == 0)
        {
            script.AppendLine("exit 0");
            script.AppendLine("} finally { $lock.Dispose() }");
            return script.ToString();
        }

        script.AppendLine($"$commandArgs = @({string.Join(", ", command.Select(Quote))})");
        script.AppendLine("& orisumi-dev @commandArgs");
        script.AppendLine("exit $LASTEXITCODE");
        script.AppendLine("} finally { $lock.Dispose() }");
        return script.ToString();

        // PowerShell also treats typographic single quotes as delimiters.
        static string Quote(string value) => "'" + Regex.Replace(value, "['‘’‚‛]", "$&$&") + "'";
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
