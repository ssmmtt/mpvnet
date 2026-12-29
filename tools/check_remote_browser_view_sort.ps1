# Verify remote browser icon view, sorting, caching, close confirmation, and i18n from compiled mpvnet.exe.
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

function New-RemoteItem([string]$name, [bool]$isDir, [long]$size, [Nullable[DateTime]]$mod) {
    $it = New-Object mpvnet.Remote.RemoteFileItem
    $it.Name = $name
    $it.FullPath = '/' + $name
    $it.IsDirectory = $isDir
    $it.Size = $size
    $it.ModifiedTime = $mod
    return $it
}

# 1) View mode & sort enum parsing / fallback / stepping / card metrics
$tHelper = [mpvnet.Remote.RemoteBrowserSortHelper]
Assert ($tHelper::ParseViewMode('LargeIcons') -eq [mpvnet.Remote.RemoteBrowserViewMode]::LargeIcons) 'ParseViewMode parses LargeIcons'
Assert ($tHelper::ParseViewMode('bad-value') -eq [mpvnet.Remote.RemoteBrowserViewMode]::Details) 'ParseViewMode falls back to Details on invalid string'
Assert ($tHelper::ParseViewMode('') -eq [mpvnet.Remote.RemoteBrowserViewMode]::Details) 'ParseViewMode falls back to Details on empty string'
Assert ($tHelper::ParseIconSize('Details') -eq [mpvnet.Remote.RemoteBrowserViewMode]::LargeIcons) 'ParseIconSize rejects Details and falls back to LargeIcons'
Assert ($tHelper::ParseIconSize('ExtraLargeIcons') -eq [mpvnet.Remote.RemoteBrowserViewMode]::ExtraLargeIcons) 'ParseIconSize parses ExtraLargeIcons'
Assert ($tHelper::ParseSortColumn('modified') -eq [mpvnet.Remote.RemoteBrowserSortColumn]::Modified) 'ParseSortColumn is case-insensitive'
Assert ($tHelper::ParseSortColumn('unknown') -eq [mpvnet.Remote.RemoteBrowserSortColumn]::Name) 'ParseSortColumn falls back to Name'

Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::Details, -1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::Details) 'StepViewMode clamps at Details'
Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::Details, 1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::MediumIcons) 'StepViewMode Details -> MediumIcons'
Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::MediumIcons, 1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::LargeIcons) 'StepViewMode MediumIcons -> LargeIcons'
Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::LargeIcons, 1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::ExtraLargeIcons) 'StepViewMode LargeIcons -> ExtraLargeIcons'
Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::ExtraLargeIcons, 1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::ExtraLargeIcons) 'StepViewMode clamps at ExtraLargeIcons'
Assert ($tHelper::StepViewMode([mpvnet.Remote.RemoteBrowserViewMode]::LargeIcons, -1) -eq [mpvnet.Remote.RemoteBrowserViewMode]::MediumIcons) 'StepViewMode LargeIcons -> MediumIcons'

$iw = 0.0; $ih = 0.0; $pw = 0.0; $ph = 0.0
$tHelper::GetCardMetrics([mpvnet.Remote.RemoteBrowserViewMode]::MediumIcons, [ref]$iw, [ref]$ih, [ref]$pw, [ref]$ph)
Assert ($iw -eq 128 -and $ih -eq 126 -and $pw -eq 108 -and $ph -eq 74) 'GetCardMetrics MediumIcons matches spec'
$tHelper::GetCardMetrics([mpvnet.Remote.RemoteBrowserViewMode]::ExtraLargeIcons, [ref]$iw, [ref]$ih, [ref]$pw, [ref]$ph)
Assert ($iw -eq 240 -and $ih -eq 216 -and $pw -eq 220 -and $ph -eq 152) 'GetCardMetrics ExtraLargeIcons matches spec'

# 2) Sorting full matrix (4 fields x asc/desc x foldersFirst on/off + logical sort + tie-breakers)
$d1 = [DateTime]::new(2026, 1, 1, 10, 0, 0, [DateTimeKind]::Utc)
$d2 = [DateTime]::new(2026, 6, 1, 10, 0, 0, [DateTimeKind]::Utc)
$d3 = [DateTime]::new(2026, 12, 1, 10, 0, 0, [DateTimeKind]::Utc)
$sample = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$sample.Add((New-RemoteItem 'ep10.mkv' $false 500 $d2))
$sample.Add((New-RemoteItem 'ep2.mkv' $false 500 $d2))
$sample.Add((New-RemoteItem 'a_clip.mp4' $false 100 $d1))
$sample.Add((New-RemoteItem 'ZFolder' $true -1 $d3))
$sample.Add((New-RemoteItem 'AFolder' $true -1 $d1))

$sNameAscFF = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Name, $true, $true)
Assert (($sNameAscFF | ForEach-Object Name) -join ',' -eq 'AFolder,ZFolder,a_clip.mp4,ep2.mkv,ep10.mkv') 'Sort Name ASC FoldersFirst=true uses natural logical ordering'

$sNameDescFF = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Name, $false, $true)
Assert (($sNameDescFF | ForEach-Object Name) -join ',' -eq 'ZFolder,AFolder,ep10.mkv,ep2.mkv,a_clip.mp4') 'Sort Name DESC FoldersFirst=true keeps folders first'

$sNameAscMix = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Name, $true, $false)
Assert (($sNameAscMix | ForEach-Object Name) -join ',' -eq 'a_clip.mp4,AFolder,ep2.mkv,ep10.mkv,ZFolder') 'Sort Name ASC FoldersFirst=false mixes folders and files'

$sSizeDescFF = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Size, $false, $true)
Assert (($sSizeDescFF | ForEach-Object Name) -join ',' -eq 'AFolder,ZFolder,ep2.mkv,ep10.mkv,a_clip.mp4') 'Sort Size DESC breaks ties by Name ASC logical'

$sSizeAscMix = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Size, $true, $false)
Assert (($sSizeAscMix | ForEach-Object Name) -join ',' -eq 'AFolder,ZFolder,a_clip.mp4,ep2.mkv,ep10.mkv') 'Sort Size ASC FoldersFirst=false mixes by Size then Name ASC'

$sModDescFF = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Modified, $false, $true)
Assert (($sModDescFF | ForEach-Object Name) -join ',' -eq 'ZFolder,AFolder,ep2.mkv,ep10.mkv,a_clip.mp4') 'Sort Modified DESC keeps folders first and ties by Name ASC'

$sModDescMix = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Modified, $false, $false)
Assert (($sModDescMix | ForEach-Object Name) -join ',' -eq 'ZFolder,ep2.mkv,ep10.mkv,a_clip.mp4,AFolder') 'Sort Modified DESC FoldersFirst=false mixes correctly'

$sTypeAscFF = $tHelper::SortItems($sample, [mpvnet.Remote.RemoteBrowserSortColumn]::Type, $true, $true)
Assert ($sTypeAscFF[0].IsDirectory -and $sTypeAscFF[1].IsDirectory -and $sTypeAscFF[2].Name -eq 'ep2.mkv' -and $sTypeAscFF[4].Name -eq 'a_clip.mp4') 'Sort Type ASC FoldersFirst=true groups MKV before MP4 with logical tie-break'

# 3) AppSettings XML serialization & legacy XML compatibility
$ser = New-Object System.Xml.Serialization.XmlSerializer([mpvnet.AppSettings])
$cfg = New-Object mpvnet.AppSettings
$cfg.RemoteBrowserViewMode = 'ExtraLargeIcons'
$cfg.RemoteBrowserLastIconSize = 'MediumIcons'
$cfg.RemoteBrowserSortColumn = 'Size'
$cfg.RemoteBrowserSortAscending = $false
$cfg.RemoteBrowserFoldersFirst = $false
$sw = New-Object System.IO.StringWriter
$ser.Serialize($sw, $cfg)
$sr = New-Object System.IO.StringReader($sw.ToString())
$rt = [mpvnet.AppSettings]$ser.Deserialize($sr)
Assert ($rt.RemoteBrowserViewMode -eq 'ExtraLargeIcons' -and $rt.RemoteBrowserLastIconSize -eq 'MediumIcons' -and $rt.RemoteBrowserSortColumn -eq 'Size' -and (-not $rt.RemoteBrowserSortAscending) -and (-not $rt.RemoteBrowserFoldersFirst)) 'AppSettings XML round-trips all 5 view/sort fields'

$legacyXml = '<?xml version="1.0" encoding="utf-8"?><AppSettings><Volume>55</Volume></AppSettings>'
$srLegacy = New-Object System.IO.StringReader($legacyXml)
$legacy = [mpvnet.AppSettings]$ser.Deserialize($srLegacy)
Assert ($legacy.Volume -eq 55 -and $legacy.RemoteBrowserViewMode -eq 'Details' -and $legacy.RemoteBrowserLastIconSize -eq 'LargeIcons' -and $legacy.RemoteBrowserSortColumn -eq 'Name' -and $legacy.RemoteBrowserSortAscending -and $legacy.RemoteBrowserFoldersFirst) 'AppSettings legacy XML falls back to defaults'

# 4) Sidecar / folder album cover matching priority
$dirItems = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$vid1 = New-RemoteItem 'movie.mkv' $false 1000 $d1
$vid1Exact = New-RemoteItem 'movie.jpg' $false 200 $d1
$vid1Poster = New-RemoteItem 'movie-poster.png' $false 200 $d1
$vid2 = New-RemoteItem 'show.mp4' $false 1000 $d1
$vid2Poster = New-RemoteItem 'show-poster.png' $false 200 $d1
$aud1 = New-RemoteItem 'track01.flac' $false 500 $d1
$folderJpg = New-RemoteItem 'folder.jpg' $false 100 $d1
$dirOnly = New-RemoteItem 'Season 1' $true -1 $d1
$imgOnly = New-RemoteItem 'photo.jpg' $false 100 $d1
$dirItems.AddRange([mpvnet.Remote.RemoteFileItem[]]@($vid1, $vid1Exact, $vid1Poster, $vid2, $vid2Poster, $aud1, $folderJpg, $dirOnly, $imgOnly))
$lookup = $tHelper::BuildCoverLookup($dirItems)

Assert ($tHelper::FindSidecarCover($vid1, $lookup).Name -eq 'movie.jpg') 'FindSidecarCover prefers exact <stem>.jpg over -poster'
Assert ($tHelper::FindSidecarCover($vid2, $lookup).Name -eq 'show-poster.png') 'FindSidecarCover matches <stem>-poster.png'
Assert ($tHelper::FindSidecarCover($aud1, $lookup).Name -eq 'folder.jpg') 'FindSidecarCover matches folder.jpg for audio'
Assert ($null -eq $tHelper::FindSidecarCover($dirOnly, $lookup)) 'FindSidecarCover returns null for folders'
Assert ($null -eq $tHelper::FindSidecarCover($imgOnly, $lookup)) 'FindSidecarCover returns null for images (never self)'

# 5) Thumbnail cache key invalidation + disk cache save/load/prune + PNG decode + ShellThumbnail smoke test
$k1 = [mpvnet.Remote.RemoteThumbnailService]::ComputeCacheKey('s1', '/movies/a.mkv', 1000, $d1)
$k2 = [mpvnet.Remote.RemoteThumbnailService]::ComputeCacheKey('s1', 'movies\a.mkv', 1000, $d1)
$kSize = [mpvnet.Remote.RemoteThumbnailService]::ComputeCacheKey('s1', '/movies/a.mkv', 1001, $d1)
$kMod = [mpvnet.Remote.RemoteThumbnailService]::ComputeCacheKey('s1', '/movies/a.mkv', 1000, $d2)
Assert ($k1 -eq $k2 -and $k1.Length -eq 64) 'ComputeCacheKey is deterministic SHA-256 across normalized paths'
Assert ($k1 -ne $kSize) 'ComputeCacheKey invalidates on file size change'
Assert ($k1 -ne $kMod) 'ComputeCacheKey invalidates on modified time change'

$tmpCache = Join-Path ([System.IO.Path]::GetTempPath()) ('mpvnet_thumb_test_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpCache | Out-Null
try {
    $px = New-Object byte[] (32 * 32 * 4)
    for ($i = 0; $i -lt $px.Length; $i += 4) { $px[$i] = 40; $px[$i+1] = 160; $px[$i+2] = 240; $px[$i+3] = 255 }
    $srcBmp = [System.Windows.Media.Imaging.BitmapSource]::Create(32, 32, 96, 96, [System.Windows.Media.PixelFormats]::Bgr32, $null, $px, 32 * 4)
    $srcBmp.Freeze()

    Assert ([mpvnet.Remote.RemoteThumbnailService]::SaveToDiskCache($tmpCache, $k1, $srcBmp, 256)) 'Disk cache saves JPEG atomically'
    $loaded = [mpvnet.Remote.RemoteThumbnailService]::TryLoadFromDiskCache($tmpCache, $k1)
    Assert ($null -ne $loaded -and $loaded.IsFrozen -and $loaded.PixelWidth -eq 32) 'Disk cache reloads frozen BitmapSource'

    [mpvnet.Remote.RemoteThumbnailService]::SaveToDiskCache($tmpCache, $kSize, $srcBmp, 256) | Out-Null
    [mpvnet.Remote.RemoteThumbnailService]::SaveToDiskCache($tmpCache, $kMod, $srcBmp, 256) | Out-Null
    Start-Sleep -Milliseconds 30
    $pOld = [mpvnet.Remote.RemoteThumbnailService]::GetDiskCachePath($tmpCache, $k1)
    [System.IO.File]::SetLastWriteTimeUtc($pOld, [DateTime]::UtcNow.AddDays(-5))
    $deleted = [mpvnet.Remote.RemoteThumbnailService]::PruneDiskCache($tmpCache, 100MB, 2)
    Assert ($deleted -eq 1 -and -not (Test-Path $pOld)) 'PruneDiskCache evicts oldest entry when over maxFiles'

    # PNG decode & ShellThumbnail smoke test
    $tmpPng = Join-Path $tmpCache 'sample.png'
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($srcBmp))
    $fs = [System.IO.File]::OpenWrite($tmpPng)
    try { $enc.Save($fs) } finally { $fs.Dispose() }
    $decoded = [mpvnet.Remote.RemoteThumbnailService]::DecodeImageBytes([System.IO.File]::ReadAllBytes($tmpPng), 256)
    Assert ($null -ne $decoded -and $decoded.IsFrozen) 'DecodeImageBytes decodes PNG into frozen BitmapSource'
    Assert ($decoded.PixelWidth -eq 32 -and $decoded.PixelHeight -eq 32) 'DecodeImageBytes preserves native 32x32 size without upscaling'
    $shellBmp = [mpvnet.ShellThumbnail]::TryExtract($tmpPng, 128)
    Assert ($null -eq $shellBmp -or $shellBmp.IsFrozen) 'ShellThumbnail.TryExtract completes safely without leaking/crashing'
}
finally {
    if (Test-Path $tmpCache) { Remove-Item -Recurse -Force $tmpCache -ErrorAction SilentlyContinue }
}

# 5b) WebDAV connection limit & LocalStreamProxy thumbnail stream isolation
$tmpDavSrc = New-Object mpvnet.Remote.RemoteSource
$tmpDavSrc.Id = 'dav-test-id'
$tmpDavSrc.Protocol = [mpvnet.Remote.RemoteProtocol]::WebDav
$tmpDavSrc.Host = 'https://example.invalid'
$davClient = New-Object mpvnet.Remote.Clients.WebDavRemoteClient($tmpDavSrc)
$davClient.Dispose()
Assert ([System.Net.ServicePointManager]::DefaultConnectionLimit -ge 64) "WebDavRemoteClient raises DefaultConnectionLimit >= 64 (got $([System.Net.ServicePointManager]::DefaultConnectionLimit))"

$proxy = [mpvnet.Remote.LocalStreamProxy]::new($null)
try {
    $playUrl = $proxy.Register($tmpDavSrc, '/movies/01.mp4', '01.mp4', 1000, $false)
    $thumbUrl = $proxy.Register($tmpDavSrc, '/movies/01.mp4', '01.mp4', 1000, $true)
    Assert ($playUrl -ne $thumbUrl) 'LocalStreamProxy isolates thumbnail proxy URL from playback URL'
    $outSrcId = $null; $outPath = $null; $outName = $null
    Assert ($proxy.TryResolveDisplayInfo($playUrl, [ref]$outSrcId, [ref]$outPath, [ref]$outName)) 'TryResolveDisplayInfo resolves playback URL'
    Assert (-not $proxy.TryResolveDisplayInfo($thumbUrl, [ref]$outSrcId, [ref]$outPath, [ref]$outName)) 'TryResolveDisplayInfo ignores thumbnail URL'
    $proxy.CancelThumbnailStreams()
    Assert ($true) 'LocalStreamProxy.CancelThumbnailStreams executes cleanly'
    $proxy.CancelThumbnailUrl($thumbUrl)
    Assert ($true) 'LocalStreamProxy.CancelThumbnailUrl executes cleanly'
}
finally {
    $proxy.Dispose()
}

# 6) libmpv SW render ABI struct size & enum values
$paramSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type][libmpv+mpv_render_param])
Assert ($paramSize -eq 16) "mpv_render_param size is 16 bytes on x64 (got $paramSize)"
Assert ([int][libmpv+mpv_render_param_type]::MPV_RENDER_PARAM_API_TYPE -eq 1) 'MPV_RENDER_PARAM_API_TYPE == 1'
Assert ([int][libmpv+mpv_render_param_type]::MPV_RENDER_PARAM_SW_SIZE -eq 17) 'MPV_RENDER_PARAM_SW_SIZE == 17'
Assert ([int][libmpv+mpv_render_param_type]::MPV_RENDER_PARAM_SW_FORMAT -eq 18) 'MPV_RENDER_PARAM_SW_FORMAT == 18'
Assert ([int][libmpv+mpv_render_param_type]::MPV_RENDER_PARAM_SW_STRIDE -eq 19) 'MPV_RENDER_PARAM_SW_STRIDE == 19'
Assert ([int][libmpv+mpv_render_param_type]::MPV_RENDER_PARAM_SW_POINTER -eq 20) 'MPV_RENDER_PARAM_SW_POINTER == 20'
Assert ([libmpv]::MPV_RENDER_UPDATE_FRAME -eq [uint64]1) 'MPV_RENDER_UPDATE_FRAME == 1'

# 6b) HeadlessMpv sequential extraction regression check (distinct frames + start=10% seek)
function New-UncompressedAvi([string]$path, [byte]$b0, [byte]$g0, [byte]$r0, [byte]$b1, [byte]$g1, [byte]$r1) {
    $w = 16; $h = 16; $stride = $w * 3; $frameBytes = $stride * $h; $n = 20
    $ms = New-Object System.IO.MemoryStream; $bw = New-Object System.IO.BinaryWriter($ms)
    $moviMs = New-Object System.IO.MemoryStream; $moviBw = New-Object System.IO.BinaryWriter($moviMs)
    $moviBw.Write([System.Text.Encoding]::ASCII.GetBytes('movi'))
    for ($f = 0; $f -lt $n; $f++) {
        $moviBw.Write([System.Text.Encoding]::ASCII.GetBytes('00db'))
        $moviBw.Write([uint32]$frameBytes)
        $buf = New-Object byte[] $frameBytes
        $cb = if ($f -eq 0) { $b0 } else { $b1 }
        $cg = if ($f -eq 0) { $g0 } else { $g1 }
        $cr = if ($f -eq 0) { $r0 } else { $r1 }
        for ($i = 0; $i -lt $frameBytes; $i += 3) { $buf[$i] = $cb; $buf[$i+1] = $cg; $buf[$i+2] = $cr }
        $moviBw.Write($buf)
    }
    $moviData = $moviMs.ToArray()
    $strh = New-Object byte[] 56
    [System.Text.Encoding]::ASCII.GetBytes('vids').CopyTo($strh, 0); [System.Text.Encoding]::ASCII.GetBytes('DIB ').CopyTo($strh, 4)
    [BitConverter]::GetBytes([uint32]1).CopyTo($strh, 20); [BitConverter]::GetBytes([uint32]1).CopyTo($strh, 24)
    [BitConverter]::GetBytes([uint32]$n).CopyTo($strh, 32); [BitConverter]::GetBytes([uint32]$frameBytes).CopyTo($strh, 36)
    $strf = New-Object byte[] 40
    [BitConverter]::GetBytes([uint32]40).CopyTo($strf, 0); [BitConverter]::GetBytes([int32]$w).CopyTo($strf, 4); [BitConverter]::GetBytes([int32]$h).CopyTo($strf, 8)
    [BitConverter]::GetBytes([uint16]1).CopyTo($strf, 12); [BitConverter]::GetBytes([uint16]24).CopyTo($strf, 14); [BitConverter]::GetBytes([uint32]$frameBytes).CopyTo($strf, 20)
    $strlMs = New-Object System.IO.MemoryStream; $strlBw = New-Object System.IO.BinaryWriter($strlMs)
    $strlBw.Write([System.Text.Encoding]::ASCII.GetBytes('strl'))
    $strlBw.Write([System.Text.Encoding]::ASCII.GetBytes('strh')); $strlBw.Write([uint32]$strh.Length); $strlBw.Write($strh)
    $strlBw.Write([System.Text.Encoding]::ASCII.GetBytes('strf')); $strlBw.Write([uint32]$strf.Length); $strlBw.Write($strf)
    $strlData = $strlMs.ToArray()
    $avih = New-Object byte[] 56
    [BitConverter]::GetBytes([uint32]1000000).CopyTo($avih, 0); [BitConverter]::GetBytes([uint32]0x10).CopyTo($avih, 12)
    [BitConverter]::GetBytes([uint32]$n).CopyTo($avih, 16); [BitConverter]::GetBytes([uint32]1).CopyTo($avih, 24)
    [BitConverter]::GetBytes([uint32]$frameBytes).CopyTo($avih, 28); [BitConverter]::GetBytes([uint32]$w).CopyTo($avih, 32); [BitConverter]::GetBytes([uint32]$h).CopyTo($avih, 36)
    $hdrlMs = New-Object System.IO.MemoryStream; $hdrlBw = New-Object System.IO.BinaryWriter($hdrlMs)
    $hdrlBw.Write([System.Text.Encoding]::ASCII.GetBytes('hdrl'))
    $hdrlBw.Write([System.Text.Encoding]::ASCII.GetBytes('avih')); $hdrlBw.Write([uint32]$avih.Length); $hdrlBw.Write($avih)
    $hdrlBw.Write([System.Text.Encoding]::ASCII.GetBytes('LIST')); $hdrlBw.Write([uint32]$strlData.Length); $hdrlBw.Write($strlData)
    $hdrlData = $hdrlMs.ToArray()
    $riffSize = 4 + (8 + $hdrlData.Length) + (8 + $moviData.Length)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF')); $bw.Write([uint32]$riffSize); $bw.Write([System.Text.Encoding]::ASCII.GetBytes('AVI '))
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('LIST')); $bw.Write([uint32]$hdrlData.Length); $bw.Write($hdrlData)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('LIST')); $bw.Write([uint32]$moviData.Length); $bw.Write($moviData)
    [System.IO.File]::WriteAllBytes($path, $ms.ToArray())
}

function Write-SolidPng([string]$path, [byte]$r, [byte]$g, [byte]$b) {
    $px = New-Object byte[] (32 * 32 * 4)
    for ($i = 0; $i -lt $px.Length; $i += 4) { $px[$i] = $b; $px[$i+1] = $g; $px[$i+2] = $r; $px[$i+3] = 255 }
    $bs = [System.Windows.Media.Imaging.BitmapSource]::Create(32, 32, 96, 96, [System.Windows.Media.PixelFormats]::Bgra32, $null, $px, 32 * 4)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bs))
    $fs = [System.IO.File]::OpenWrite($path)
    try { $enc.Save($fs) } finally { $fs.Dispose() }
}

$tmpMedia = Join-Path ([System.IO.Path]::GetTempPath()) ('mpvnet_mpv_seq_' + [Guid]::NewGuid().ToString('N'))
$oldPath = $env:PATH
New-Item -ItemType Directory -Force -Path $tmpMedia | Out-Null
try {
    $binDir = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\bin'
    $env:PATH = $binDir + ';' + $env:PATH

    $png1 = Join-Path $tmpMedia 'p1.png'
    $png2 = Join-Path $tmpMedia 'p2.png'
    Write-SolidPng $png1 220 30 30
    Write-SolidPng $png2 30 210 40

    $avi1 = Join-Path $tmpMedia 'v1.avi' # frame 0 red, frames 1..19 green (start=10% => green)
    $avi2 = Join-Path $tmpMedia 'v2.avi' # frame 0 yellow, frames 1..19 blue (start=10% => blue)
    New-UncompressedAvi $avi1 0 0 220 0 220 0
    New-UncompressedAvi $avi2 0 220 220 220 0 0

    $pb = New-Object byte[] 4
    $bmpP1 = [mpvnet.Remote.RemoteThumbnailService]::TryExtractWithHeadlessMpv($png1, $false, 64)
    Assert ($null -ne $bmpP1 -and $bmpP1.IsFrozen) 'HeadlessMpv extracts frozen bitmap for p1.png'
    if ($null -ne $bmpP1) {
        $bmpP1.CopyPixels([System.Windows.Int32Rect]::new(8, 8, 1, 1), $pb, 4, 0)
        Assert ($pb[2] -gt 180 -and $pb[1] -lt 70 -and $pb[0] -lt 70) "p1.png pixel is red (got R=$($pb[2]) G=$($pb[1]) B=$($pb[0]))"
    }

    $bmpP2 = [mpvnet.Remote.RemoteThumbnailService]::TryExtractWithHeadlessMpv($png2, $false, 64)
    Assert ($null -ne $bmpP2 -and $bmpP2.IsFrozen) 'HeadlessMpv extracts frozen bitmap for p2.png'
    if ($null -ne $bmpP2) {
        $bmpP2.CopyPixels([System.Windows.Int32Rect]::new(8, 8, 1, 1), $pb, 4, 0)
        Assert ($pb[1] -gt 180 -and $pb[2] -lt 70 -and $pb[0] -lt 70) "p2.png pixel is green (got R=$($pb[2]) G=$($pb[1]) B=$($pb[0]))"
    }

    $bmpV1 = [mpvnet.Remote.RemoteThumbnailService]::TryExtractWithHeadlessMpv($avi1, $false, 64)
    Assert ($null -ne $bmpV1 -and $bmpV1.IsFrozen) 'HeadlessMpv extracts frozen bitmap for v1.avi'
    if ($null -ne $bmpV1) {
        $bmpV1.CopyPixels([System.Windows.Int32Rect]::new(8, 8, 1, 1), $pb, 4, 0)
        Assert ($pb[1] -gt 180 -and $pb[2] -lt 40 -and $pb[0] -lt 40) "v1.avi hits start=10% green frame (got R=$($pb[2]) G=$($pb[1]) B=$($pb[0]))"
    }

    $bmpV2 = [mpvnet.Remote.RemoteThumbnailService]::TryExtractWithHeadlessMpv($avi2, $false, 64)
    Assert ($null -ne $bmpV2 -and $bmpV2.IsFrozen) 'HeadlessMpv extracts frozen bitmap for v2.avi'
    if ($null -ne $bmpV2) {
        $bmpV2.CopyPixels([System.Windows.Int32Rect]::new(8, 8, 1, 1), $pb, 4, 0)
        Assert ($pb[0] -gt 180 -and $pb[2] -lt 40 -and $pb[1] -lt 40) "v2.avi hits start=10% blue frame without stale bleed (got R=$($pb[2]) G=$($pb[1]) B=$($pb[0]))"
    }
}
finally {
    $env:PATH = $oldPath
    if (Test-Path $tmpMedia) { Remove-Item -Recurse -Force $tmpMedia -ErrorAction SilentlyContinue }
}

# 7) RemoteFileItem notification properties
$propNames = New-Object 'System.Collections.Generic.List[string]'
$obsItem = New-RemoteItem 'demo.mkv' $false 2048 $d2
$obsItem.add_PropertyChanged({ param($s, $e) $propNames.Add($e.PropertyName) })
$obsItem.IsThumbnailLoading = $true
Assert ($propNames.Contains('IsThumbnailLoading')) 'RemoteFileItem notifies IsThumbnailLoading'
Assert ($obsItem.ItemKind -eq 'Video' -and $obsItem.ExtensionBadgeText -eq 'MKV') 'RemoteFileItem exposes ItemKind and ExtensionBadgeText'
Assert ($obsItem.IconTooltipText.Contains('demo.mkv') -and $obsItem.IconTooltipText.Contains('MKV')) 'RemoteFileItem exposes IconTooltipText metadata'

# 7b) Status bar selection info formatter (single file, single folder, multi-select, empty)
[mpvnet.I18n]::Init('zh')
$selName = ''; $selMeta = ''; $selTip = ''
$emptyList = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
[mpvnet.RemoteBrowserWindow]::FormatSelectionInfo($emptyList, [ref]$selName, [ref]$selMeta, [ref]$selTip)
Assert ($selName -eq '' -and $selMeta -eq '' -and $selTip -eq '') 'FormatSelectionInfo returns empty for no selection'

$singleFileList = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$singleFileList.Add($obsItem)
[mpvnet.RemoteBrowserWindow]::FormatSelectionInfo($singleFileList, [ref]$selName, [ref]$selMeta, [ref]$selTip)
Assert ($selName -eq 'demo.mkv') "FormatSelectionInfo single file name (got $selName)"
Assert ($selMeta.Contains('MKV') -and $selMeta.Contains('2 KB') -and $selMeta.Contains($obsItem.ModifiedText)) "FormatSelectionInfo single file meta (got $selMeta)"

$singleDirList = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$selDir = New-RemoteItem 'Season 1' $true -1 $d2
$singleDirList.Add($selDir)
[mpvnet.RemoteBrowserWindow]::FormatSelectionInfo($singleDirList, [ref]$selName, [ref]$selMeta, [ref]$selTip)
Assert ($selName -eq 'Season 1' -and $selMeta.Contains($selDir.TypeText) -and -not $selMeta.Contains('KB') -and $selMeta.Contains($selDir.ModifiedText)) "FormatSelectionInfo single folder omits size (got $selMeta)"

$multiList = New-Object 'System.Collections.Generic.List[mpvnet.Remote.RemoteFileItem]'
$multiList.Add($obsItem)
$multiList.Add((New-RemoteItem 'ep02.mkv' $false 1024 $d2))
[mpvnet.RemoteBrowserWindow]::FormatSelectionInfo($multiList, [ref]$selName, [ref]$selMeta, [ref]$selTip)
Assert ($selName.Contains('2') -and $selMeta.Contains('3 KB')) "FormatSelectionInfo multi-select count & total size (got '$selName' / '$selMeta')"

# 8) MainForm close confirmation guard & quit keybinding parser
Assert ([mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::UserClosing, $false, $true, $false)) 'ConfirmClose true for UserClosing while remote browser open'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($false, [System.Windows.Forms.CloseReason]::UserClosing, $false, $true, $false)) 'ConfirmClose false when remote browser closed'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::WindowsShutDown, $false, $true, $false)) 'ConfirmClose false on WindowsShutDown'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::TaskManagerClosing, $false, $true, $false)) 'ConfirmClose false on TaskManagerClosing'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::UserClosing, $true, $true, $false)) 'ConfirmClose false on initFailed'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::UserClosing, $false, $false, $false)) 'ConfirmClose false when quit not needed'
Assert (-not [mpvnet.MainForm]::ShouldConfirmCloseOnRemoteBrowserOpen($true, [System.Windows.Forms.CloseReason]::UserClosing, $false, $true, $true)) 'ConfirmClose false when already confirmed (no double prompt)'

$confText = @"
# comment
_ quit #menu: Exit
q quit
Ctrl+x quit
Q script-message-to mpvnet quit-watch-later
"@
$bindings = [mpvnet.MainForm]::ParseQuitKeyBindings($confText)
Assert ($bindings.Count -eq 2) "ParseQuitKeyBindings extracts exact active quit bindings (got $($bindings.Count))"
Assert ([mpvnet.MainForm]::MatchesQuitKeyBinding($bindings, [int][System.Windows.Forms.Keys]::Q, [System.Windows.Forms.Keys]::None)) 'MatchesQuitKeyBinding matches plain q'
Assert (-not [mpvnet.MainForm]::MatchesQuitKeyBinding($bindings, [int][System.Windows.Forms.Keys]::Q, [System.Windows.Forms.Keys]::Shift)) 'MatchesQuitKeyBinding does not confuse Shift+Q (quit-watch-later)'
Assert ([mpvnet.MainForm]::MatchesQuitKeyBinding($bindings, [int][System.Windows.Forms.Keys]::X, [System.Windows.Forms.Keys]::Control)) 'MatchesQuitKeyBinding matches Ctrl+x'

# 9) Chinese localization keys check
[mpvnet.I18n]::Init('zh')
$keys = @(
    'View mode',
    'View options',
    'Switch between List and Icon view',
    'Details',
    'Medium Icons',
    'Large Icons',
    'Extra Large Icons',
    'Sort by',
    'Sort options',
    'Ascending',
    'Descending',
    'Folders first',
    'Confirm Exit',
    'The Remote Media Browser is currently open. Closing the player will also close the Remote Media Browser. Exit anyway?',
    'The Remote Media Browser is open and a remote download or delete task is currently running. Closing the player will interrupt the task and close both windows. Exit anyway?',
    '{0} selected',
    'Total {0}'
)
foreach ($k in $keys) {
    $tr = [mpvnet.I18n]::_($k)
    Assert ($tr -ne $k -and $tr.Length -gt 0) "zh translation exists for: $k"
}
Assert ([mpvnet.I18n]::_('View').Length -gt 0 -and [mpvnet.I18n]::_('View') -ne 'View') 'Existing top-level View translation preserved'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'
