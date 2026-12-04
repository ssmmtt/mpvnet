# Verify real C# SubtitleTrackUi methods from compiled mpvnet.exe.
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

function Make-SubList($items) {
    $list = New-Object 'System.Collections.Generic.List[System.Tuple[int,string,string]]'
    foreach ($it in $items) {
        $list.Add([System.Tuple]::Create([int]$it.Id, [string]$it.Lang, [string]$it.Title))
    }
    return ,$list
}

$subs = Make-SubList @(
    @{ Id = 1; Lang = 'eng'; Title = 'English' },
    @{ Id = 2; Lang = ''; Title = '中文' },
    @{ Id = 3; Lang = 'chs'; Title = '' }
)
Assert (([mpvnet.SubtitleTrackUi]::FindSidByPreferenceOrder([string[]]@('chs','中文','eng'), $subs)) -eq 3) 'chs before 中文'
Assert (([mpvnet.SubtitleTrackUi]::FindSidByPreferenceOrder([string[]]@('中文','chs'), $subs)) -eq 2) '中文 before chs when ordered first'
Assert (([mpvnet.SubtitleTrackUi]::FindSidByPreferenceOrder([string[]]@('cht','繁体'), (Make-SubList @(
    @{ Id = 1; Lang = 'eng'; Title = '' },
    @{ Id = 2; Lang = ''; Title = '繁体中文' }
)))) -eq 2) 'walks to 繁体'
Assert (([mpvnet.SubtitleTrackUi]::FindSidByPreferenceOrder([string[]]@('sc'), (Make-SubList @(
    @{ Id = 1; Lang = 'eng'; Title = 'Description' }
)))) -eq 0) 'sc does not match Description'
Assert (([mpvnet.SubtitleTrackUi]::FindSidByPreferenceOrder([string[]]@('zh','chi'), (Make-SubList @(
    @{ Id = 1; Lang = 'chi'; Title = '' },
    @{ Id = 2; Lang = 'zh'; Title = '' }
)))) -eq 2) 'zh key before chi key picks zh track first'

# Verify bibliographic ISO 639-2/B -> ISO 639-2/T mapping and localization
Assert (([mpvnet.SubtitleTrackUi]::MapBibliographic('chi')) -eq 'zho') 'chi -> zho'
Assert (([mpvnet.SubtitleTrackUi]::MapBibliographic('ger')) -eq 'deu') 'ger -> deu'
Assert (([mpvnet.SubtitleTrackUi]::MapBibliographic('fre')) -eq 'fra') 'fre -> fra'

[mpvnet.I18n]::Init('zh')
Assert (([mpvnet.SubtitleTrackUi]::LocalizeLanguageLabel('chi')) -eq '中文') 'chi localized to 中文'
Assert (([mpvnet.SubtitleTrackUi]::LocalizeLanguageLabel('ger')) -eq '德语') 'ger localized to 德语'
Assert (([mpvnet.SubtitleTrackUi]::LocalizeLanguageLabel('fre')) -eq '法语') 'fre localized to 法语'
Assert (([mpvnet.SubtitleTrackUi]::LocalizeLanguageLabel('tc')) -eq '繁体中文') 'tc localized to 繁体中文'
Assert (([mpvnet.SubtitleTrackUi]::LocalizeLanguageLabel('sc')) -eq '简体中文') 'sc localized to 简体中文'

if ($failed -gt 0) { Write-Error "FAILED $failed"; exit 1 }
Write-Host 'all checks passed'