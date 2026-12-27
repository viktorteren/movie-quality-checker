# Tests without showing the window: powershell -STA -File tests\test.ps1 [-Exe path] [-Part 1|2]
# Part 1: pure checks, language, player advice, drive off and on. Part 2: index watching and reopening. No -Part runs both.
# Needs ffmpeg and ffprobe in PATH. Exits with 1 if a case fails. -Dir is only for the second process (app reopened).
param([string]$Exe = "$PSScriptRoot\..\dist\MovieQualityChecker.exe", [int]$Part = 0, [string]$Dir)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

if (-not $Dir -and $Part -eq 0) {
    $failed = 0
    foreach ($n in 1, 2) { powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Part $n; $failed += $LASTEXITCODE }
    if ($failed) { Write-Host "$failed cases failed"; exit 1 }
    Write-Host 'All PASS'
    exit 0
}

$reopened = [bool]$Dir
if (-not $reopened) {
    $Dir = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ('mqc-test-' + [guid]::NewGuid().ToString('N')))).FullName
    $env:MQC_CACHE = "$Dir\cache.xml"
    # English whatever the system language, so that the checks on texts are stable
    [IO.File]::WriteAllText($env:MQC_CACHE, '<cache v="1" last="" lang="en" />')
}
[void][Reflection.Assembly]::LoadFrom($Exe)
[MovieQualityChecker.Cache]::Load()
$Sc = [MovieQualityChecker.Scanner]; $Ca = [MovieQualityChecker.Cache]; $Lg = [MovieQualityChecker.L]; $pr = $Sc::FindProbe($PSScriptRoot); $fl = [Reflection.BindingFlags]'Instance,NonPublic'
$R = "$Dir\film"; $script:fail = 0

function New-Win { $script:w = New-Object MovieQualityChecker.MainForm($pr, [string[]]@()); $script:T = $w.GetType(); $null = $w.Handle; [void][Windows.Forms.Control].GetMethod('CreateControl', $fl, $null, [Type[]]@([bool]), $null).Invoke($w, @($true)) }
function Get-F($n) { , $T.GetField($n, $fl).GetValue($w) }
function Call($n, $a) { [void]$T.GetMethod($n, $fl).Invoke($w, $a) }
function Close-Win { (Get-F 'watch').Stop(); foreach ($eye in @((Get-F 'eyes').Values)) { $eye.Dispose() }; $w.Dispose(); $Ca::Save() }
function Join-Sorted($list) { ($list | Sort-Object) -join ' ' }
function Get-Names { Join-Sorted ((Get-F 'films') | ForEach-Object { $_.FullPath.Replace($R, '') }) }
function Step-Win([scriptblock]$cond, [int]$sec = 20) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $sec) { [Windows.Forms.Application]::DoEvents(); if (& $cond) { return [math]::Round($sw.Elapsed.TotalSeconds, 1) }; Start-Sleep -Milliseconds 40 }; -1 }
function Check($ok, $name) { if ($ok) { Write-Host "PASS $name" } else { $script:fail++; Write-Host "FAIL $name" } }
function Test-It($name, [scriptblock]$act, [string[]]$files, [int]$sec = 20) {
    $want = Join-Sorted $files
    & $act
    $el = Step-Win { (Get-Names) -eq $want -and $null -eq (Get-F 'worker') } $sec
    Check ($el -ge 0) "$name (${el}s)"
    if ($el -lt 0) { Write-Host "     expected: $want"; Write-Host "     found:    $(Get-Names)" }
}
function New-Clip($path, [int]$sec, $format = 'matroska') {
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -t $sec -c:v mpeg4 -c:a ac3 -f $format $path
    if ($LASTEXITCODE) { throw "ffmpeg: $path" }
}

if ($reopened) {
    New-Win
    Check ($Ca::Roots.Count -gt 0 -and $Ca::Known().Count -gt 0) "app reopened: index and known movies read back from the file"
    Call 'StartQuiet' @($false)
    $closed = '\A\sub2\new line.mkv', '\B\Disc', '\B\copying.mkv', '\B\new.mkv', '\B\sub\other name.mkv', '\C\lone renamed.mkv'
    Test-It 'while closed: renamed, moved, folder gone' {} $closed
    Check ($Ca::Roots -contains "$R\C\lone renamed.mkv" -and $Sc::Fresh -eq 0) "single file renamed while closed: stays in the index, read $($Sc::Fresh)"
    $lv = Get-F 'lv'
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film hdr tipo ita eng fra altre video dim cartella') 'same columns after reopening'
    Call 'ResetColumns' @()
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film tipo ita eng rus altre video hdr dim cartella') 'reset columns'
    function Get-Tip($col) {
        $b = $lv.Items[0].SubItems[$lv.Columns[$col].Index].Bounds
        $ev = New-Object Windows.Forms.MouseEventArgs([Windows.Forms.MouseButtons]::None, 0, ($b.X + 3), ($b.Y + 3), 0)
        [void][Windows.Forms.Control].GetMethod('OnMouseMove', $fl).Invoke($lv, [object[]]@($ev.PSObject.BaseObject))
        (Get-F 'tip').GetToolTip($lv)
    }
    $w.Width = 1900
    Check ((Get-Tip 'hdr') -like '*SDR:*' -and (Get-Tip 'tipo') -eq '') 'explanation when hovering the HDR column'
    Check ($Ca::Excluded.Count -eq 1) 'still excluded after reopening'
    $menu = Get-F 'dirMenu'; $ev = New-Object ComponentModel.CancelEventArgs
    [void][Windows.Forms.ToolStripDropDown].GetMethod('OnOpening', $fl).Invoke($menu, [object[]]@($ev.PSObject.BaseObject))
    Check (-not $ev.Cancel -and $menu.Items[3].DropDownItems.Count -eq 1) 'menu with the excluded folder'
    Test-It 'included again: movies are back, the new one too' { Call 'Include' @($Ca::Excluded[0]) } ($closed + '\B\extra\x.mkv' + '\B\extra\y.mkv')
    $lv = Get-F 'lv'; $find = Get-F 'txtFind'; $all = $lv.Items.Count
    $find.Text = 'NAME  other'
    Check ($lv.Items.Count -eq 1 -and (Get-F 'tree').Nodes[1].Text -match '^Movies +\(1\)$') 'search of two words in reverse order: one movie left'
    $find.Text = ''
    Check ($all -gt 1 -and $lv.Items.Count -eq $all) 'search cleared: all are back'
    Close-Win
    exit $script:fail
}

function Test-Pure {
    # language: default from the system, a saved choice wins
    Check ($Lg::Pick('', 'it') -and -not $Lg::Pick('', 'en') -and -not $Lg::Pick('', 'fr')) 'default language: Italian only on an Italian system'
    Check ($Lg::Pick('it', 'en') -and -not $Lg::Pick('en', 'it')) 'saved language wins over the system'
    Check (-not $Lg::It -and [MovieQualityChecker.Group]::All[0].Name -eq 'All files' -and $Ca::ALL -eq 'Whole index') 'saved English: group names and index entry in English'

    # cache.xml written by 0.5.0: Italian value in "last", no language
    $legacy = "Tutto l'indice"
    [IO.File]::WriteAllText($env:MQC_CACHE, "<cache v=`"1`" last=`"$legacy`" />")
    $Ca::Load()
    Check ($Ca::Roots.Count -eq 0 -and $Ca::Lang -eq '' -and $Lg::It -eq $Lg::Pick('', [NullString]::Value)) 'old index value is not taken as a folder'
    [IO.File]::WriteAllText($env:MQC_CACHE, "<cache v=`"1`" last=`"$legacy`" lang=`"en`"><root p=`"$Dir\old`" /></cache>")
    $Ca::Load(); $Ca::Save()
    Check ($Ca::Roots.Count -eq 1 -and $Ca::Roots[0] -eq "$Dir\old" -and ([xml][IO.File]::ReadAllText($env:MQC_CACHE)).cache.last -eq $legacy) 'old cache.xml loads in English and keeps its value'

    # choices survive Save and Load
    $Ca::Lang = 'it'; $Ca::Advice = $false; $Ca::Save(); $Ca::Lang = ''; $Ca::Advice = $true; $Ca::Load()
    Check ($Ca::Lang -eq 'it' -and $Lg::It -and -not $Ca::Advice) "language and `"don't show again`" survive Save and Load"
    $Ca::Lang = 'en'; $Ca::Advice = $true; $Ca::Save(); $Ca::Load()
    Check (-not $Lg::It -and $Ca::Advice) 'back to English with the advice on'
    foreach ($root in @($Ca::Roots)) { $Ca::Remove($root) }

    $P = [MovieQualityChecker.Players]
    Check ($P::Advise($true, $false, 'C:\x\wmplayer.exe', $false) -and $P::Advise($true, $false, '', $false) -and $P::Advise($true, $false, [NullString]::Value, $false)) 'advice: 3D with an unknown or incapable player'
    Check (-not $P::Advise($false, $false, 'C:\x\wmplayer.exe', $false) -and -not $P::Advise($true, $true, '', $false)) 'no advice: no 3D, or MPC-BE installed'
    $advised = @('mpc-be64', 'mpc-be', 'MPC-HC64', 'mpc-hc', 'kodi', 'mpv', 'PotPlayerMini64', 'potplayermini' | Where-Object { $P::Advise($true, $false, "C:\x\$_.exe", $false) })
    Check ($advised.Count -eq 0) 'no advice with a capable default player'
    Check ($P::Advise($true, $false, 'C:\x\kodi.exe', $true) -and -not $P::Advise($true, $true, '', $true)) 'Blu-ray folder: advice only without MPC-BE'

    $fel = '<ffprobe><component><component_entry key="nlq_offset" value="512"/><component_entry key="vdr_in_max" value="1048576"/><component_entry key="linear_deadzone_slope" value="2048"/></component></ffprobe>'
    $mel = '<ffprobe><component nlq_offset="0" vdr_in_max="8388608" linear_deadzone_slope="0"/><component nlq_offset="0" vdr_in_max="8388608" linear_deadzone_slope="0"/></ffprobe>'
    $none = '<ffprobe><frames/></ffprobe>'
    $lit = '<ffprobe><side_datum key="max_content" value="403"/><side_datum key="max_average" value="263"/><side_datum key="max_luminance" value="10000000/10000"/></ffprobe>'
    Check ($Sc::Layer($fel) -eq 'FEL' -and $Sc::Layer($mel) -eq 'MEL' -and $Sc::Layer($none) -eq '') 'Layer: FEL, MEL, no fields'
    Check ($Sc::Light($lit) -eq '403/263/1000' -and $Sc::Light($fel) -eq '' -and $Sc::Light($none) -eq '') 'Light: values and no fields'
    $film = New-Object MovieQualityChecker.Film; $film.Dv = '7'; $film.El = 'FEL'; $film.Hdr = 'HDR10'
    Check ($film.HdrHelp -clike '*FEL:*' -and $film.HdrHelp -clike '*HDR10:*' -and $film.HdrHelp -cnotlike '*MEL:*') 'HdrHelp of a DV 7 FEL'

    New-Item -ItemType Directory "$Dir\hdr" | Out-Null
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -t 1 -c:v libx265 -pix_fmt yuv420p10le -x265-params "log-level=none:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=403,263" -c:a ac3 "$Dir\hdr\h.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: h.mkv' }
    $key = $Ca::KeyOf((Get-Item "$Dir\hdr\h.mkv"))
    $null = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($Ca::Get($key).Nits -eq '403/263/1000') "HDR10: brightness read ($($Ca::Get($key).Nits))"
    $track = $Ca::Get($key).Tracks[0]; $track.Kbps = 1234; $track.Measured = $true; $Ca::Save()
    $xml = [xml][IO.File]::ReadAllText($env:MQC_CACHE); foreach ($node in $xml.SelectNodes('//f[@n]')) { $node.RemoveAttribute('n') }; $xml.Save($env:MQC_CACHE)
    $Ca::Load()
    Check ($null -eq $Ca::Get($key).Nits) 'file in cache without n'
    $again = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($again[0].Nits -eq '403/263/1000' -and $again[0].Tracks[0].Kbps -eq 1234 -and $again[0].Tracks[0].Measured -and $Sc::Fresh -eq 0) "only the frame read again: the measured bitrate stays"
}

function Test-Drive {
    $drive = "$Dir\drive"; New-Item -ItemType Directory "$drive\film" | Out-Null
    New-Clip "$drive\film\one.mkv" 8; New-Clip "$drive\film\two.mkv" 9
    $used = [IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1) }
    $letter = 'W', 'V', 'U', 'T', 'Q', 'P' | Where-Object { $used -notcontains $_ } | Select-Object -First 1
    $script:R = "${letter}:"
    subst $R $drive
    if ($LASTEXITCODE) { throw "subst $R failed" }
    try {
        New-Win
        Test-It 'drive on' { Call 'AddToIndex' @([string[]]@("$R\"), $null, $false) } '\film\one.mkv', '\film\two.mkv'
        $null = Step-Win { $false } 2
        subst $R /D
        foreach ($z in 1, 2) { Call 'Note' @("$R\", 0); Call 'Note' @("$R\film\one.mkv", 0); $null = Step-Win { $false } 3 }
        Check ((Get-Names) -eq '\film\one.mkv \film\two.mkv' -and $Ca::Roots.Count -eq 1) "drive off: the movies stay in the list"
        [IO.File]::Move("$drive\film\one.mkv", "$drive\one.mkv")
        subst $R $drive
        Test-It 'drive back on, with a file moved meanwhile' { Call 'Note' @("$R\", 0) } '\film\two.mkv', '\one.mkv'
        Close-Win
    } finally { if (Test-Path "$R\") { subst $R /D } }
}

function Test-Watch {
    foreach ($d in 'A\sub', 'B', 'C', 'D', 'Disc\BDMV\STREAM', 'clip') { New-Item -ItemType Directory "$R\$d" -Force | Out-Null }
    New-Clip "$R\A\one.mkv" 1; New-Clip "$R\A\sub\two.mkv" 2; New-Clip "$R\C\single.mkv" 3; New-Clip "$R\clip\c4.mkv" 4
    New-Clip "$R\clip\c5.mkv" 5; New-Clip "$R\D\six.mkv" 6; New-Clip "$R\C\seven.mkv" 7; New-Clip "$R\Disc\BDMV\STREAM\00000.m2ts" 2 'mpegts'

    New-Win
    Test-It 'first scan' { Call 'AddToIndex' @([string[]]@("$R\A", "$R\B", "$R\D", "$R\C\single.mkv", "$R\C\seven.mkv"), $null, $false) } '\A\sub\two.mkv', '\A\one.mkv', '\C\seven.mkv', '\C\single.mkv', '\D\six.mkv'
    $null = Step-Win { $false } 2
    Test-It 'moved from A to B' { [IO.File]::Move("$R\A\one.mkv", "$R\B\one.mkv") } '\A\sub\two.mkv', '\B\one.mkv', '\C\seven.mkv', '\C\single.mkv', '\D\six.mkv'
    Test-It 'renamed' { [IO.File]::Move("$R\B\one.mkv", "$R\B\other name.mkv") } '\A\sub\two.mkv', '\B\other name.mkv', '\C\seven.mkv', '\C\single.mkv', '\D\six.mkv'
    Test-It 'added, whole disc, folder renamed' { Copy-Item "$R\clip\c4.mkv" "$R\B\four.mkv"; [IO.Directory]::Move("$R\Disc", "$R\B\Disc"); [IO.Directory]::Move("$R\A\sub", "$R\A\sub2") } '\A\sub2\two.mkv', '\B\other name.mkv', '\B\Disc', '\B\four.mkv', '\C\seven.mkv', '\C\single.mkv', '\D\six.mkv'
    Test-It 'single file renamed: stays in the index' { [IO.File]::Move("$R\C\single.mkv", "$R\C\new.mkv") } '\A\sub2\two.mkv', '\B\other name.mkv', '\B\Disc', '\B\four.mkv', '\C\new.mkv', '\C\seven.mkv', '\D\six.mkv'
    Test-It 'single file then moved to B' { [IO.File]::Move("$R\C\new.mkv", "$R\B\new.mkv") } '\A\sub2\two.mkv', '\B\other name.mkv', '\B\Disc', '\B\new.mkv', '\B\four.mkv', '\C\seven.mkv', '\D\six.mkv'
    $base = '\A\sub2\two.mkv', '\B\other name.mkv', '\B\Disc', '\B\new.mkv', '\D\six.mkv'
    Test-It 'deleted' { [IO.File]::Delete("$R\B\four.mkv"); [IO.File]::Delete("$R\C\seven.mkv") } $base

    $bytes = [IO.File]::ReadAllBytes("$R\clip\c5.mkv"); $half = [int]($bytes.Length / 2)
    $h = New-Object IO.FileStream("$R\B\copying.mkv", 'Create', 'ReadWrite', 'ReadWrite')
    $h.Write($bytes, 0, $half); $h.Flush(); $null = Step-Win { $false } 6
    Check ((Get-Names) -notlike '*copying*') 'file being written is not shown yet'
    $h.Write($bytes, $half, $bytes.Length - $half); $h.Close()
    $base += '\B\copying.mkv'
    Test-It 'writing finished' {} $base 30
    Test-It 'new subfolder' { New-Item -ItemType Directory "$R\B\extra" | Out-Null; Copy-Item "$R\clip\c4.mkv" "$R\B\extra\x.mkv" } ($base + '\B\extra\x.mkv')
    Test-It 'subfolder excluded: its movies disappear' { Call 'Exclude' @("$R\B\extra") } $base
    Copy-Item "$R\clip\c5.mkv" "$R\B\extra\y.mkv"; $null = Step-Win { $false } 6
    Check ((Get-Names) -eq (Join-Sorted $base)) 'new file in an excluded folder does not show up'
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -f lavfi -i sine -map 0 -map 1 -map 2 -t 10 -c:v mpeg4 -c:a ac3 -ac:a:0 2 -metadata:s:a:0 language=rus -metadata:s:a:1 language=fre "$R\C\lone.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: lone.mkv' }
    Test-It 'single file added' { Call 'AddToIndex' @([string[]]@("$R\C\lone.mkv"), $null, $false) } ($base + '\C\lone.mkv')
    $T.GetField('folder', $fl).SetValue($w, ''); Call 'Rebuild' @()
    $lv = Get-F 'lv'
    function Get-Cell($col) { ($lv.Items | Where-Object { $_.Tag.Name -eq 'lone.mkv' }).SubItems[$lv.Columns[$col].Index].Text }
    Call 'ToggleColumn' @('rus')
    Check (-not $lv.Columns.ContainsKey('rus') -and (Get-Cell 'altre') -like 'rus:*') 'Russian column removed: the track moves to Other languages'
    Call 'ToggleColumn' @('fra')
    Check ($lv.Columns.ContainsKey('fra') -and $lv.Columns['fra'].Text -eq 'French' -and (Get-Cell 'fra') -like 'DD*') 'French column added (code fre), English name'
    $lv.Columns['hdr'].DisplayIndex = 1; Call 'SaveOrder' @()
    $layout = ($Ca::Columns | ForEach-Object { $_.Key }) -join ' '
    Check ($layout -eq 'film hdr tipo ita eng fra altre video dim cartella') "columns reordered: $layout"
    Close-Win

    [IO.File]::Move("$R\C\lone.mkv", "$R\C\lone renamed.mkv")
    [IO.File]::Move("$R\A\sub2\two.mkv", "$R\A\sub2\new line.mkv")
    New-Item -ItemType Directory "$R\B\sub" | Out-Null; [IO.File]::Move("$R\B\other name.mkv", "$R\B\sub\other name.mkv")
    Remove-Item "$R\D" -Recurse -Force
    powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Dir $Dir
    $script:fail += $LASTEXITCODE
}

try {
    if ($Part -eq 1) { Test-Pure; Test-Drive } else { Test-Watch }
} finally {
    Remove-Item $Dir -Recurse -Force -ErrorAction SilentlyContinue
}
if ($script:fail) { Write-Host "Part ${Part}: $($script:fail) cases failed" } else { Write-Host "Part ${Part}: all PASS" }
exit $script:fail
