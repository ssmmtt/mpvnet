# Verify RemoteBrowserWindow directory load generation guard from compiled mpvnet.exe.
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

$winType = [mpvnet.RemoteBrowserWindow]
Assert ($null -ne $winType) 'RemoteBrowserWindow type exists'

# Valid matching load (case-insensitive source ID + normalized path)
Assert ([mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(3, 3, $false, 'SFTP-1', 'sftp-1', '\self', '/self/')) 'Matching generation, source, and normalized path returns true'

# Stale generation (e.g. A -> B -> A or cancelled load)
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(1, 2, $false, 'smb-1', 'smb-1', '/Photos', '/Photos')) 'Stale generation returns false'

# Cancelled flag set
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(2, 2, $true, 'smb-1', 'smb-1', '/Photos', '/Photos')) 'Cancelled token returns false'

# Switched source (SMB -> SFTP)
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(2, 2, $false, 'smb-1', 'sftp-1', '/Photos', '/self')) 'Different source ID returns false'

# Deleted active source or closed window
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(2, 2, $false, 'smb-1', $null, '/Photos', '/Photos')) 'Null active source returns false'
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(2, 2, $false, 'smb-1', '', '/Photos', '/Photos')) 'Empty active source returns false'

# Same source, switched directory
Assert (-not [mpvnet.RemoteBrowserWindow]::IsCurrentDirectoryLoad(2, 2, $false, 'sftp-1', 'sftp-1', '/a', '/b')) 'Different directory path returns false'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'
