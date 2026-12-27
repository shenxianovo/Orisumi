using System.IO.Compression;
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
                    远端命令默认使用两个独立工作树之一。只同步或 --in-place 使用主检出，有未提交改动时停止。
                    --detach 在后台运行并打印作业号。--wait 从头读取作业日志，返回命令退出码。

                    orisumi-dev on windows-pc
                    orisumi-dev on windows-pc check Instance
                    orisumi-dev on --env HTTPS_PROXY=http://127.0.0.1:7897 windows-pc release 6.3.0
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
        if (wait is not null) return await Execute(Preamble(path) + WaitScript(wait), output);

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
        // Only publishing uses the pushed commit, and stays in place so bin/release stays reusable across retries.
        var release = command is ["release", ..] && !command.Contains("--plan") && !command.Contains("--verify") && !command.Contains("--local");
        inPlace = inPlace || release;
        var tree = release ? await Git("rev-parse", head + "^{tree}") : await Repository.WorkTree(checkout, token);
        var clean = release || (await Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).Length == 0;
        if (clean && await Git("rev-parse", head + "^{tree}") != tree)
            throw new InvalidDataException("本地工作树与 HEAD 的 tree 不一致，已停止同步。");
        var commit = clean ? head : await Git("commit-tree", tree, "-p", head, "-m", "orisumi-dev on sync");
        var target = inPlace ? "refs/heads/sync" : $"refs/orisumi-on/commits/{commit}";
        var refspec = $"{commit}:{target}";
        if (push is null) await Git("push", "--force", device, refspec);
        else await push(device, refspec, token);

        using var stream = new RemoteOutput(output);
        var code = await Execute(Script(path, commit, tree, environment, command, inPlace, detach), stream);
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

        Task<int> Execute(string script, TextWriter writer)
        {
            // SSH joins the command with spaces. Keep it below cmd.exe's 8191 characters even with the runner,
            // and keep all caller-supplied text out of the login shell's quoting rules.
            using var data = new MemoryStream();
            using (var zip = new GZipStream(data, CompressionLevel.Optimal, leaveOpen: true))
                zip.Write(Encoding.UTF8.GetBytes(script));
            var payload = Convert.ToBase64String(data.ToArray());
            var invoke = "Invoke-Expression ([IO.StreamReader]::new([IO.Compression.GZipStream]::new(" +
                $"[IO.MemoryStream]::new([Convert]::FromBase64String('{payload}')), " +
                "[IO.Compression.CompressionMode]::Decompress)).ReadToEnd())";
            string[] options = port is null ? [] : ["-p", port];
            string[] sshArgs = ["-o", "BatchMode=yes", .. options, host, "pwsh", "-NoProfile", "-NonInteractive",
                "-Command", $"\"{invoke}\""];
            return ssh is null ? RunProcess.Run("ssh", sshArgs, writer, token) : ssh(sshArgs, writer, token);
        }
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

    private static string Preamble(string path) => $$"""
        [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new()
        $ErrorActionPreference = 'Stop'
        Set-Location -LiteralPath {{Quote(path)}} -ErrorAction Stop
        $main = (Get-Location).Path
        $state = Join-Path (Split-Path $main -Parent) '.orisumi-on'

        """;

    private static string WaitScript(string job) => $$"""
        $dir = Join-Path $state 'jobs' '{{job}}'
        $log = Join-Path $dir 'output.log'
        $exit = Join-Path $dir 'exit.code'
        $ready = Join-Path $dir 'runner.pid'
        if (![IO.File]::Exists($ready)) { [Console]::Error.WriteLine('远端作业 {{job}} 不存在'); exit 1 }
        $readyLines = [IO.File]::ReadAllLines($ready)
        $runner = [int]$readyLines[0]
        $runnerStart = if ($readyLines.Length -gt 1) { $readyLines[1].Trim() } else { '' }
        $file = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite, Delete')
        $stdout = [Console]::OpenStandardOutput()
        try {
            do {
                $done = [IO.File]::Exists($exit)
                $file.CopyTo($stdout)
                $stdout.Flush()
                if (!$done) {
                    $proc = Get-Process -Id $runner -ErrorAction SilentlyContinue
                    $alive = $null -ne $proc
                    if ($alive -and $runnerStart) {
                        try { $alive = ($proc.StartTime.ToUniversalTime().Ticks.ToString() -eq $runnerStart) } catch { }
                    }
                    if (!$alive -and ![IO.File]::Exists($exit)) {
                        [Console]::Error.WriteLine('远端作业 {{job}} 已中断，未记录退出码')
                        exit 1
                    }
                    Start-Sleep -Milliseconds 250
                }
            } until ($done)
            exit ([int][IO.File]::ReadAllText($exit))
        } finally { $file.Dispose() }
        """;

    private static string Script(string path, string commit, string tree, Dictionary<string, string> environment,
        string[] command, bool inPlace, bool detach)
    {
        var script = new StringBuilder(Preamble(path));
        script.AppendLine($$"""
            $common = git rev-parse --path-format=absolute --git-common-dir
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            {{(inPlace ? "$slots = @($main)" : """
            [void][IO.Directory]::CreateDirectory($state)
            $slots = @((Join-Path $state 'slot-1'), (Join-Path $state 'slot-2'))
            """)}}
            function Open-Lock($path) {
                [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None')
            }
            foreach ($slot in $slots) {
                $lockPath = {{(inPlace ? "Join-Path $common 'orisumi-on.lock'" : "$slot + '.lock'")}}
                $gate = $null
                try {
                    # Keep other callers out while the runner takes ownership of the lock.
                    $gate = Open-Lock ($lockPath + '.handoff')
                    $lock = Open-Lock $lockPath
                    break
                } catch [IO.IOException] {
                    if ($gate) { $gate.Dispose() }
                }
            }
            if (!$lock) { [Console]::Error.WriteLine("远端工作树正被占用：$($slots -join ', ')"); exit 1 }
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
            """);
        script.AppendLine(inPlace ? $$"""
            Assert-Clean
            git checkout --no-overwrite-ignore --detach {{commit}}
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            """ : $$"""
            [Console]::WriteLine("slot=$slot")
            $managed = "$lockPath.managed"
            $valid = $false
            $gitFile = Join-Path $slot '.git'
            if ([IO.File]::Exists($managed) -and [IO.File]::Exists($gitFile) -and !(Get-Item -LiteralPath $slot -Force).LinkType) {
                $paths = git -C $slot rev-parse --path-format=absolute --git-common-dir --git-dir 2>$null
                if ($LASTEXITCODE -eq 0 -and $paths[0] -eq $common -and $paths[1] -ne $common) {
                    # A copied .git file would check out over the other slot's index and HEAD.
                    $backlink = Join-Path $paths[1] 'gitdir'
                    $valid = [IO.File]::Exists($backlink) -and
                        [IO.Path]::GetFullPath([IO.File]::ReadAllText($backlink).TrimEnd(), $paths[1]) -eq $gitFile
                }
            }
            if (!$valid) {
                if (Test-Path -LiteralPath $slot) {
                    $saved = "$slot.invalid-$([guid]::NewGuid())"
                    Move-Item -LiteralPath $slot -Destination $saved
                    [Console]::WriteLine("无效工作树已移至 $saved")
                }
                # --force also repairs a slot whose directory vanished but whose registration remains.
                git worktree add --detach --force $slot {{commit}}
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                [IO.File]::WriteAllText($managed, $slot)
                Set-Location -LiteralPath $slot
            } else {
                Set-Location -LiteralPath $slot
                git checkout --detach --force {{commit}}
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                git clean -fd
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
            """);
        script.AppendLine($$"""
            $tree = git rev-parse 'HEAD^{tree}'
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            if ($tree.Trim() -cne '{{tree}}') {
                [Console]::Error.WriteLine("远端 tree 为 $tree，预期 {{tree}}，已停止执行")
                exit 1
            }
            Assert-Clean
            [Console]::Out.Write([char]30)
            """);
        if (command.Length > 0)
        {
            script.AppendLine($"$commandArgs = @({string.Join(", ", command.Select(Quote))})");
            if (detach)
            {
                script.AppendLine("$environment = @{}");
                foreach (var (key, value) in environment)
                    script.AppendLine($"$environment[{Quote(key)}] = {Quote(value)}");
                script.AppendLine(Detach);
            }
            else
            {
                foreach (var (key, value) in environment)
                    script.AppendLine($"$env:{key} = {Quote(value)}");
                script.AppendLine("& orisumi-dev @commandArgs");
                script.AppendLine("exit $LASTEXITCODE");
            }
        }
        script.AppendLine("exit 0");
        script.AppendLine("} finally { $lock.Dispose(); $gate.Dispose() }");
        return script.ToString();
    }

    // PowerShell also treats typographic single quotes as delimiters.
    private static string Quote(string value) => "'" + Regex.Replace(value, "['‘’‚‛]", "$&$&") + "'";

    private const string Detach = """
        $job = [guid]::NewGuid().ToString('N')
        $owner = "$lockPath.job"
        [IO.File]::WriteAllText($owner, $job)
        $jobs = Join-Path $state 'jobs'
        $dir = Join-Path $jobs $job
        [void][IO.Directory]::CreateDirectory($dir)
        Get-ChildItem -LiteralPath $jobs -Directory |
            Where-Object { $_.Name -match '^[a-f0-9]{32}$' -and !$_.LinkType -and [IO.File]::Exists((Join-Path $_.FullName 'exit.code')) } |
            Sort-Object { [IO.File]::GetLastWriteTimeUtc((Join-Path $_.FullName 'exit.code')) } -Descending | Select-Object -Skip 20 |
            ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
        $log = Join-Path $dir 'output.log'
        $request = Join-Path $dir 'request.clixml'
        $runner = Join-Path $dir 'runner.ps1'
        $source = @'
        param([switch]$Launch)
        $ErrorActionPreference = 'Stop'
        if ($Launch) {
            Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -WindowStyle Hidden -WorkingDirectory $PSScriptRoot -ArgumentList '-NoProfile -NonInteractive -File runner.ps1'
            exit
        }
        [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new()
        $dir = $PSScriptRoot
        function Publish($name, $text) {
            $path = Join-Path $dir $name
            [IO.File]::WriteAllText("$path.tmp", $text)
            [IO.File]::Move("$path.tmp", $path, $true)
        }
        $writer = [IO.StreamWriter]::new((Join-Path $dir 'output.log'), $false, $OutputEncoding)
        $writer.AutoFlush = $true
        $code = 1
        $meta = @{ pid = $PID; started = [DateTime]::UtcNow }
        try {
            $request = Join-Path $dir 'request.clixml'
            $params = Import-Clixml -LiteralPath $request
            $lock = [IO.File]::Open($params.lock, 'OpenOrCreate', 'ReadWrite', 'None')
            Remove-Item -LiteralPath $request
            if (![IO.File]::Exists($params.owner) -or [IO.File]::ReadAllText($params.owner).Trim() -cne $params.job) {
                throw "槽位已被其他作业接管，已取消运行作业 $($params.job)"
            }
            Set-Location -LiteralPath $params.slot
            $actualTree = (git rev-parse 'HEAD^{tree}').Trim()
            if ($LASTEXITCODE -ne 0 -or $actualTree -cne $params.tree) {
                throw "槽位 tree 为 $actualTree，预期 $($params.tree)，已停止执行"
            }
            $meta.slot = $params.slot
            $meta.tree = $params.tree
            $env:PATH = $params.path
            foreach ($item in $params.environment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($item.Key, $item.Value) }
            $commandArgs = $params.command
            $startedTicks = ''
            try { $startedTicks = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks.ToString() } catch { }
            Publish 'runner.pid' "$PID`n$startedTicks"
            & orisumi-dev @commandArgs 2>&1 | ForEach-Object { $writer.WriteLine([string]$_) }
            $code = $LASTEXITCODE
        } catch {
            $writer.WriteLine($_.Exception.Message)
        } finally {
            $writer.Dispose()
            if ($lock) { $lock.Dispose() }
            $meta.ended = [DateTime]::UtcNow
            $meta.exitCode = $code
            Publish 'meta.json' ($meta | ConvertTo-Json)
            Publish 'exit.code' $code
        }
        '@
        [IO.File]::WriteAllText($runner, $source)
        $params = @{ job = $job; owner = $owner; lock = $lockPath; slot = $slot; tree = $tree; path = $env:PATH; command = $commandArgs; environment = $environment }
        # Preserve literal arguments, including ISO timestamps that ConvertFrom-Json interprets as dates.
        Export-Clixml -LiteralPath $request -InputObject $params -Depth 4
        try {
            $lock.Dispose()
            if ($IsWindows) {
                # Start the launcher outside the OpenSSH session's job object.
                $line = '"{0}\pwsh.exe" -NoProfile -NonInteractive -WindowStyle Hidden -File runner.ps1 -Launch' -f $PSHOME
                $result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $line; CurrentDirectory = $dir }
                if ($result.ReturnValue -ne 0) { throw "无法启动后台作业：$($result.ReturnValue)" }
            } else {
                Start-Process nohup -WorkingDirectory $dir -ArgumentList 'pwsh -NoProfile -NonInteractive -File runner.ps1' -RedirectStandardOutput "$dir/stdout" -RedirectStandardError "$dir/stderr"
            }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $ready = Join-Path $dir 'runner.pid'
            while (![IO.File]::Exists($ready)) {
                if ([IO.File]::Exists((Join-Path $dir 'exit.code'))) {
                    if ([IO.File]::Exists($ready)) { break }
                    throw [IO.File]::ReadAllText($log)
                }
                if ($timer.Elapsed.TotalSeconds -ge 30) { throw "后台作业启动超时：$dir" }
                Start-Sleep -Milliseconds 100
            }
            [Console]::WriteLine("job $job slot=$slot log=$log")
        } finally { [IO.File]::Delete($request) }
        """;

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
