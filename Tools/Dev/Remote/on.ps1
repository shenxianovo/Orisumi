function Assert-Clean {
    $changes = git --no-optional-locks status --porcelain=v1 --untracked-files=all
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if ($changes) {
        foreach ($line in $changes) { [Console]::Error.WriteLine($line) }
        [Console]::Error.WriteLine('远端工作区有未提交改动，已拒绝覆盖')
        exit 1
    }
}

function Enter-Slot {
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
        git worktree add --detach --force $slot $commit
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        [IO.File]::WriteAllText($managed, $slot)
        Set-Location -LiteralPath $slot
    } else {
        Set-Location -LiteralPath $slot
        git checkout --detach --force $commit
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        git clean -fd
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

function Start-Runner {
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
    $requestFile = Join-Path $dir 'request.json'
    $runner = Join-Path $dir 'runner.ps1'
    [IO.File]::WriteAllText($runner, $request.runner)
    $params = @{ job = $job; owner = $owner; lock = $lockPath; slot = $slot; tree = $tree; path = $env:PATH; command = $commandArgs; environment = $environment }
    [IO.File]::WriteAllText($requestFile, ($params | ConvertTo-Json -Depth 4))
    try {
        $lock.Dispose()
        # Start the launcher outside the OpenSSH session's job object.
        $line = '"{0}\pwsh.exe" -NoProfile -NonInteractive -WindowStyle Hidden -File runner.ps1 -Launch' -f $PSHOME
        $result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $line; CurrentDirectory = $dir }
        if ($result.ReturnValue -ne 0) { throw "无法启动后台作业：$($result.ReturnValue)" }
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
    } finally { [IO.File]::Delete($requestFile) }
}

$commit = $request.commit
$temporaryRef = $request.temporaryRef
$lock = $gate = $null
try {
    try {
        $common = git rev-parse --path-format=absolute --git-common-dir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        if ($temporaryRef) {
            [void][IO.Directory]::CreateDirectory($state)
            $slots = @((Join-Path $state 'slot-1'), (Join-Path $state 'slot-2'))
        } else {
            $slots = @($main)
        }
        function Open-Lock($path) {
            [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None')
        }
        foreach ($slot in $slots) {
            $lockPath = if ($temporaryRef) { $slot + '.lock' } else { Join-Path $common 'orisumi-on.lock' }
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
        if ($temporaryRef) {
            Enter-Slot
        } else {
            Assert-Clean
            git checkout --no-overwrite-ignore --detach $commit
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
        $tree = git rev-parse 'HEAD^{tree}'
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        if ($tree.Trim() -cne $request.tree) {
            [Console]::Error.WriteLine("远端 tree 为 $tree，预期 $($request.tree)，已停止执行")
            exit 1
        }
        Assert-Clean
    } finally {
        # Detached HEAD now keeps the commit alive. Also release our own ref on checkout failure.
        if ($temporaryRef) {
            git -C $main update-ref -d $temporaryRef $commit
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
    }

    [Console]::Out.Write([char]30)
    $commandArgs = $request.command
    $environment = $request.environment
    if ($request.runner) {
        Start-Runner
    } elseif ($commandArgs.Length) {
        foreach ($item in $environment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($item.Key, $item.Value) }
        & orisumi-dev @commandArgs
        exit $LASTEXITCODE
    }
    exit 0
} finally {
    if ($lock) { $lock.Dispose() }
    if ($gate) { $gate.Dispose() }
}
