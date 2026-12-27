[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new()
$ErrorActionPreference = 'Stop'
$request = [Console]::In.ReadToEnd() | ConvertFrom-Json -AsHashtable -DateKind String
Set-Location -LiteralPath $request.path
$main = (Get-Location).Path
$state = Join-Path (Split-Path $main -Parent) '.orisumi-on'
& ([scriptblock]::Create($request.script))
