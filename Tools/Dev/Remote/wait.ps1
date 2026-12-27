$job = $request.job
$dir = Join-Path $state 'jobs' $job
$log = Join-Path $dir 'output.log'
$exit = Join-Path $dir 'exit.code'
$ready = Join-Path $dir 'runner.pid'
if (![IO.File]::Exists($ready)) { [Console]::Error.WriteLine("远端作业 $job 不存在"); exit 1 }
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
                [Console]::Error.WriteLine("远端作业 $job 已中断，未记录退出码")
                exit 1
            }
            Start-Sleep -Milliseconds 250
        }
    } until ($done)
    exit ([int][IO.File]::ReadAllText($exit))
} finally { $file.Dispose() }
