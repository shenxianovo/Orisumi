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
    $request = Join-Path $dir 'request.json'
    $params = [IO.File]::ReadAllText($request) | ConvertFrom-Json -AsHashtable -DateKind String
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
