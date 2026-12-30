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

# Mouse side-button navigation mapping
Assert ([mpvnet.RemoteBrowserWindow]::ResolveNavigationDirection([System.Windows.Input.MouseButton]::XButton1) -eq -1) 'ResolveNavigationDirection maps XButton1 to Back (-1)'
Assert ([mpvnet.RemoteBrowserWindow]::ResolveNavigationDirection([System.Windows.Input.MouseButton]::XButton2) -eq 1) 'ResolveNavigationDirection maps XButton2 to Forward (1)'
Assert ([mpvnet.RemoteBrowserWindow]::ResolveNavigationDirection([System.Windows.Input.MouseButton]::Left) -eq 0) 'ResolveNavigationDirection ignores Left button (0)'
Assert ([mpvnet.RemoteBrowserWindow]::ResolveNavigationDirection([System.Windows.Input.MouseButton]::Right) -eq 0) 'ResolveNavigationDirection ignores Right button (0)'
Assert ([mpvnet.RemoteBrowserWindow]::ResolveNavigationDirection([System.Windows.Input.MouseButton]::Middle) -eq 0) 'ResolveNavigationDirection ignores Middle button (0)'

# XAML declares PreviewMouseDown and PreviewMouseUp handlers on root Window
$xamlPath = Join-Path $PSScriptRoot '..\src\WPF\RemoteBrowserWindow.xaml'
[xml]$xaml = Get-Content -Raw -Encoding UTF8 $xamlPath
$root = $xaml.DocumentElement
Assert ($root.GetAttribute('PreviewMouseDown') -eq 'Window_PreviewMouseDown') 'RemoteBrowserWindow.xaml wires PreviewMouseDown'
Assert ($root.GetAttribute('PreviewMouseUp') -eq 'Window_PreviewMouseUp') 'RemoteBrowserWindow.xaml wires PreviewMouseUp'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'
