# Verify real C# Commands.MediaInfoOsdLineEstimate / MediaInfoOsdFontSize from compiled mpvnet.exe.
param([string]$ExePath = '')
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $PSScriptRoot '..\src\bin\mpvnet.exe'
}
if (-not (Test-Path $ExePath)) { throw "Build mpv.net first: missing $ExePath" }
[void][System.Reflection.Assembly]::LoadFrom((Resolve-Path $ExePath).Path)

$failed = 0
function Assert([bool]$cond, [string]$msg) {
    if ($cond) { Write-Host "ok: $msg" }
    else { Write-Host "FAIL: $msg"; $script:failed++ }
}

Assert (([mpvnet.Commands]::MediaInfoOsdLineEstimate("a`nb`nc")) -eq 3) 'basic lines'
Assert (([mpvnet.Commands]::MediaInfoOsdLineEstimate('N: ' + ('x' * 200))) -ge 3) 'long line wraps'
Assert (([mpvnet.Commands]::MediaInfoOsdFontSize(720, 5)) -eq 18) 'short list caps at 18'
Assert (([mpvnet.Commands]::MediaInfoOsdFontSize(600, 30)) -le 12) '30 lines shrinks on 600px'
Assert (([mpvnet.Commands]::MediaInfoOsdFontSize(600, 50)) -eq 8) '50 lines hits floor'
Assert (([mpvnet.Commands]::MediaInfoOsdFontSize(0, 10)) -eq ([mpvnet.Commands]::MediaInfoOsdFontSize(720, 10))) 'bad height -> 720'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'