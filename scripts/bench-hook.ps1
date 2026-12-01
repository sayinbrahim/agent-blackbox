# Measures wall-clock time of `bbx hook` as Claude Code runs it: a fresh process per event, payload on stdin.
#   1. PostToolUse with the guard off (the recorder's hot path).
#   2. Stop with the Stop gate on, reading the state cache.
#   3. Stop with the Stop gate on and no cache, rebuilt from a session of -LargeSession records.
# Usage: pwsh scripts/bench-hook.ps1 -Bbx out/bbx [-Runs 50] [-LargeSession 5000]
param(
    [Parameter(Mandatory)][string]$Bbx,
    [int]$Runs = 50,
    [int]$LargeSession = 5000
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Bbx) -and (Test-Path "$Bbx.exe")) { $Bbx = "$Bbx.exe" }   # Windows
$bbxPath = (Resolve-Path $Bbx).Path
$fixtures = [IO.Path]::Combine($PSScriptRoot, '..', 'fixtures', 'hook-events')
$payload = Get-Content -Raw (Join-Path $fixtures 'PostToolUse.bash-test.json')
$stop = Get-Content -Raw (Join-Path $fixtures 'Stop.json')

function Measure-Hook([string]$name, [string]$event, [string]$body, [int]$n, [scriptblock]$before = {}) {
    $times = 1..$n | ForEach-Object {
        & $before
        (Measure-Command { $body | & $bbxPath hook $event | Out-Null }).TotalMilliseconds
    } | Sort-Object
    $median = $times[[int]($times.Count / 2)]
    $p95 = $times[[int][Math]::Ceiling($times.Count * 0.95) - 1]
    "${name}: runs=$n median=$([Math]::Round($median, 1)) ms p95=$([Math]::Round($p95, 1)) ms max=$([Math]::Round($times[-1], 1)) ms"
}

$project = Join-Path ([IO.Path]::GetTempPath()) ("bbx-bench-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $project | Out-Null
Push-Location $project
try {
    & $bbxPath init | Out-Null
    $env:CLAUDE_PROJECT_DIR = $project

    1..3 | ForEach-Object { $payload | & $bbxPath hook PostToolUse }   # warm the file cache
    Measure-Hook 'bbx hook PostToolUse (guard off)' PostToolUse $payload $Runs

    & $bbxPath init --guard | Out-Null
    Measure-Hook 'bbx hook Stop (gate on, cached state)' Stop $stop $Runs

    $log = Get-ChildItem .blackbox/sessions/*.jsonl | Select-Object -First 1
    $have = (Get-Content $log).Count
    if ($have -lt $LargeSession) {
        1..($LargeSession - $have) | ForEach-Object { $payload | & $bbxPath hook PostToolUse }
    }
    $state = Get-ChildItem .blackbox/state/*.json | Select-Object -First 1
    Measure-Hook "bbx hook Stop (gate on, rebuilt from $LargeSession records)" Stop $stop ([Math]::Min($Runs, 20)) { Remove-Item $state.FullName -ErrorAction SilentlyContinue }

    # The recordings must still form a valid chain.
    & $bbxPath verify
    if ($LASTEXITCODE -ne 0) { throw "verify failed" }
    if (Test-Path .blackbox/errors.log) { Get-Content .blackbox/errors.log; throw "hook wrote errors" }
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $project -ErrorAction SilentlyContinue
}
