# Verify remote playback resume logic from compiled mpvnet.exe.
param([string]$ExePath = '')
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $PSScriptRoot '..\src\bin\mpvnet.exe'
}
if (-not (Test-Path $ExePath)) { throw "Build mpv.net first: missing $ExePath" }
$asm = [System.Reflection.Assembly]::LoadFrom((Resolve-Path $ExePath).Path)

$failed = 0
function Assert([bool]$cond, [string]$msg) {
    if ($cond) { Write-Host "ok: $msg" }
    else { Write-Host "FAIL: $msg"; $script:failed++ }
}

function U([string]$escaped) {
    return [System.Text.RegularExpressions.Regex]::Unescape($escaped)
}

# 1) RemoteUri round-trip & edge cases
$sourceId = 'a1b2c3d4e5f64789a0b1c2d3e4f50617'
$cnFolder = U '\u7535\u5f71'
$cnFile = (U '\u6d4b\u8bd5') + ' | ep #1 100%?.mkv'
$complexPath = "/$cnFolder/$cnFile"

$built = [mpvnet.Remote.RemoteUri]::Build($sourceId, $complexPath)
Assert ($built.StartsWith('mpvnet-remote://')) 'RemoteUri.Build starts with scheme'
Assert (-not $built.Contains('|')) 'RemoteUri.Build escapes pipe character'
Assert (-not $built.Contains('#')) 'RemoteUri.Build escapes hash character'
Assert (-not $built.Contains('?')) 'RemoteUri.Build escapes question mark'
Assert (-not $built.Contains(' ')) 'RemoteUri.Build escapes spaces'
Assert ([mpvnet.Remote.RemoteUri]::IsRemoteUri($built)) 'RemoteUri.IsRemoteUri true for built URI'
Assert (-not [mpvnet.Remote.RemoteUri]::IsRemoteUri('\\server\share\movie.mkv')) 'RemoteUri.IsRemoteUri false for plain UNC'
Assert (-not [mpvnet.Remote.RemoteUri]::IsRemoteUri('C:\video\movie.mkv')) 'RemoteUri.IsRemoteUri false for local path'

$parsedId = $null
$parsedPath = $null
$ok = [mpvnet.Remote.RemoteUri]::TryParse($built, [ref]$parsedId, [ref]$parsedPath)
Assert $ok 'RemoteUri.TryParse succeeds for complex path'
Assert ($parsedId -eq $sourceId) 'RemoteUri.TryParse restores sourceId'
Assert ($parsedPath -eq $complexPath) 'RemoteUri.TryParse restores complex path verbatim'

$recent = [mpvnet.Remote.RemoteUri]::BuildRecentEntry($sourceId, $complexPath, $cnFile)
$tp = [mpvnet.App]::GetTitleAndPath($recent)
Assert ($tp.Item1 -eq $cnFile) 'App.GetTitleAndPath preserves display title with pipe'
Assert ($tp.Item2 -eq $built) 'App.GetTitleAndPath preserves encoded URI'
Assert ([mpvnet.Remote.RemoteUri]::IsRemoteUri($recent)) 'RemoteUri.IsRemoteUri true for recent entry with title'

$okBad = [mpvnet.Remote.RemoteUri]::TryParse('mpvnet-remote://only-id', [ref]$parsedId, [ref]$parsedPath)
Assert (-not $okBad) 'RemoteUri.TryParse rejects missing path'
$okBadEsc = [mpvnet.Remote.RemoteUri]::TryParse('mpvnet-remote://abc/%ZZ.mkv', [ref]$parsedId, [ref]$parsedPath)
Assert (-not $okBadEsc) 'RemoteUri.TryParse rejects invalid escape sequence'

# Verify CorePlayer.IsUrlOrPipePath recognizes mpvnet-remote://
Assert ([mpvnet.CorePlayer]::IsUrlOrPipePath($built)) 'CorePlayer.IsUrlOrPipePath recognizes mpvnet-remote://'

# 2) RemotePlaybackStateStore persistence, EOF clear, LRU eviction, corrupt XML recovery
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ('mpvnet_remote_state_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
$stateFile = Join-Path $tmpDir 'remote-playback-state.xml'
try {
    $st1 = New-Object mpvnet.Remote.RemotePlaybackState
    $st1.SourceId = 'src1'
    $st1.RemotePath = '/shows/ep1.mkv'
    $st1.PositionSeconds = 123.45
    $st1.Aid = '2'
    $st1.Sid = '3'
    $st1.ExternalSubtitleName = 'ep1.chs.srt'
    $st1.LastUpdatedUtcTicks = 100
    [mpvnet.Remote.RemotePlaybackStateStore]::Upsert($st1, $stateFile, 3)

    $got1 = [mpvnet.Remote.RemotePlaybackStateStore]::Get('SRC1', 'shows\ep1.mkv', $stateFile)
    Assert ($null -ne $got1) 'StateStore.Get matches case-insensitive key & normalized path'
    Assert ([Math]::Abs($got1.PositionSeconds - 123.45) -lt 0.001) 'StateStore persists PositionSeconds'
    Assert ($got1.Aid -eq '2' -and $got1.Sid -eq '3' -and $got1.ExternalSubtitleName -eq 'ep1.chs.srt') 'StateStore persists track fields'

    [mpvnet.Remote.RemotePlaybackStateStore]::ClearPosition('src1', '/shows/ep1.mkv', $stateFile)
    $gotCleared = [mpvnet.Remote.RemotePlaybackStateStore]::Get('src1', '/shows/ep1.mkv', $stateFile)
    Assert ($gotCleared.PositionSeconds -eq 0) 'StateStore.ClearPosition resets PositionSeconds to 0 on EOF'
    Assert ($gotCleared.Aid -eq '2' -and $gotCleared.ExternalSubtitleName -eq 'ep1.chs.srt') 'StateStore.ClearPosition keeps track preferences'

    for ($i = 2; $i -le 5; $i++) {
        $st = New-Object mpvnet.Remote.RemotePlaybackState
        $st.SourceId = 'src1'
        $st.RemotePath = "/shows/ep$i.mkv"
        $st.PositionSeconds = $i * 10
        $st.LastUpdatedUtcTicks = 200 + $i
        [mpvnet.Remote.RemotePlaybackStateStore]::Upsert($st, $stateFile, 3)
    }
    $all = [mpvnet.Remote.RemotePlaybackStateStore]::LoadAll($stateFile)
    Assert ($all.Count -eq 3) 'StateStore enforces maxEntries LRU cap'
    Assert ($null -eq ([mpvnet.Remote.RemotePlaybackStateStore]::Get('src1', '/shows/ep2.mkv', $stateFile))) 'StateStore evicts oldest entry'
    Assert ($null -ne ([mpvnet.Remote.RemotePlaybackStateStore]::Get('src1', '/shows/ep5.mkv', $stateFile))) 'StateStore retains newest entry'

    # Corrupt XML recovery
    [System.IO.File]::WriteAllText($stateFile, '<broken-xml')
    $recovered = [mpvnet.Remote.RemotePlaybackStateStore]::LoadAll($stateFile)
    Assert ($recovered.Count -eq 0) 'StateStore recovers gracefully from corrupt XML'
}
finally {
    if (Test-Path $tmpDir) { Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue }
}

# 3) ResumeLastPlayback.ResolveRecentTarget (deleted remote source MUST NOT fall through)
$localExists = 'C:\fake\local.mkv'
$localMissing = 'C:\fake\missing.mkv'
$remoteValid = [mpvnet.Remote.RemoteUri]::BuildRecentEntry('live-src', '/dir/a.mkv', 'a.mkv')
$remoteDeleted = [mpvnet.Remote.RemoteUri]::BuildRecentEntry('gone-src', '/dir/b.mkv', 'b.mkv')

$srcExists = [System.Func[string,bool]]{ param($id) return $id -eq 'live-src' }
$fileExists = [System.Func[string,bool]]{ param($p) return $p -eq $localExists }

$r1 = [mpvnet.ResumeLastPlayback]::ResolveRecentTarget([string[]]@($remoteValid, $localExists), $srcExists, $fileExists)
Assert ($r1 -eq [mpvnet.App]::GetTitleAndPath($remoteValid).Item2) 'ResolveRecentTarget returns valid remote URI'

$r2 = [mpvnet.ResumeLastPlayback]::ResolveRecentTarget([string[]]@($remoteDeleted, $localExists), $srcExists, $fileExists)
Assert ($null -eq $r2) 'ResolveRecentTarget stops and does NOT fall through when remote source deleted'

$r3 = [mpvnet.ResumeLastPlayback]::ResolveRecentTarget([string[]]@($localMissing, $localExists), $srcExists, $fileExists)
Assert ($r3 -eq $localExists) 'ResolveRecentTarget still falls through for missing local file'

# 4) RemotePlaybackService.BuildLoadFileOptions & RuntimeEntries
$optState = New-Object mpvnet.Remote.RemotePlaybackState
$optState.PositionSeconds = 42.5
$optState.Aid = '2'
$optState.Sid = '3'
$optState.ExternalSubtitleName = ''
$proxyName = (U '\u7535\u5f71') + ',test.mkv'
$expectedLen = [System.Text.Encoding]::UTF8.GetByteCount($proxyName)
$optsProxy = [mpvnet.Remote.RemotePlaybackService]::BuildLoadFileOptions($proxyName, $true, $optState)
Assert ($optsProxy.StartsWith("force-media-title=%$expectedLen%$proxyName,")) 'BuildLoadFileOptions encodes UTF-8 force-media-title with comma'
Assert ($optsProxy.Contains('save-position-on-quit=no')) 'BuildLoadFileOptions suppresses watch_later'
Assert ($optsProxy.Contains('start=42.5')) 'BuildLoadFileOptions emits invariant start seconds'
Assert ($optsProxy.Contains('aid=2') -and $optsProxy.Contains('sid=3')) 'BuildLoadFileOptions emits aid and sid'

$optExt = $optState.Clone()
$optExt.ExternalSubtitleName = 'movie.chs.srt'
$optsExt = [mpvnet.Remote.RemotePlaybackService]::BuildLoadFileOptions('movie.mkv', $false, $optExt)
Assert (-not $optsExt.Contains('force-media-title=')) 'BuildLoadFileOptions omits force-media-title for direct SMB'
Assert (-not $optsExt.Contains('sid=')) 'BuildLoadFileOptions defers numeric sid when ExternalSubtitleName is set'

$optOff = New-Object mpvnet.Remote.RemotePlaybackState
$optOff.PositionSeconds = 0.5
$optOff.Sid = 'no'
$optsOff = [mpvnet.Remote.RemotePlaybackService]::BuildLoadFileOptions('movie.mkv', $false, $optOff)
Assert (-not $optsOff.Contains('start=')) 'BuildLoadFileOptions omits start <= 1s'
Assert ($optsOff.Contains('sid=no')) 'BuildLoadFileOptions preserves sid=no'

$proxyUrl = 'http://127.0.0.1:54321/s/tok/1/movie.mkv'
$smbUnc = '\\nas-host\media\movies\movie.mkv'
$plainUnc = '\\other-host\share\plain.mkv'
[mpvnet.Remote.RemotePlaybackService]::RegisterRuntimeEntry($proxyUrl, $sourceId, 'NAS', '/movies/movie.mkv', 'movie.mkv', $false, $optExt)
[mpvnet.Remote.RemotePlaybackService]::RegisterRuntimeEntry($smbUnc, $sourceId, 'SMB', '/movies/movie.mkv', 'movie.mkv', $true, $optOff)

Assert ([mpvnet.Remote.RemotePlaybackService]::IsManagedRemotePath($proxyUrl)) 'IsManagedRemotePath true for registered proxy URL'
Assert ([mpvnet.Remote.RemotePlaybackService]::IsManagedRemotePath($smbUnc)) 'IsManagedRemotePath true for registered SMB UNC'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::IsManagedRemotePath($plainUnc)) 'IsManagedRemotePath false for external plain UNC'
Assert ([mpvnet.Remote.RemotePlaybackService]::HasSavedSubtitleChoice($proxyUrl)) 'HasSavedSubtitleChoice true for external subtitle state'
Assert ([mpvnet.Remote.RemotePlaybackService]::HasSavedSubtitleChoice($smbUnc)) 'HasSavedSubtitleChoice true for sid=no state'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::HasSavedSubtitleChoice($plainUnc)) 'HasSavedSubtitleChoice false for unmanaged path'

$builtRecent = $null
Assert ([mpvnet.Remote.RemotePlaybackService]::TryBuildRecentEntry($smbUnc, [ref]$builtRecent)) 'TryBuildRecentEntry succeeds for managed SMB UNC'
Assert ([mpvnet.Remote.RemoteUri]::IsRemoteUri($builtRecent)) 'TryBuildRecentEntry outputs mpvnet-remote:// entry'
$plainRecent = $null
Assert (-not [mpvnet.Remote.RemotePlaybackService]::TryBuildRecentEntry($plainUnc, [ref]$plainRecent)) 'TryBuildRecentEntry ignores external plain UNC'

# 5) All 4 clients implement PrepareDirectPlay(string)
foreach ($clientType in @('mpvnet.Remote.Clients.SmbRemoteClient','mpvnet.Remote.Clients.WebDavRemoteClient','mpvnet.Remote.Clients.FtpRemoteClient','mpvnet.Remote.Clients.SftpRemoteClient')) {
    $t = $asm.GetType($clientType)
    Assert ($null -ne $t) "Client type exists: $clientType"
    $m = $t.GetMethod('PrepareDirectPlay', [type[]]@([string]))
    Assert ($null -ne $m) "PrepareDirectPlay(string) exists on $clientType"
}

# 6) New verification assertions for async enrichment guards, subtitle selection, pending restore, and quit-watch-later
$vidItem = New-Object mpvnet.Remote.RemoteFileItem
$vidItem.Name = 'ep1.mkv'
$vidItem.FullPath = '/shows/ep1.mkv'
$vidItem.IsDirectory = $false

$subChs = New-Object mpvnet.Remote.RemoteFileItem
$subChs.Name = 'ep1.chs.srt'
$subChs.FullPath = '/shows/ep1.chs.srt'
$subChs.IsDirectory = $false

$subEng = New-Object mpvnet.Remote.RemoteFileItem
$subEng.Name = 'ep1.eng.srt'
$subEng.FullPath = '/shows/ep1.eng.srt'
$subEng.IsDirectory = $false

$dirList = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$dirList.Add($vidItem)
$dirList.Add($subChs)
$dirList.Add($subEng)

$selAll = [mpvnet.Remote.RemotePlaybackService]::SelectSubtitlesToAttach($vidItem, $dirList, $true, 'ep1.chs.srt')
Assert ($selAll.Count -eq 2) 'SelectSubtitlesToAttach returns all matching subtitles when autoLoadAll is true'
$selSavedOnly = [mpvnet.Remote.RemotePlaybackService]::SelectSubtitlesToAttach($vidItem, $dirList, $false, 'ep1.chs.srt')
Assert ($selSavedOnly.Count -eq 1 -and $selSavedOnly[0].Name -eq 'ep1.chs.srt') 'SelectSubtitlesToAttach returns only saved external subtitle when autoLoadAll is false'
$selNone = [mpvnet.Remote.RemotePlaybackService]::SelectSubtitlesToAttach($vidItem, $dirList, $false, '')
Assert ($selNone.Count -eq 0) 'SelectSubtitlesToAttach returns empty when autoLoadAll is false and no saved subtitle'

Assert ([mpvnet.Remote.RemotePlaybackService]::ShouldPreservePendingExternalSubtitle($true, '1', '')) 'ShouldPreservePendingExternalSubtitle preserves while waiting on default track'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldPreservePendingExternalSubtitle($true, 'no', '')) 'ShouldPreservePendingExternalSubtitle stops when user disables subtitles'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldPreservePendingExternalSubtitle($true, '2', 'ep1.chs.srt')) 'ShouldPreservePendingExternalSubtitle stops once external subtitle is selected'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldPreservePendingExternalSubtitle($false, '1', '')) 'ShouldPreservePendingExternalSubtitle false when not pending'

Assert ([mpvnet.Remote.RemotePlaybackService]::ShouldApplyEnrichment(5, 5, $false, $smbUnc, $smbUnc)) 'ShouldApplyEnrichment true when generation and path match'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldApplyEnrichment(4, 5, $false, $smbUnc, $smbUnc)) 'ShouldApplyEnrichment false for stale generation'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldApplyEnrichment(5, 5, $true, $smbUnc, $smbUnc)) 'ShouldApplyEnrichment false when cancelled'
Assert (-not [mpvnet.Remote.RemotePlaybackService]::ShouldApplyEnrichment(5, 5, $false, $smbUnc, $plainUnc)) 'ShouldApplyEnrichment false when playing path changed'

$flushMethod = [mpvnet.Remote.RemotePlaybackService].GetMethod('FlushActivePlaybackState', [type[]]@([bool]))
Assert ($null -ne $flushMethod) 'FlushActivePlaybackState(bool) overload exists'
$qwlMethod = [mpvnet.Commands].GetMethod('QuitWatchLater', [type[]]@())
Assert ($null -ne $qwlMethod) 'Commands.QuitWatchLater exists'

# 7) Chinese localization check for new OSD messages
[mpvnet.I18n]::Init('zh')
$zhNotFound = [mpvnet.I18n]::_('Remote source not found')
$zhFailed = [mpvnet.I18n]::_('Remote playback failed:')
Assert ($zhNotFound -ne 'Remote source not found' -and $zhNotFound.Length -gt 0) 'zh translation exists for Remote source not found'
Assert ($zhFailed -ne 'Remote playback failed:' -and $zhFailed.Length -gt 0) 'zh translation exists for Remote playback failed:'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'
