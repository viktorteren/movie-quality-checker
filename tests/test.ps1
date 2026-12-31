# Tests without showing the window: powershell -STA -File tests\test.ps1 [-Exe path] [-Part 1|2|3]
# Part 1: pure checks, language, player advice, deletion, drive off and on. Part 2: index watching and reopening.
# Part 3: incomplete files and speaker test scenes. No -Part runs all.
# Needs ffmpeg and ffprobe in PATH. Exits with 1 if a case fails. -Dir is only for the second process (app reopened).
param([string]$Exe = "$PSScriptRoot\..\dist\MovieQualityChecker.exe", [int]$Part = 0, [string]$Dir)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

if (-not $Dir -and $Part -eq 0) {
    $failed = 0
    foreach ($n in 1, 2, 3) { powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Part $n; $failed += $LASTEXITCODE }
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
$R = "$Dir\film"; $script:fail = 0; [MovieQualityChecker.MainForm]::CheckBars = $false   # it would keep in use the files that the tests move
[MovieQualityChecker.Group]::DemoUnder = 0   # the movies of the tests last a few seconds
$Sc::Player = 'mqc-no-player'   # a movie open on this PC must not change the result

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
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film hdr anno tipo video aspetto ita eng fra altre tracce durata dim cartella') 'same columns after reopening'
    Call 'ResetColumns' @()
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film anno tipo hdr video aspetto ita eng rus altre tracce durata dim cartella') 'reset columns'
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
    # quality order of the tracks, best first, with the choices of the options
    function Test-Order($name, $tracks) {
        $rank = foreach ($x in $tracks) { $q = $x.Split('|'); $k = New-Object MovieQualityChecker.Track; $k.Codec = $q[0]; $k.Profile = $q[1]; $k.Ch = [int]$q[2]; $k.Kbps = [int]$q[3]; $k.Rank }
        Check (($rank -join ' ') -eq (($rank | Sort-Object -Descending -Unique) -join ' ')) "order, $name"
    }
    $best = 'truehd|Dolby TrueHD + Dolby Atmos|8|3000', 'dts|DTS-HD MA + DTS:X|8|3900'; $plus = 'eac3|Dolby Digital Plus + Dolby Atmos|6|768'
    $loss = 'dts|DTS-HD MA|8|3600', 'flac||8|1500', 'dts|DTS-HD MA|6|2100'; $rest = 'eac3||8|1536', 'eac3||8|768', 'opus||8|167', 'dts|DTS|6|1509', 'ac3||6|640', 'flac||2|900', 'aac||2|256'
    Test-Order '3D audio first: DTS:X before Atmos in DD+, lossless 5.1 before lossy 7.1' ($best + $plus + $loss + $rest)
    $Ca::FidelityFirst = $true; $Ca::Save(); $Ca::FidelityFirst = $false; $Ca::Load()
    Test-Order 'fidelity first, kept by Save and Load: lossless surround before Atmos in DD+' ($best + $loss + $plus + $rest)
    $Ca::Has3D = $false; $Ca::Save(); $Ca::Has3D = $true; $Ca::Load()
    Test-Order 'no Atmos system: TrueHD Atmos is a lossless 7.1, Atmos in DD+ a lossy 5.1' ($best[0], 'dts|DTS-HD MA + DTS:X|8|3900' + 'flac||8|1500', 'truehd|Dolby TrueHD + Dolby Atmos|6|3000', 'flac||6|900', 'eac3||8|768', 'dts|DTS|6|1509' + $plus + 'ac3||6|640', 'flac||2|900')
    $k = New-Object MovieQualityChecker.Track; $k.Codec = 'eac3'; $k.Profile = 'Dolby Digital Plus + Dolby Atmos'; $k.Ch = 6; $plain = New-Object MovieQualityChecker.Track; $plain.Codec = 'flac'; $plain.Ch = 8
    Check ($k.QualityHelp -like '*without Atmos it becomes a lossy 5.1*' -and $plain.QualityHelp -notlike '*without*') 'explanation: what Atmos becomes on a system without it'
    $Ca::Has3D = $true; $Ca::FidelityFirst = $false; $Ca::Save()
    $a = New-Object MovieQualityChecker.Track; $a.Codec = 'truehd'; $a.Ch = 8; $a.Kbps = 5000; $b = New-Object MovieQualityChecker.Track; $b.Codec = 'truehd'; $b.Ch = 8; $b.Kbps = 2500
    Check ($a.Rank -gt $b.Rank -and $a.Quality -eq 'lossless') 'order: with the same format the higher bitrate comes first, lossless tracks too'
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
    $Ca::Lang = 'it'; $Ca::Advice = $Ca::FindBars = $false; $Ca::InfoHeight = 320; $Ca::Save(); $Ca::Lang = ''; $Ca::Advice = $Ca::FindBars = $true; $Ca::InfoHeight = 150; $Ca::Load()
    Check ($Ca::Lang -eq 'it' -and $Lg::It -and -not $Ca::Advice -and -not $Ca::FindBars -and $Ca::InfoHeight -eq 320) "language, `"don't show again`" and details height survive Save and Load"
    $Ca::Lang = 'en'; $Ca::Advice = $Ca::FindBars = $true; $Ca::Save(); $Ca::Load()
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
    $rpu = { param($p, $nlq, $full) "<ffprobe><component vdr_rpu_profile=`"$p`" bl_video_full_range_flag=`"$full`" nlq_method_idc=`"$nlq`"/></ffprobe>" }
    Check ($Sc::Undeclared((& $rpu 1 -1 0), 'HDR10+') -eq '8.1 ?' -and $Sc::Undeclared((& $rpu 1 -1 0), 'HLG') -eq '8.4 ?' -and $Sc::Undeclared((& $rpu 1 0 0), 'HDR10') -eq '7 ?' -and $Sc::Undeclared((& $rpu 0 -1 1), '') -eq '5 ?' -and $Sc::Undeclared('<ffprobe/>', 'HDR10') -eq '?') 'undeclared Dolby Vision: profile worked out from the pictures'
    $onWin = { param($dv, $hdr = 'HDR10') $k = New-Object MovieQualityChecker.Film; $k.Dv = $dv; $k.Hdr = $hdr; $k }
    Check (@('5', '7', '8.1', '8.4', '8.6' | Where-Object { -not (& $onWin $_).DvOnWindows }).Count -eq 0 -and @('', '?', '8', '8.2', '10', '10.1', '8.1 ?', '7 ?' | Where-Object { (& $onWin $_).DvOnWindows }).Count -eq 0) 'Dolby Vision on Windows: profiles that Kodi can and cannot send'
    $k = & $onWin '8.6'; $k.Hdr = 'HDR10'; $right = & $onWin '8.1'; $right.Hdr = 'HDR10'
    Check ($k.HdrHelp.Contains('8.6') -and -not $right.HdrHelp.Contains('8.6')) 'Dolby Vision 8.6: explained as an 8.1 with the wrong label'
    Check ((& $onWin '').DvHelp -eq '' -and (& $onWin '10').DvHelp.Contains('HDR10') -and (& $onWin '8.1').DvMark -ne (& $onWin '8.1 ?').DvMark) 'Dolby Vision on Windows: mark and explanation'
    # A minimal MKV start: EBML, Segment, Tracks (audio, video), an empty element and the first cluster
    $mkv = { param([int]$room) [byte[]](0x1A, 0x45, 0xDF, 0xA3, 0x80, 0x18, 0x53, 0x80, 0x67, 0x01, 255, 255, 255, 255, 255, 255, 255, 0x16, 0x54, 0xAE, 0x6B, 0x90, 0xAE, 0x86, 0xD7, 0x81, 2, 0x83, 0x81, 2, 0xAE, 0x86, 0xD7, 0x81, 1, 0x83, 0x81, 1, 0xEC, (0x80 + $room)) + (New-Object byte[] $room) + [byte[]](0x1F, 0x43, 0xB6, 0x75, 0x80) }
    $De = [MovieQualityChecker.Declared]; $was = [byte[]](& $mkv 120); $now = $De::Declare($was, '8.1 ?'); $hex = [BitConverter]::ToString([byte[]]$now)
    Check ($now.Length -eq $was.Length -and $hex.EndsWith('1F-43-B6-75-80') -and $hex.Contains('41-E7-10-00-00-04-64-76-76-43-41-ED-10-00-00-18-01-00-10-35-10-00')) 'undeclared Dolby Vision: declaration added, nothing else moves'
    Check ($null -eq $De::Declare([byte[]](& $mkv 20), '8.1 ?') -and $null -eq $De::Declare($was, '?') -and $null -eq $De::Declare($now, '8.1 ?') -and $null -eq $De::Declare([byte[]]$was[0..30], '8.1 ?') -and $null -eq $De::Declare((New-Object byte[] 50), '8.1 ?')) 'undeclared Dolby Vision: no room, unknown profile, already declared, cut or foreign file'
    $grey = & $onWin '8.1 ?'; $grey.FullPath = 'C:\x\a.mkv'; $other = & $onWin '8.1 ?'; $other.FullPath = 'C:\x\a.mp4'; Check ($grey.DvAdded -and -not $other.DvAdded -and -not (& $onWin '8.1').DvAdded) 'undeclared Dolby Vision: only in MKV files'
    $two = [MovieQualityChecker.Track[]]@(1..2 | ForEach-Object { $k = New-Object MovieQualityChecker.Track; $k.Lang = @('', 'eng', 'ita')[$_]; $k.Codec = @('', 'truehd', 'ac3')[$_]; $k.Ch = @(0, 8, 6)[$_]; $k })
    $kodi = { param($more) '{"id":7,"result":{"audiostreams":[{"channels":8,"codec":"truehd_atmos","index":0,"language":"en","name":"English [Atmos]"},' + $more + '{"channels":6,"codec":"ac3","index":1,"language":"it","name":"Italian"}],"currentaudiostream":{"index":0}}}' }
    $Kl = [MovieQualityChecker.KodiLink]
    Check ($Kl::Pick((& $kodi ''), $two, $two[1]) -eq 1 -and $Kl::Pick((& $kodi '{"channels":6,"codec":"ac3","index":1,"language":"en","name":"core"},'), $two, $two[1]) -eq 2 -and $Kl::Pick('', $two, $two[1]) -eq -1) 'Kodi: number of the chosen audio track, also when Kodi lists more tracks'
    $load = $Ca.GetMethod('LoadColumns', [Reflection.BindingFlags]'Static,NonPublic'); $cols = { param($v, $names) $e = [Xml.Linq.XElement]::Parse("<cache $v>" + (-join ($names -split ' ' | ForEach-Object { "<col n=`"$_`" w=`"90`"/>" })) + '</cache>'); [void]$load.Invoke($null, @($e.PSObject.BaseObject)); ($Ca::Columns | ForEach-Object { $_.Key }) -join ' ' }
    $old = 'film tipo ita eng altre video hdr dim cartella'; $mine = 'film ita hdr tipo altre video dim cartella'; $before = $Ca::Columns
    Check ((& $cols '' $old) -eq 'film anno tipo hdr video aspetto ita eng altre tracce durata dim cartella' -and (& $cols 'hdr="1"' 'film tipo hdr ita eng altre video dim cartella') -eq 'film anno tipo hdr video aspetto ita eng altre tracce durata dim cartella' -and (& $cols 'hdr="5"' $old) -eq ('film anno' + $old.Substring(4)) -and (& $cols 'hdr="4"' $old) -eq 'film anno tipo ita eng altre video aspetto hdr dim cartella' -and (& $cols 'hdr="3"' $old) -eq 'film anno tipo ita eng altre tracce video aspetto hdr dim cartella' -and (& $cols 'hdr="2"' $old) -eq 'film anno tipo ita eng altre tracce video aspetto hdr durata dim cartella' -and (& $cols '' $mine) -eq 'film anno ita hdr tipo altre tracce video aspetto durata dim cartella') 'HDR and video columns moved once, duration, number of tracks and aspect ratio added once, never when the user chose the order'
    $F0 = [MovieQualityChecker.Film]; $names = 'Movie (1999) [2160p].mkv', 'Movie.2019.UHD.BluRay.2160p.mkv', '1917.2019.1080p.mkv', '1917.1080p.mkv', 'Blade Runner 2049.mkv', 'Blade.Runner.2049.2017.mkv', 'Wonder Woman 1984 (2020) x264.mkv', 'Clip 1920x1080.mkv', 'Movie [2001] remaster 2015.mkv', 'Movie.mkv'
    $years = ($names | ForEach-Object { $F0::YearIn($_) }) -join ' '; $y = New-Object $F0; $y.Name = 'Movie.mkv'; $y.FullPath = 'D:\Saga (1994)\Movie.mkv'; $from = @($y.Year); $y.Dated = '~2025'; $from += $y.Year; $y.Dated = '1993'; $from += $y.Year; $y.Dated = '~2001'; $y.FullPath = 'D:\Saga\Movie.mkv'; $from += $y.Year
    Check ($years -eq '1999 2019 2019 0 0 2017 2020 0 2001 0' -and "$from" -eq '1994 1994 1993 2001') "year: from the name, then the folder; one stated by the file wins: $years | $from"
    $imax = foreach ($x in 'a.IMAX.mkv|16:9|1920:804|DTS', 'a.mkv|16:9|1920:804|DTS', 'a.IMAX.mkv|16:9||DTS', 'a.IMAX.mkv|256:135||DTS', 'a.IMAX.mkv|1998:1080||DTS', 'a.IMAX.mkv|256:135|-|DTS', 'climax.mkv|256:135||DTS', 'a.mkv|1920:804||DTS-HD MA + DTS:X IMAX', 'a.mkv|16:9||DTS-HD MA + DTS:X') { $q = $x.Split('|'); $k = New-Object MovieQualityChecker.Film; $k.Name = $q[0]; $k.Shape = $q[1]; if ($q[2] -ne '-') { $k.Mostly = $q[2] }; $t = New-Object MovieQualityChecker.Track; $t.Profile = $q[3]; $k.Tracks = New-Object Collections.Generic.List[MovieQualityChecker.Track]; $k.Tracks.Add($t); $k.Imax }
    Check (($imax -join '|') -eq 'IMAX|||IMAX||||IMAX Enhanced|') "IMAX only with proof: $($imax -join '|')"
    $shape = { param($s) $f = New-Object MovieQualityChecker.Film; $f.Shape = $s; $f.RatioLabel.Replace(',', '.') }; $shapes = ($null, '', '3840:2160', '1920:800', '1920:804', '768:576' | ForEach-Object { & $shape $_ }) -join '|'; Check ($shapes -eq '-|-|1.78 (16:9)|2.40 (12:5)|2.39 (1920:804)|1.33 (4:3)') "aspect ratio: $shapes"
    $f = New-Object MovieQualityChecker.Film; $f.Shape = '16:9'; $f.Key = 'k'; $f.Seconds = 60; $marks = @("$($f.BarsUnknown) $($f.BarsDue)"); $f.Gaps = 'x'; $marks += "$($f.BarsUnknown) $($f.BarsDue)"; $f.Real = ''; $marks += "$($f.BarsUnknown) $($f.BarsDue)"; Check (($marks -join '|') -eq 'True True|True False|False False') "black bars not checked, whole and incomplete file, then checked: $($marks -join ' | ')"
    $Ca::Columns = $before
    $quiet = [BitConverter]::ToString([byte[]]$De::Silent($was)); $sound = [BitConverter]::ToString($was)
    Check ($quiet -eq $sound.Replace('83-81-02', '83-81-20') -and $quiet -ne $sound -and $null -eq $De::Silent((New-Object byte[] 50))) 'MIX with Kodi: only the audio tracks are hidden'
    $Kd = [MovieQualityChecker.KodiDriver]
    Check ([Math]::Abs($Kd::Time('{"id":3,"result":{"speed":1,"time":{"hours":1,"milliseconds":250,"minutes":2,"seconds":3}}}') - 3723.25) -lt 1e-9 -and $Kd::Time('{"error":{"code":-32100}}') -eq -1) 'MIX with Kodi: position read'
    # a Kodi that starts slowly: nothing plays at first, then it takes one jump
    Add-Type 'using System; using System.Net; using System.Net.Sockets; using System.Text; using System.Text.RegularExpressions; using System.Threading; public static class FakeKodi { public static int Seeks; static double at, since; static int asked; static double Now { get { return Environment.TickCount / 1000.0; } } public static int Start() { TcpListener t = new TcpListener(IPAddress.Loopback, 0); t.Start(); new Thread(() => { while (true) { using (TcpClient c = t.AcceptTcpClient()) try { NetworkStream n = c.GetStream(); byte[] b = new byte[9999]; int k; while ((k = n.Read(b, 0, b.Length)) > 0) { string q = Encoding.UTF8.GetString(b, 0, k), r = "{}"; if (q.Contains("GetActivePlayers")) { if (++asked == 3) since = Now; r = asked < 3 ? "[]" : "[{\"playerid\":1}]"; } else if (q.Contains("Player.Seek")) { Seeks++; Func<string, int> v = x => int.Parse(Regex.Match(q, "\"" + x + "\":(\\d+)").Groups[1].Value); at = v("hours") * 3600 + v("minutes") * 60 + v("seconds"); since = Now; } else { int s = (int)(at + Now - since); r = "{\"speed\":1,\"time\":{\"hours\":" + s / 3600 + ",\"milliseconds\":0,\"minutes\":" + s / 60 % 60 + ",\"seconds\":" + s % 60 + "}}"; } byte[] o = Encoding.UTF8.GetBytes("{" + Regex.Match(q, "\"id\":\\d+").Value + ",\"jsonrpc\":\"2.0\",\"result\":" + r + "}"); n.Write(o, 0, o.Length); } } catch (Exception) { } } }) { IsBackground = true }.Start(); return ((IPEndPoint)t.LocalEndpoint).Port; } }'
    $port = [FakeKodi]::Start()
    Check ($Kd::Seek($port, 4325, 15) -and [FakeKodi]::Seeks -eq 1 -and -not $Kd::Seek(1, 10, 1)) "Kodi: opened at a given second, asked once ($([FakeKodi]::Seeks))"
    [IO.File]::WriteAllText("$Dir\gui.xml", '<settings version="2"><setting id="audiooutput.audiodevice">DIRECTSOUND:default</setting><setting id="audiooutput.guisoundmode">0</setting><setting id="other">changed</setting></settings>')
    [IO.File]::WriteAllText("$Dir\kodi-restore.xml", "<restore file=`"$Dir\gui.xml`"><setting id=`"audiooutput.audiodevice`">WASAPI:mine</setting></restore>"); $Kd::Restore(); $gui = [IO.File]::ReadAllText("$Dir\gui.xml")
    Check ($gui.Contains('WASAPI:mine') -and -not $gui.Contains('guisoundmode') -and $gui.Contains('changed') -and -not (Test-Path "$Dir\kodi-restore.xml")) 'MIX with Kodi: the sound settings are put back, the others stay'
    $Mx = [MovieQualityChecker.Mix]; function New-Track($l, $c, $n, $p = '') { $k = New-Object MovieQualityChecker.Track; $k.Lang = $l; $k.Codec = $c; $k.Ch = $n; $k.Profile = $p; $k }
    $atmos = New-Track eng truehd 8 'Dolby TrueHD + Dolby Atmos'; $list = [MovieQualityChecker.Track[]]@($atmos, (New-Track ita ac3 6), (New-Track ita eac3 6), (New-Track fra aac 2), (New-Track ger ac3 6), (New-Track ger truehd 8 'Dolby TrueHD + Dolby Atmos'), (New-Track eng ac3 6))
    $dubs = @($Mx::Dubs($list)); Check ($Mx::Objects($list) -eq $atmos -and $dubs.Count -eq 1 -and $dubs[0].Lang -eq 'ita' -and $dubs[0].Codec -eq 'eac3') 'MIX: offered for the languages without their own Atmos, with their best track'
    Check (@($Mx::Dubs([MovieQualityChecker.Track[]]@((New-Track eng eac3 6 'Dolby Digital Plus + Dolby Atmos'), (New-Track ita ac3 6)))).Count -eq 0) 'MIX: not offered with Atmos in DD+'
    Check ($Mx::IsFront(1, 0) -and -not $Mx::IsFront(1, 0.5) -and -not $Mx::IsFront(0, 0)) 'MIX: only the sounds on the screen are replaced'
    $src = [Runtime.Serialization.FormatterServices]::GetUninitializedObject([MovieQualityChecker.MixSource]); $T0 = $src.GetType(); $T0.GetField('Pos').SetValue($src, [single[]]@(0, 1, 0, 0, 0, 0, 0, 0, 1)); $T0.GetField('Gain').SetValue($src, [single[]]@(1)); $src.Lfe = -1; $src.Used = 3   # objects: screen, behind, above
    $levels = foreach ($mode in 0..3) { (@(0, 2, 4, 7, 8, 9, 10) | ForEach-Object { $src.Level($mode, $_, 0) }) -join '' }; $extra = (0..3 | ForEach-Object { $src.Level($_, 24, 0) }) -join ''
    Check (($levels -join ' ') -eq '1111000 1111000 0000111 1100011' -and $extra -eq '0100') 'MIX: only the dubbed track, moved to the objects; the original sound is heard only in the other two'
    # tones in the dubbed left (440 Hz) and side (1500 Hz); in the original the first is on the screen, the second above on the left
    $src = New-Object MovieQualityChecker.MixSource('none.exe', 'none.exe', 'none.mkv', (New-Track ita ac3 6), (New-Track eng truehd 8), 0.0); $n = 14400; $all = [Reflection.BindingFlags]'Instance,NonPublic,Public'; $null = Step-Win { $src.Error } 5
    for ($i = 0; $i -lt $n; $i++) { $a = [math]::Sin($i * 0.0576) * 0.3; $b = [math]::Sin($i * 0.19635) * 0.2; $src.Dub[0][$i] = $a; $src.Dub[6][$i] = $b; $src.Obj[0][$i] = $a / 2; $src.Obj[1][$i] = $b / 2 }
    for ($i = 0; $i -lt 30; $i++) { [single[]]@(-1, 1, 0, -1, 0, 1) | ForEach-Object { $k = $i * 48 } { $src.Pos[$k++] = $_ } }
    $src.Used = 2; $k0 = $src.GetType(); foreach ($x in 'dubEnd', 'objEnd') { $k0.GetField($x, $all).SetValue($src, [long]$n) }; $k0.GetMethod('Move', $all).Invoke($src, @())
    $error0 = $left = $up = $side = 0.0; for ($i = 4800; $i -lt 9600; $i++) { $m = $src.Moved; $error0 = [math]::Max($error0, [math]::Abs($m[0][$i] + $m[6][$i] + $m[8][$i] + $m[9][$i])); $left += [math]::Abs($src.Dub[0][$i] + $m[0][$i]) / 4800; $side += [math]::Abs($src.Dub[6][$i] + $m[6][$i]) / 4800; $up += [math]::Abs($m[9][$i]) / 4800 }
    Check ($src.End -gt 12000 -and $src.End -le $n -and $error0 -lt 1e-5 -and $left -gt 0.18 -and $side -lt 0.005 -and $up -gt 0.12) ('MIX: the side sound moves above, the front one stays, the sum does not change ({0:0.0000} {1:0.000} {2:0.000} {3:0.000})' -f $error0, $left, $side, $up)
    for ($i = 0; $i -lt 30; $i++) { $src.Gain[$i] = 4 }; $k0.GetField('movedEnd', $all).SetValue($src, [long]-1024); $k0.GetMethod('Move', $all).Invoke($src, @()); $loud = 0.0; for ($i = 9600; $i -lt 12000; $i++) { $loud += [math]::Abs($src.Moved[9][$i]) / 2400 }
    Check ($loud -gt 0.23 -and $loud -lt 0.27) ('MIX: a moved sound has the level of the original ({0:0.000})' -f $loud); $src.Dispose()
    $rnd = New-Object Random 7; $one = New-Object 'float[]' 60000; $two = New-Object 'float[]' 60000; for ($i = 0; $i -lt 60000; $i++) { $one[$i] = $rnd.NextDouble() - 0.5; if ($i -ge 1563) { $two[$i] = $one[$i - 1563] / 3 } }
    $sharp = 0.0; Check ($Mx::Delay($one, $two, (New-Object 'double[]' 131072), 14400, [ref]$sharp) -eq 1563 -and $sharp -gt 12) 'MIX: delay between the two tracks found to the sample'
    Check ($Sc::Layer($fel) -eq 'FEL' -and $Sc::Layer($mel) -eq 'MEL' -and $Sc::Layer($none) -eq '') 'Layer: FEL, MEL, no fields'
    Check ($Sc::Light($lit) -eq '403/263/1000' -and $Sc::Light($fel) -eq '' -and $Sc::Light($none) -eq '') 'Light: values and no fields'
    $rank = foreach ($x in '7|FEL|HDR10', '7|MEL|HDR10', '8.1||HDR10', '5||', '8.4||HLG', '||HDR10+', '||HDR10', '||HLG', '||SDR') { $q = $x.Split('|'); $k = New-Object MovieQualityChecker.Film; $k.Dv = $q[0]; $k.El = $q[1]; $k.Hdr = $q[2]; $k.HdrRank }
    $k = New-Object MovieQualityChecker.Film; $k.Dv = '8.6'; $k.Hdr = 'HDR10+'
    Check (($rank -join ' ') -eq (($rank | Sort-Object -Descending -Unique) -join ' ') -and $k.HdrRank -eq $rank[2]) 'HDR order: DV 7 FEL, 7 MEL, 8.1 like 8.6, 5, 8.4, then the formats without Dolby Vision'
    $k.Dv = '8.2'; Check ($k.HdrRank -eq $rank[6]) 'HDR order: a Dolby Vision that does not work from Windows counts as HDR10'
    $k.Dv = '10.1'; Check ($k.HdrRank -lt $rank[4] -and $k.HdrRank -gt $rank[5]) 'HDR order: DV 10 after the other Dolby Vision profiles, before HDR10+'
    $fake = Join-Path $env:TEMP ("kodi10-" + [guid]::NewGuid() + ".exe"); $bytes = New-Object byte[] 0x1137b58
    [IO.File]::WriteAllBytes($fake, $bytes); $refuses = [MovieQualityChecker.Film]::KodiTakes10($fake); [MovieQualityChecker.Film]::KodiTakes10('') | Out-Null
    [byte[]](0x8D,0x41,0xF8,0xA9,0xFD,0xFF,0xFF,0xFF) | ForEach-Object { $j = 0x1137b50 } { $bytes[$j++] = $_ }; [IO.File]::WriteAllBytes($fake, $bytes)
    Check (-not $refuses -and [MovieQualityChecker.Film]::KodiTakes10($fake) -and -not [MovieQualityChecker.Film]::KodiTakes10('')) 'DV 10: recognises the Kodi that accepts it'; Remove-Item $fake
    $film = New-Object MovieQualityChecker.Film; $film.Dv = '7'; $film.El = 'FEL'; $film.Hdr = 'HDR10'
    Check ($film.HdrHelp -clike '*FEL:*' -and $film.HdrHelp -clike '*HDR10:*' -and $film.HdrHelp -cnotlike '*MEL:*') 'HdrHelp of a DV 7 FEL'

    New-Item -ItemType Directory "$Dir\hdr" | Out-Null
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -t 1 -vf setsar=4/3 -c:v libx265 -pix_fmt yuv420p10le -x265-params "log-level=none:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=403,263" -c:a ac3 "$Dir\hdr\h.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: h.mkv' }
    $key = $Ca::KeyOf((Get-Item "$Dir\hdr\h.mkv"))
    $null = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($Ca::Get($key).Nits -eq '403/263/1000') "HDR10: brightness read ($($Ca::Get($key).Nits))"
    $shape0 = $Ca::Get($key).Shape; $track = $Ca::Get($key).Tracks[0]; $track.Kbps = 1234; $track.Measured = $true; $Ca::Save()
    $xml = [xml][IO.File]::ReadAllText($env:MQC_CACHE); foreach ($node in $xml.SelectNodes('//f[@n]')) { $node.RemoveAttribute('n'); $node.RemoveAttribute('s'); $node.RemoveAttribute('a') }; $xml.Save($env:MQC_CACHE)
    $Ca::Load()
    Check ($null -eq $Ca::Get($key).Nits -and $Ca::Get($key).Seconds -eq 0 -and $null -eq $Ca::Get($key).Shape) 'file in cache without n, duration and aspect ratio'
    $again = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($again[0].Nits -eq '403/263/1000' -and $again[0].Tracks[0].Kbps -eq 1234 -and $again[0].Tracks[0].Measured -and $Sc::Fresh -eq 0 -and $Ca::Get($key).Seconds -gt 0 -and $Ca::Get($key).Shape -eq $shape0 -and $shape0 -eq '16:9') "only the frame, the duration ($($Ca::Get($key).Seconds) s) and the aspect ratio ($shape0, pixels not square) read again: the measured bitrate stays"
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

# Rename, on fake files: the files with the movie's name follow, nothing is overwritten, the data read stay
function Test-Rename {
    $M = [MovieQualityChecker.Mover]; $d = "$Dir\rename"; New-Item -ItemType Directory "$d\Disc\BDMV\STREAM" | Out-Null
    'Film.mkv', 'Film.ita.srt', 'Film.rus.mka', 'Film.Extended.mkv', 'Film.Extended.ita.srt', 'Taken.mkv', 'Clash.ita.srt', 'Disc\BDMV\STREAM\00001.m2ts' | ForEach-Object { [IO.File]::WriteAllText("$d\$_", $_) }
    $new = { param($n, $disc) $f = New-Object MovieQualityChecker.Film; $f.FullPath = "$d\$n"; $f.Name = $n; $f.IsDisc = $disc; $f.IsAudio = $n -like '*.mka'; $f.Tracks = New-Object 'Collections.Generic.List[MovieQualityChecker.Track]'; $f.Key = "$n|7|1"; $f }
    $film = & $new 'Film.mkv'; $film.Hdr = 'HDR10'; $film.Video = 1234; $Ca::Put($film.Key, $film); $sound = & $new 'Film.rus.mka'; $disc = & $new 'Disc' $true
    $all = New-Object 'Collections.Generic.List[MovieQualityChecker.Film]'; $film, $sound, $disc | ForEach-Object { $all.Add($_) }
    $go = { param($f, $n) $err = $null; try { $M::Rename($f, $all, $n, [ref]$err); "ok$($err.Count)" } catch { 'refused' } }
    $files = { (Get-ChildItem $d | Sort-Object Name | ForEach-Object Name) -join ' ' }; $was = & $files
    $no = '', '  ', 'a/b', 'a:b', 'end.', 'Taken', 'Clash' | ForEach-Object { & $go $film $_ }
    Check (($no | Sort-Object -Unique) -eq 'refused' -and (& $files) -ceq $was -and $film.Name -eq 'Film.mkv') 'rename: invalid or existing names are refused, nothing is touched'
    $open = [IO.File]::OpenRead("$d\Film.mkv"); try { $busy = & $go $film 'Other' } finally { $open.Close() }
    Check ($busy -eq 'refused' -and (& $files) -ceq $was) 'rename: a movie in use keeps its name, and so do its subtitles'
    $done = & $go $film ' New (2024) '
    Check ($done -eq 'ok0' -and (& $files) -ceq 'Clash.ita.srt Disc Film.Extended.ita.srt Film.Extended.mkv New (2024).ita.srt New (2024).mkv New (2024).rus.mka Taken.mkv') 'rename: subtitles and audio track follow, not the ones of another movie'
    Check ($film.FullPath -eq "$d\New (2024).mkv" -and $film.Key -eq 'New (2024).mkv|7|1' -and $Ca::Get($film.Key).Video -eq 1234 -and $sound.Name -eq 'New (2024).rus.mka') 'rename: the list and the data already read follow the new name'
    Check ((& $go $film 'NEW (2024)') -eq 'ok0' -and (& $files) -clike '*NEW (2024).ita.srt NEW (2024).mkv*') 'rename: only upper and lower case'
    Check ((& $go $disc 'Disc 2.0') -eq 'ok0' -and (Test-Path "$d\Disc 2.0\BDMV\STREAM\00001.m2ts") -and $disc.Name -eq 'Disc 2.0' -and $disc.Key -eq 'Disc|7|1') 'rename: a Blu-ray folder'
}
# Delete for good, on fake files in the temporary folder: only what was listed goes
function Test-Delete {
    $M = [MovieQualityChecker.Mover]; $d = "$Dir\delete"; New-Item -ItemType Directory "$d\Disc\BDMV\STREAM", "$d\Mixed\BDMV\STREAM", "$d\Mixed\Other" | Out-Null
    'Film.mkv', 'Film.ita.srt', 'Film.rus.mka', 'Film.Extended.mkv', 'Film.Extended.ita.srt', 'Filmed.srt', 'Two.mkv', 'Two.mp4', 'Two.srt',
        'Disc\BDMV\STREAM\00001.m2ts', 'Mixed\BDMV\STREAM\00001.m2ts', 'Mixed\Other\Another.mkv' | ForEach-Object { [IO.File]::WriteAllText("$d\$_", 'x') }
    function New-Film($n, $disc) { $f = New-Object MovieQualityChecker.Film; $f.FullPath = "$d\$n"; $f.Name = $n; $f.IsDisc = $disc; $f }
    function Remove-Films($films) {
        $list = New-Object 'Collections.Generic.List[MovieQualityChecker.Film]'; $films | ForEach-Object { $list.Add($_) }
        $plan = New-Object 'Collections.Generic.Dictionary[MovieQualityChecker.Film,Collections.Generic.List[string]]'
        foreach ($f in $list) { $plan.Add($f, $M::Side($f, $list)) }
        $err = $null; $script:gone = $M::Delete($plan, [Func[string, bool]] { $false }, [ref]$err); $script:err = $err
    }
    function Left { (Get-ChildItem $d -File | Sort-Object Name | ForEach-Object Name) -join ' ' }
    Remove-Films (New-Film 'Film.mkv')
    Check ((Left) -eq 'Film.Extended.ita.srt Film.Extended.mkv Filmed.srt Two.mkv Two.mp4 Two.srt' -and $gone.Count -eq 3 -and $err.Count -eq 0) 'delete: the movie, its subtitles and its audio track, not the ones of another movie'
    Remove-Films (New-Film 'Two.mkv')
    Check ((Left) -match 'Two\.mp4 Two\.srt$' -and $gone.Count -eq 1) 'delete: shared subtitles stay while the other version stays'
    [IO.File]::WriteAllText("$d\Two.mkv", 'x'); Remove-Films (New-Film 'Two.mkv'), (New-Film 'Two.mp4')
    Check ((Left) -notmatch 'Two' -and $err.Count -eq 0) 'delete: both versions selected, shared subtitles go too'
    Remove-Films (New-Film 'Disc' $true), (New-Film 'Mixed' $true)
    Check (-not (Test-Path "$d\Disc") -and (Test-Path "$d\Mixed\Other\Another.mkv") -and (Test-Path "$d\Mixed\BDMV\STREAM\00001.m2ts") -and $err.Count -eq 1) 'delete: a Blu-ray folder with other movies inside is refused'
    $open = [IO.File]::OpenRead("$d\Film.Extended.mkv"); try { Remove-Films (New-Film 'Film.Extended.mkv'), (New-Film 'Missing.mkv') } finally { $open.Close() }
    Check ((Left) -eq 'Film.Extended.ita.srt Film.Extended.mkv Filmed.srt' -and $gone.Count -eq 0 -and $err.Count -eq 2) 'delete: a movie in use stays with its subtitles, a missing one is reported'
    Check ([MovieQualityChecker.Updater]::Package([version]'1.2.3') -eq 'https://github.com/viktorteren/movie-quality-checker/releases/download/v1.2.3/MovieQualityChecker.exe') 'update: downloads the proposed version, not the latest one'
    $sparse = "$d\huge.mkv"; $h = [IO.File]::Create($sparse); $h.Close(); $room = $M::BinSize("$env:SystemDrive\")
    if ($room -gt 0 -and $room -lt 8TB) { $fits = $M::HasBin($sparse); fsutil sparse setflag $sparse | Out-Null; $h = [IO.File]::OpenWrite($sparse); $h.SetLength($room + 1); $h.Close(); Check ($fits -and -not $M::HasBin($sparse)) "delete: a movie larger than the Recycle Bin ($([int]($room / 1GB)) GB) would be deleted for good" }
    Remove-Item $sparse
    Check ($M::HasBin("$env:SystemDrive\x.mkv") -and -not $M::HasBin('\\server\share\x.mkv')) 'delete: Recycle Bin on the system drive, not on the network'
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
    Check ((Get-Cell 'aspetto') -match '^1[.,]33 \(4:3\)  \?$') "aspect ratio in the list: $(Get-Cell 'aspetto')"
    $lv.Columns['hdr'].DisplayIndex = 1; Call 'SaveOrder' @()
    $layout = ($Ca::Columns | ForEach-Object { $_.Key }) -join ' '
    Check ($layout -eq 'film hdr anno tipo video aspetto ita eng fra altre tracce durata dim cartella') "columns reordered: $layout"
    # language missing in the file: chosen from the context menu, kept when the file is read again and renamed
    $item = New-Object Windows.Forms.ToolStripMenuItem
    function Open-Menu($like) { foreach ($i in $lv.Items) { $i.Selected = $i.Tag.Name -like $like }; Call 'FillLanguageMenu' @($item.PSObject.BaseObject) }
    function Get-Langs($like) { ((Get-F 'films') | Where-Object { $_.Name -like $like } | Sort-Object Name | ForEach-Object { $_.Tracks | ForEach-Object { $_.Lang + $(if ($_.Set) { '!' }) } }) -join ' ' }
    Open-Menu 'lone.mkv'; Check (-not $item.Enabled) 'language: nothing to set when the file states it'
    Open-Menu 'new.mkv'; $names = ($item.DropDownItems | ForEach-Object Text) -join '|'
    Check ($item.Enabled -and $names -eq 'English|French|Italian|Russian||Another language...') "language menu: $names"
    $item.DropDownItems[1].PerformClick(); $w.GetType().GetMethod('ReadAgain', $fl).Invoke($w, @()); $null = Step-Win { -not (Get-F 'worker') }
    Check ((Get-Langs 'new.mkv') -eq 'fra!') 'language chosen: kept when the file is read again'
    [IO.File]::Move("$R\B\new.mkv", "$R\B\new2.mkv"); $null = Step-Win { (Get-Names) -like '*new2.mkv*' }
    Check ((Get-Langs 'new2.mkv') -eq 'fra!') 'language chosen: kept when the file is renamed'
    [IO.File]::Move("$R\B\new2.mkv", "$R\B\new.mkv"); $null = Step-Win { (Get-Names) -notlike '*new2.mkv*' }
    Open-Menu 'new.mkv'; $item.DropDownItems[$item.DropDownItems.Count - 1].PerformClick(); Check ((Get-Langs 'new.mkv') -eq '') 'language back to not stated'
    # the two commands that copy tracks, from the menu the user opens to their window
    $menu = Get-F 'menu'; $trim, $merge = 'Remove audio*', 'Merge two*' | ForEach-Object { $like = $_; $menu.Items | Where-Object { $_.Text -like $like } }
    function Get-Offer($names) { foreach ($i in $lv.Items) { $i.Selected = $names -contains $i.Tag.Name }; [void][Windows.Forms.ToolStripDropDown].GetMethod('OnOpening', $fl).Invoke($menu, [object[]]@((New-Object ComponentModel.CancelEventArgs).PSObject.BaseObject)); "$($trim.Enabled) $($merge.Enabled)" }
    $offers = (Get-Offer 'lone.mkv'), (Get-Offer 'new.mkv'), (Get-Offer 'lone.mkv', 'new.mkv'), (Get-Offer @()) -join '|'
    Check ($offers -eq 'True False|False False|True True|False False') "tracks: menu entries for one and for two movies: $offers"
    $script:seen = @(); $shut = New-Object Windows.Forms.Timer; $shut.Interval = 50; $shut.add_Tick({ foreach ($o in @([Windows.Forms.Application]::OpenForms)) { if ($o -is [MovieQualityChecker.TrackChoice] -and $o.Visible) { $script:seen += $o.Text; $o.Close() } } }); $shut.Start()
    foreach ($one in @(, @($trim, @('lone.mkv'))) + @(, @($merge, @('lone.mkv', 'new.mkv')))) {
        [Threading.SynchronizationContext]::SetSynchronizationContext((New-Object Windows.Forms.WindowsFormsSynchronizationContext)); [void](Get-Offer $one[1]); $n = $script:seen.Count; $one[0].PerformClick(); $null = Step-Win { $script:seen.Count -gt $n } 10
    }
    $shut.Dispose(); Check (($script:seen -join '|') -eq 'Remove audio tracks|Merge two versions') "tracks: the menu entries open their window: $($script:seen -join '|')"
    # queue: two movies chosen one after the other, the first replaced and the second kept; then the summary
    Add-Type 'using System; using System.Text; using System.Runtime.InteropServices; public static class Box { delegate bool P(IntPtr h, IntPtr l); [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint t, P p, IntPtr l); [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId(); [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n); [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n); [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, P p, IntPtr l); [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l); public static string Close() { return Answer(0); } public static string Answer(int id) { string t = null; EnumThreadWindows(GetCurrentThreadId(), (h, l) => { var s = new StringBuilder(99); GetClassName(h, s, 99); if (s.ToString() != "#32770") return true; t = ""; EnumChildWindows(h, (c, m) => { var x = new StringBuilder(2000); GetWindowText(c, x, 2000); if (x.Length > t.Length) t = x.ToString(); return true; }, IntPtr.Zero); PostMessage(h, id == 0 ? 0x10 : 0x111, (IntPtr)id, IntPtr.Zero); return false; }, IntPtr.Zero); return t; } }'
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -f lavfi -i sine -map 0 -map 1 -map 2 -t 10 -c:v mpeg4 -c:a ac3 -metadata:s:a:0 language=eng -metadata:s:a:1 language=fre "$R\C\queue.mkv"
    Call 'AddToIndex' @([string[]]@("$R\C\queue.mkv"), $null, $false); $null = Step-Win { (Get-Names) -like '*queue.mkv*' -and $null -eq (Get-F 'worker') }; $lv = Get-F 'lv'; $script:asked = @(); $script:end = $null
    $pick = New-Object Windows.Forms.Timer; $pick.Interval = 60; $pick.add_Tick({
        $c = [Windows.Forms.Application]::OpenForms | Where-Object { $_ -is [MovieQualityChecker.TrackChoice] -and $_.Visible -and -not $_.Tag }
        if ($c) { $c.Tag = 1; $c.List.SetItemChecked(0, $true); $c.List.SetItemChecked(1, $false); $c.Replace.Checked = $script:asked.Count -eq 0; $script:asked += $c.Text; $c.AcceptButton.PerformClick(); return }
        $b = [Box]::Close(); if ($b) { $script:end = $b } }); $pick.Start()
    [Threading.SynchronizationContext]::SetSynchronizationContext((New-Object Windows.Forms.WindowsFormsSynchronizationContext)); [void](Get-Offer 'lone.mkv', 'queue.mkv'); $trim.PerformClick(); $el = Step-Win { $script:end } 40; $pick.Dispose()
    $sounds = { param($n) @(& $pr -v error -select_streams a -show_entries stream=index -of csv=p=0 "$R\C\$n").Count }; $first = if ($script:end -match '(lone|queue)\.mkv\s+Replaced') { $Matches[1] }; $second = 'lone', 'queue' | Where-Object { $_ -ne $first }
    Check ($el -ge 0 -and ($script:asked -join '|') -eq 'Remove audio tracks  (1/2)|Remove audio tracks  (2/2)' -and $first -and (& $sounds "$first.mkv") -eq 1 -and (& $sounds "$second.mkv") -eq 2 -and (& $sounds "$second (fewer tracks).mkv") -eq 1 -and @(Get-ChildItem "$R\C" -Filter '*.part').Count -eq 0) "tracks: queue of two movies, one replaced and one kept (${el}s): $($script:end -replace '\s+', ' ')"
    $durations = Get-F 'lv' | ForEach-Object { $l = $_; $l.Items | ForEach-Object { $_.Tag.Name + '=' + $_.SubItems[$l.Columns['durata'].Index].Text + '/' + $_.SubItems[$l.Columns['tracce'].Index].Text } }; Check ($durations -contains 'queue.mkv=0:00:10/2' -and $durations -contains 'lone.mkv=0:00:10/1') "duration and number of tracks, one less after the removal: $($durations -join ' ')"
    $Ca::Remove("$R\C\queue.mkv"); Remove-Item "$R\C\queue*.mkv"
    # black bars from the menu: hidden, then shown again
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x136:rate=10 -f lavfi -i sine -vf pad=320:180:0:22 -g 5 -t 10 -c:v mpeg4 -c:a ac3 "$R\C\bars.mkv"; $size = (Get-Item "$R\C\bars.mkv").Length
    Call 'AddToIndex' @([string[]]@("$R\C\bars.mkv"), $null, $false); $null = Step-Win { (Get-Names) -like '*bars.mkv*' -and $null -eq (Get-F 'worker') }; $lv = Get-F 'lv'; $item = (Get-F 'menu').Items | Where-Object { $_.Text -like 'Black bars*' }
    function Get-Shape { ((Get-F 'lv').Items | Where-Object { $_.Tag.Name -eq 'bars.mkv' }).SubItems[(Get-F 'lv').Columns['aspetto'].Index].Text.Replace(',', '.') }
    $Os = [MovieQualityChecker.Os]; $disk = [IO.Path]::GetPathRoot("$R\C"); $ssd = $Os::OnSsd("$R\C"); Check (-not $Os::OnSsd('\\nas\films\a.mkv') -and -not $Os::OnSsd('relative.mkv') -and $Os::Drives.ContainsKey($disk)) "black bars: only an SSD is checked by itself (this drive: $ssd)"
    $shapes = @(Get-Shape); (Get-F 'films') | Where-Object { $_.Name -ne 'bars.mkv' } | ForEach-Object { $_.Real = $_.Mostly = '' }; [MovieQualityChecker.MainForm]::CheckBars = $true; $arrow = [string][char]0x2192; $script:sign = $false; $Os::Drives[$disk] = $false; $null = Step-Win { $false } 3; $shapes[0] = Get-Shape; $Os::Drives[$disk] = $true; $null = Step-Win { if ((Get-F 'lblBars').Text -like '*bars.mkv*%*' -and (Get-Shape) -like '* ...') { $script:sign = $true }; (Get-Shape) -like "*$arrow*" } 90; $shapes += Get-Shape
    # "Read the data again" looks for them too, also with the automatic check off
    $Ca::FindBars = $false; $found = { (Get-F 'lblStatus').Text -like 'bars.mkv*2?35*' }; $n0 = Step-Win { $null -eq (Get-F 'barsThread') }; [void](Get-Offer 'bars.mkv'); Call 'ReadAgain' @(); $n1 = Step-Win $found 60; (Get-F 'lblStatus').Text = ''; Call 'AskBars' @(); $n2 = Step-Win $found 60; $again = Get-Shape;
    (Get-F 'lblStatus').Text = ''; [void](Get-Offer 'bars.mkv'); Call 'AskBars' @(); $null = Step-Win { $null -ne (Get-F 'barsCopy') } 20; Call 'PauseBars' @(); $copy = Get-F 'barsCopy'; $wait = Step-Win $found 4; $line = (Get-F 'barsText').Text; $here = $null -ne $copy -and (Get-F 'barsCopy') -eq $copy; Call 'PauseBars' @(); $end = Step-Win $found 60
    Check ($here -and $wait -eq -1 -and $line -like 'Paused. Looking for black bars: bars.mkv*' -and $end -ge 0) "black bars: Pause holds the search, Resume ends it: $line ($end)"
    Call 'PauseBars' @(); Call 'AskBars' @(); $rows = $T.GetMethod('BarsRows', $fl).Invoke($w, @()); $line = (Get-F 'barsText').Text; Call 'CancelBars' @(); Check ($rows.Count -eq 1 -and $line -like 'Paused.*bars.mkv' -and (Get-F 'barsAsked').Count -eq 0 -and -not (Get-F 'barsPanel').Visible -and $T.GetMethod('BarsRows', $fl).Invoke($w, @()).Count -eq 0 -and (Get-Shape) -eq $again) "black bars: Cancel empties the queue and keeps what was known"

    $col = (Get-F 'lv').Columns['aspetto']; $left = (Get-F 'lv').Items[0].Bounds.Left; foreach ($h in (Get-F 'lv').Columns) { if ($h.DisplayIndex -lt $col.DisplayIndex) { $left += $h.Width } }; $over = $T.GetMethod('Over', $fl); $onIt = $over.Invoke($w, @('aspetto', [int]($left + 5))) -and -not $over.Invoke($w, @('aspetto', [int]($left - 5))) -and -not $over.Invoke($w, @('aspetto', [int]($left + $col.Width + 5))); $Ca::FindBars = $true; [MovieQualityChecker.MainForm]::CheckBars = $false
    Check ($script:sign -and $again -eq $shapes[1] -and $n1 -ge 0 -and $n2 -ge 0 -and $onIt) "black bars: progress shown, and checked again on request: $script:sign $n1 $n2 $onIt | $again | $((Get-F 'lblStatus').Text)"; $Ca::Save(); $kept = [IO.File]::ReadAllText($env:MQC_CACHE) -like '*r="320:136" m=""*'; $script:asked = @(); $yes = New-Object Windows.Forms.Timer; $yes.Interval = 60; $yes.add_Tick({ $b = [Box]::Answer(6); if ($b -and $b -ne $script:asked[-1]) { $script:asked += $b } }); $yes.Start()
    $film = ((Get-F 'lv').Items | Where-Object { $_.Tag.Name -eq 'bars.mkv' }).Tag; $film.Mostly = '400:136'; Call 'ShowShape' @($film.FullPath); $both = Get-Shape; $film.Mostly = ''; Call 'ShowShape' @($film.FullPath); Check ($both -eq '1.78 (16:9)  variable 2.94 / 2.35' -and (Get-Shape) -eq $shapes[1]) "a changing format is shown after the one of the file: $both"; $film.Gaps = 'x'; [void](Get-Offer 'bars.mkv'); $off = -not $item.Enabled -and -not $film.CanLookForBars -and $item.Text -like '*incomplete*'; $film.Gaps = ''; [void](Get-Offer 'bars.mkv'); Check ($off -and $item.Enabled -and $film.CanLookForBars) 'black bars: neither checked nor hidden in an incomplete file'
    foreach ($n in 1, 2) { [Threading.SynchronizationContext]::SetSynchronizationContext((New-Object Windows.Forms.WindowsFormsSynchronizationContext)); [void](Get-Offer 'bars.mkv'); $was = Get-Shape; $item.PerformClick(); $null = Step-Win { (Get-Shape) -ne $was -and $null -eq (Get-F 'copying') }; $shapes += Get-Shape }
    $yes.Dispose(); $script:asked | Where-Object { $_ -notmatch 'Black lines: 22 above, 22 below|Show them again' } | ForEach-Object { Write-Host "  asked: $_" }
    Check (($shapes -join '|') -eq '1.78 (16:9)  ?|1.78 (16:9)  -  2.35|2.35 (320:136)|1.78 (16:9)  -  2.35'.Replace('  -  ', "  $([char]0x2192)  ") -and $kept -and $script:asked.Count -eq 2 -and (Get-Item "$R\C\bars.mkv").Length -eq $size) "black bars marked by themselves, then hidden and shown from the menu: $($shapes -join ' | ')"
    # hidden in the file while the index still says they are to hide: the file is right
    $before = Get-Shape; [MovieQualityChecker.Bars]::Set("$R\C\bars.mkv", [int[]]@(0, 22, 0, 22)); $Sc::Headers.Clear(); Call 'StartQuiet' @($false); $null = Step-Win { $null -eq (Get-F 'worker') -and (Get-Shape) -ne $before } 20; $after = Get-Shape; $film = ((Get-F 'lv').Items | Where-Object { $_.Tag.Name -eq 'bars.mkv' }).Tag
    Check ($before -like "*$arrow*" -and $after -eq '2.35 (320:136)' -and $film.Real -eq '' -and $Ca::Get($film.Key).Shape -eq '320:136' -and $film.ShapeHelp -eq '') "black bars hidden in the file but not in the index: corrected by the next check: $before | $after"
    $cell = $T.GetMethod('Cell', $fl).Invoke($w, [object[]]@($film.PSObject.BaseObject, 'aspetto', (New-Object 'Collections.Generic.HashSet[string]').PSObject.BaseObject)); Check ($cell.Font.Name -eq (Get-F 'lv').Font.Name -and $cell.Font.Size -eq (Get-F 'lv').Font.Size) 'a cell replaced in the list keeps its font'
    $key = $film.Key; Call 'WriteYear' @($film.PSObject.BaseObject, 1987); $null = Step-Win { -not (Get-F 'moving') }; $row = (Get-F 'lv').Items | Where-Object { $_.Tag.Name -eq 'bars.mkv' }; $cell = $row.SubItems[(Get-F 'lv').Columns['anno'].Index].Text; Check ($cell -eq '1987' -and $row.Tag.Key -eq $key -and $Ca::Get($key).Dated -eq '1987' -and $Sc::DateIn("$R\C\bars.mkv", $pr) -eq '1987') "year written by hand: in the list, in the index and in the file: $cell"
    # a downloads folder: movies marked as incomplete, only basic data; checked when the mark goes
    $calm = { $null -eq (Get-F 'worker') }; $null = Step-Win $calm; New-Clip "$R\B\arriving.mkv" 2; Call 'MarkDownloads' @("$R\B"); $null = Step-Win { (& $calm) -and ((Get-F 'films') | Where-Object { $_.Name -eq 'arriving.mkv' -and $_.Tracks.Count }) }
    $new = (Get-F 'films') | Where-Object { $_.Name -eq 'arriving.mkv' }; $on = "$($new.Tracks.Count -gt 0) $($new.Seconds -gt 0) $($new.Incomplete) $($null -eq $new.Gaps) $($new.BarsDue) $($T.GetMethod('CanAnalyse', [Reflection.BindingFlags]'Static,Instance,NonPublic,Public').Invoke($w, [object[]]@($new.PSObject.BaseObject)))"; $Ca::Save(); $kept = [IO.File]::ReadAllText($env:MQC_CACHE).Contains('<down ')
    Call 'MarkDownloads' @("$R\B"); $null = Step-Win { (& $calm) -and ((Get-F 'films') | Where-Object { $_.Name -eq 'arriving.mkv' -and $_.Gaps -eq '' }) }; $new = (Get-F 'films') | Where-Object { $_.Name -eq 'arriving.mkv' }
    Check ($on -eq 'True True True True False False' -and $kept -and $Ca::Downloads.Count -eq 0 -and -not $new.Incomplete -and $new.Gaps -eq '') "downloads folder: basic data only, the rest when the mark goes: $on | $($new.Incomplete)"
    Remove-Item "$R\B\arriving.mkv"; $null = Step-Win { -not ((Get-F 'films') | Where-Object { $_.Name -eq 'arriving.mkv' }) }
    $Ca::Remove("$R\C\bars.mkv"); Remove-Item "$R\C\bars.mkv"
    # two moves asked while something else is running: they wait, then run one after the other
    New-Item -ItemType Directory "$R\C\to1", "$R\C\to2" | Out-Null; Copy-Item "$R\clip\c4.mkv" "$R\C\m1.mkv"; Copy-Item "$R\clip\c5.mkv" "$R\C\m2.mkv"; Call 'AddToIndex' @([string[]]@("$R\C\m1.mkv", "$R\C\m2.mkv"), $null, $false); $null = Step-Win { (Get-Names) -like '*m2.mkv*' -and $null -eq (Get-F 'worker') }
    $busy = $T.GetField('moving', $fl); $busy.SetValue($w, $true); Call 'QueueMove' @([string[]]@("$R\C\m1.mkv"), "$R\C\to1"); Call 'QueueMove' @([string[]]@("$R\C\m2.mkv"), "$R\C\to2"); $null = Step-Win { $false } 1; $wait = "$((Get-F 'moves').Count) $(Test-Path "$R\C\m1.mkv") $(Test-Path "$R\C\m2.mkv")"; $busy.SetValue($w, $false)
    $el = Step-Win { (Test-Path "$R\C\to2\m2.mkv") -and -not (Get-F 'relocating') }; $roots = @($Ca::Roots | Where-Object { $_ -like '*\to?\m?.mkv' }).Count
    Check ($wait -eq '2 True True' -and $el -ge 0 -and (Test-Path "$R\C\to1\m1.mkv") -and -not (Test-Path "$R\C\m1.mkv") -and $roots -eq 2 -and (Get-F 'leaving').Count -eq 0) "moves: they wait in the queue, then run one after the other and stay in the index (${el}s)"
    foreach ($x in 'to1\m1.mkv', 'to2\m2.mkv') { $Ca::Remove("$R\C\$x") }; Remove-Item "$R\C\to1", "$R\C\to2" -Recurse
    # the option for a system without Atmos, from the menu: twice, so the rest runs with the default
    $states = foreach ($n in 1, 2) { $options = $w.MainMenuStrip.Items[0]; [void][Windows.Forms.ToolStripDropDownItem].GetMethod('OnDropDownShow', $fl).Invoke($options, @([EventArgs]::Empty)); $had = @($options.DropDownItems | Where-Object { $_.Text -like 'My system plays*' }); "$($had[0].Checked) $($options.DropDownItems[1].Enabled)"; $had[0].PerformClick(); $Ca::Has3D }
    $lv = Get-F 'lv'; Check (($states -join '|') -eq 'True True|False|False False|True') "option: system without Atmos, on and off: $($states -join '|')"
    Open-Menu '*.mkv'; Check ($item.Text -match '\((\d+) files\)' -and [int]$Matches[1] -ge 4) "language of more files together: $($item.Text)"
    $all = $T.GetMethod('AllLanguages', ([Reflection.BindingFlags]'Static,NonPublic')).Invoke($null, @()); $code = { param($x) $T.GetMethod('LangCode', ([Reflection.BindingFlags]'Static,NonPublic')).Invoke($null, @($x, $all)) }
    Check ((& $code 'japanese') -eq 'jpn' -and (& $code 'GER') -eq 'deu' -and (& $code 'und') -eq '' -and (& $code 'nonsense') -eq '') "typed language: name or code, $($all.Count) known"
    Close-Win

    [IO.File]::Move("$R\C\lone.mkv", "$R\C\lone renamed.mkv")
    [IO.File]::Move("$R\A\sub2\two.mkv", "$R\A\sub2\new line.mkv")
    New-Item -ItemType Directory "$R\B\sub" | Out-Null; [IO.File]::Move("$R\B\other name.mkv", "$R\B\sub\other name.mkv")
    Remove-Item "$R\D" -Recurse -Force
    powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Dir $Dir
    $script:fail += $LASTEXITCODE
}

function Copy-Damaged($from, $to, [scriptblock]$damage) {
    Copy-Item $from $to
    $s = New-Object IO.FileStream($to, 'Open', 'ReadWrite')
    try { & $damage $s } finally { $s.Close() }
}
function Set-Zeros($s, $at, $count) { $s.Position = $at; $s.Write((New-Object byte[] $count), 0, $count) }

function Test-Gaps {
    $I = [MovieQualityChecker.Integrity]
    $d = (New-Item -ItemType Directory "$Dir\gaps").FullName; $src = (New-Item -ItemType Directory "$Dir\src").FullName
    ffmpeg -v error -y -f lavfi -i testsrc=size=320x240:rate=10 -f lavfi -i sine -t 30 -c:v rawvideo -pix_fmt yuv420p -c:a ac3 "$src\a.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: a.mkv' }
    ffmpeg -v error -y -f lavfi -i "testsrc=size=640x360:rate=30,noise=alls=100:allf=t" -t 10 -c:v mpeg4 -q:v 1 -movflags faststart "$src\a.mp4"
    if ($LASTEXITCODE) { throw 'ffmpeg: a.mp4' }
    foreach ($ext in 'mkv', 'mp4') {
        $a = "$src\a.$ext"; $len = (Get-Item $a).Length
        Check ($len -gt 20MB -and $I::Check($a, $null, 20MB) -eq '') "${ext}: intact file over 20 MB"
        Copy-Damaged $a "$d\middle.$ext" { param($s) Set-Zeros $s ([long]($s.Length * 0.4)) ([int]($s.Length * 0.2)) }
        $m = $I::Check("$d\middle.$ext", $null, 20MB); $pc = $I::Percent($m)
        Check ($m.Length -eq 50 -and $m[25] -eq '.' -and $m[0] -eq '#' -and $pc -ge 16 -and $pc -le 26) "${ext}: empty middle ($pc%)"
        Copy-Damaged $a "$d\short.$ext" { param($s) $s.SetLength([long]($s.Length * 0.73)) }
        $m = $I::Check("$d\short.$ext", $null, 20MB); $pc = $I::Percent($m)
        Check ($m.EndsWith('x') -and $pc -ge 24 -and $pc -le 30) "${ext}: truncated at 73% ($pc%)"
        Copy-Damaged $a "$d\stray.$ext" { param($s) Set-Zeros $s ([long][math]::Floor(($s.Length - 65536) * 20 / 63)) 65536 }
        Check ($I::Check("$d\stray.$ext", $null, 20MB) -eq '') "${ext}: one stray empty block is not a hole"
        Copy-Damaged $a "$d\tail.$ext" { param($s) Set-Zeros $s ($s.Length - 3MB) 3MB }
        $m = $I::Check("$d\tail.$ext", $null, 20MB)
        Check ($m.EndsWith('.') -and $m.StartsWith('#')) "${ext}: tail filled with zeros"
    }
    Check ($null -eq $I::Check("$d\short.mkv", [Func[bool]] { $true }, 20MB) -and $I::Check("$d\short.mkv", $null, 1GB) -eq '') 'stopped = not checked; small files are fine'

    $Sc::Player = (Get-Process -Id $PID).ProcessName; $busy = $Sc::Playing   # its title is not the one of an idle MPC-BE
    $Sc::Player = 'mqc-no-player'   # a movie open on this PC must not change the result
    Check ($busy -and -not $Sc::Playing) 'player: busy and absent are told apart'
    $scan = $Sc::Scan([string[]]@($d), $pr, 2, $null, $false, $false)
    $short = $scan | Where-Object { $_.Name -eq 'short.mkv' }; $stray = $scan | Where-Object { $_.Name -eq 'stray.mkv' }
    $list = [MovieQualityChecker.Group]::All | Where-Object { $_.Name -eq 'Incomplete or damaged' }
    Check ($short.Gaps.EndsWith('x') -and $stray.Gaps -eq '' -and $list.Match.Invoke($short) -and -not $list.Match.Invoke($stray) -and $list.Warn) 'scan: the file is checked and listed'
    $Sc::WriteCsv("$d\list.csv", $scan)
    $csv = Import-Csv "$d\list.csv" -Delimiter ';' -Encoding UTF8
    Check (($csv | Where-Object Movie -eq 'short.mkv').'Missing %' -match '^\d+$' -and ($csv | Where-Object Movie -eq 'stray.mkv').'Missing %' -eq '') 'CSV: missing percent'
    $rows = @(); foreach ($real in $null, '', '1920:804') { $f = New-Object MovieQualityChecker.Film; $f.FullPath = 'C:\x\a.mkv'; $f.Name = 'a "b"; c.mkv'; $f.Shape = '1920:1080'; $f.Seconds = 3723; $f.Hdr = 'HDR10'; $f.Dv = '7'; $f.El = 'FEL'; $f.Scenes = 'h4 r2 s3|r10:40 p600-90:200'; if ($null -ne $real) { $f.Real = $real }; $t1 = New-Object MovieQualityChecker.Track; $t1.Lang = 'ita'; $t1.Codec = 'eac3'; $t1.Profile = 'Atmos'; $t1.Ch = 6; $t1.Kbps = 768; $f.Tracks = New-Object Collections.Generic.List[MovieQualityChecker.Track]; $f.Tracks.Add($t1); $rows += $f }
    $rows[1].Mostly = '1920:804'; $Sc::WriteCsv("$d\new.csv", [MovieQualityChecker.Film[]]$rows); $new = @(Import-Csv "$d\new.csv" -Delimiter ';' -Encoding UTF8); $n0 = $new[0]
    $ratios = ($new | ForEach-Object { "$($_.'Aspect ratio') $($_.Format) $($_.'Black bars') $($_.'Real aspect ratio') $($_.'Real format') $($_.'Variable aspect ratio')".Replace(',', '.') }) -join '|'; $rest = "$($n0.Duration) $($n0.HDR) $($n0.'Dolby Vision') $($n0.'Dolby Vision layer') $($n0.'Audio tracks') / $($n0.Italian) / $($n0.'Italian, channels') / $($n0.'Italian, kbps') $($n0.'Italian, quality') / $($n0.'Speaker test: height') $($n0.'Speaker test: rear height') $($n0.'Speaker test: sides') $($n0.'Speaker test: rear') $($n0.'Speaker test: score') $($n0.'Speaker test: best moment') $($n0.'Speaker test: best moment, start')"
    Check ($n0.Movie -eq 'a "b"; c.mkv' -and $ratios -eq '1.78 16x9 ?   ?|1.78 16x9 no 1.78 16x9 2.39 / 1.78|1.78 16x9 yes 2.39 1920x804 ?' -and $rest -eq '1:02:03 HDR10 DV 7 FEL 1 / Atmos DD+ / 5.1 ch / 768 lossy / 4  3 2 27 200 0:10:00') "CSV: one value per column: $ratios | $rest"

    # cache: both new attributes survive, an index without them loads
    $f = New-Object MovieQualityChecker.Film; $f.Gaps = 'xx'; $f.Scenes = 'r2 s3|r10:40'
    $Ca::Put('k|1|1', $f); $Ca::Save(); $Ca::Load()
    Check ($Ca::Get('k|1|1').Gaps -eq 'xx' -and $Ca::Get('k|1|1').Scenes -eq 'r2 s3|r10:40') 'cache round trip of the map and the scenes'
    $f.Scenes = $null; $Ca::Put('k|1|1', $f)
    Check ($Ca::Get('k|1|1').Scenes -eq 'r2 s3|r10:40') 'a scan with older data does not drop the scenes'
    [IO.File]::WriteAllText($env:MQC_CACHE, '<cache v="1" last="" lang="en"><f k="old|1|1" b="0" h="SDR"><t l="eng" c="ac3" p="" n="" ch="6" g="false" x="false" b="640" /></f></cache>')
    $Ca::Load()
    Check ($null -ne $Ca::Get('old|1|1') -and $null -eq $Ca::Get('old|1|1').Gaps -and $null -eq $Ca::Get('old|1|1').Scenes) 'index written by 0.5.1 loads'
}

function Test-Tracks {
    $d = (New-Item -ItemType Directory "$Dir\tracks").FullName; $T = [MovieQualityChecker.TrackCopy]
    function Keep($numbers) { , [int[]]@($numbers) }
    function Hash-Audio($file, $stream) { ((ffmpeg -v error -nostdin -i $file -map "0:a:$stream" -c copy -f streamhash -) -join "`n") }
    function Refused([scriptblock]$what) { try { & $what; $false } catch [IO.IOException] { $true } catch [OperationCanceledException] { $true } }
    function Flags($file) { ((& $pr -v error -show_entries stream_disposition=default -of csv=p=0 $file | Where-Object { $_ }) -join ' ') }

    [IO.File]::WriteAllText("$d\one.srt", "1`n00:00:01,000 --> 00:00:03,000`none`n")
    [IO.File]::WriteAllText("$d\two.srt", "1`n00:00:02,000 --> 00:00:04,000`ntwo`n")
    [IO.File]::WriteAllText("$d\chapters.ffmeta", ";FFMETADATA1`n[CHAPTER]`nTIMEBASE=1/1000`nSTART=0`nEND=11000`ntitle=Chapter`n")
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine=frequency=300 -f lavfi -i sine=frequency=400 -f lavfi -i sine=frequency=500 -i "$d\one.srt" -i "$d\two.srt" -i "$d\chapters.ffmeta" -t 12 -map 0:v -map 1:a -map 2:a -map 3:a -map 4 -map 5 -map_metadata 6 -c:v mpeg4 -c:a ac3 -c:s srt -metadata:s:a:0 language=rus -metadata:s:a:0 title=Russian -metadata:s:a:1 language=eng -metadata:s:a:1 title=English -metadata:s:a:2 language=ita -metadata:s:a:2 title=Italian -disposition:v:0 default -disposition:a:0 default -disposition:s:0 0 -disposition:s:1 0 "$d\trim.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: trim.mkv' }
    $before = (Get-FileHash "$d\trim.mkv").Hash; $h0 = Hash-Audio "$d\trim.mkv" 0; $h2 = Hash-Audio "$d\trim.mkv" 2; $flags = Flags "$d\trim.mkv"
    $copy = New-Object MovieQualityChecker.TrackCopy('ffmpeg', $pr); $part = $copy.Trim("$d\trim.mkv", (Keep @(0, 2)), "$d\trimmed.mkv")
    Check ($part -eq "$d\trimmed.mkv.mqc.part" -and (Hash-Audio $part 0) -eq $h0 -and (Hash-Audio $part 1) -eq $h2 -and $flags -eq '1 1 0 0 0 0' -and (Flags $part) -eq '1 1 0 0 0' -and (Get-FileHash "$d\trim.mkv").Hash -eq $before) 'tracks: trim preserves the kept streams, flags and source'
    [IO.File]::WriteAllText("$d\exists.mkv", 'x')
    $exists = Refused { $copy.Trim("$d\trim.mkv", (Keep @(0)), "$d\exists.mkv") | Out-Null }
    $empty = Refused { $copy.Trim("$d\trim.mkv", (Keep @()), "$d\empty.mkv") | Out-Null }
    Copy-Item "$Dir\src\a.mkv" "$d\cut.mkv"; $cut = [IO.File]::Open("$d\cut.mkv", 'Open', 'ReadWrite'); try { $cut.SetLength([long]($cut.Length * .6)) } finally { $cut.Close() }
    $short = Refused { $copy.Trim("$d\cut.mkv", (Keep @(0)), "$d\cut-out.mkv") | Out-Null }
    Check ($exists -and $empty -and $short -and -not (Test-Path "$d\empty.mkv.mqc.part") -and -not (Test-Path "$d\cut-out.mkv.mqc.part")) 'tracks: trim refuses existing target, no audio and incomplete source'

    $noise = 'anoisesrc=color=white:sample_rate=48000:seed=17:d=90,volume=0.02+0.2*abs(sin(3.1*t+4*sin(0.53*t))*sin(1.7*t+5*sin(0.31*t))):eval=frame'
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i $noise -t 90 -c:v mpeg4 -q:v 8 -c:a flac -metadata:s:a:0 language=eng -disposition:v:0 default -disposition:a:0 default "$d\a.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: a.mkv' }
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i $noise -af adelay=1500 -t 90 -c:v mpeg4 -q:v 8 -c:a flac -metadata:s:a:0 language=ita -disposition:v:0 default -disposition:a:0 default "$d\b.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: b.mkv' }
    $shift = 0.0; $one = $copy.Merge("$d\a.mkv", (Keep @(0)), "$d\b.mkv", (Keep @(0)), $false, "$d\ab.mkv", [ref]$shift)
    $abFlags = Flags $one; $probe = & $pr -v error -select_streams a -show_entries stream_tags=language -of csv=p=0 $one
    Check ([math]::Abs($shift + 1.5) -le .03 -and @($probe).Count -eq 2 -and $probe[0] -eq 'eng' -and $probe[1] -eq 'ita' -and $abFlags -eq '1 1 0') 'tracks: B starts 1.5 seconds later, so its timestamps move -1.5 seconds'
    Check ([double](& $pr -v error -select_streams v -show_entries packet=pts_time -read_intervals '%+#1' -of csv=p=0 $one).Trim(',') -eq 0) 'tracks: the video still starts at zero'
    $shift = 0.0; $ba = $copy.Merge("$d\b.mkv", (Keep @(0)), "$d\a.mkv", (Keep @(0)), $false, "$d\ba.mkv", [ref]$shift)
    Check ([math]::Abs($shift - 1.5) -le .03 -and @(& $pr -v error -select_streams a -show_entries stream=index -of csv=p=0 $ba).Count -eq 2) 'tracks: reverse merge moves A forward 1.5 seconds'
    $other = $noise.Replace('seed=17', 'seed=31').Replace('3.1*t', '2.3*t').Replace('0.53', '0.81').Replace('1.7*t', '1.1*t'); ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i $other -t 90 -c:v mpeg4 -q:v 8 -c:a flac "$d\other.mkv"
    ffmpeg -v error -y -i "$d\a.mkv" -filter:a atempo=1.04 -c:v copy -c:a flac "$d\fast.mkv"
    $unrelated = Refused { $copy.Merge("$d\a.mkv", (Keep @(0)), "$d\other.mkv", (Keep @(0)), $false, "$d\bad.mkv", [ref]$shift) | Out-Null }
    $speed = Refused { $copy.Merge("$d\a.mkv", (Keep @(0)), "$d\fast.mkv", (Keep @(0)), $false, "$d\fast-out.mkv", [ref]$shift) | Out-Null }
    Check ($unrelated -and $speed -and -not (Test-Path "$d\bad.mkv.mqc.part") -and -not (Test-Path "$d\fast-out.mkv.mqc.part")) 'tracks: unrelated or differently paced files are refused'
    ffmpeg -v error -y -i "$d\a.mkv" -af "aselect='not(between(t,50,51))',asetpts=N/SR/TB" -c:v copy -c:a flac "$d\cutlater.mkv"
    $why = ''; try { [void]$copy.Merge("$d\a.mkv", (Keep @(0)), "$d\cutlater.mkv", (Keep @(0)), $false, "$d\later-out.mkv", [ref]$shift) } catch { $why = $_.Exception.InnerException.Message }
    Check ($why -match 'different cut' -and -not (Test-Path "$d\later-out.mkv.mqc.part")) 'tracks: same beginning but one second missing later is refused'

    $M = [MovieQualityChecker.Mover]; $nobin = [Func[string, bool]] { $false }; $o = "$d\old.mkv"; $n = "$d\old.mkv.mqc.part"; $left = { (Get-ChildItem $d -Filter 'old*' | Sort-Object Name | ForEach-Object { "$($_.Name)=$([IO.File]::ReadAllText($_.FullName))" }) -join ' ' }
    [IO.File]::WriteAllText($o, 'old'); $lost = Refused { $M::Swap($o, $n, $nobin) }; $was = & $left
    [IO.File]::WriteAllText($n, 'new'); $open = [IO.File]::OpenRead($o); try { $busy = Refused { $M::Swap($o, $n, $nobin) } } finally { $open.Close() }; $still = "$([IO.File]::ReadAllText($o)) $([IO.File]::ReadAllText($n))"
    Check ($lost -and $was -eq 'old.mkv=old' -and $busy -and $still -eq 'old new' -and @(Get-ChildItem $d -Filter 'old*').Count -eq 2) 'tracks: nothing is lost if the original cannot be replaced'
    $M::Swap($o, $n, $nobin); Check ((& $left) -eq 'old.mkv=new') 'tracks: the new file takes the place of the original'

    $C = [MovieQualityChecker.TrackChoice]; $film = { param($hdr, $kbps, $langs) $f = New-Object MovieQualityChecker.Film; $f.Name = 'x.mkv'; $f.FullPath = "$d\x.mkv"; $f.Hdr = $hdr; $f.Video = $kbps; $f.Seconds = 7200; $f.Size = 20GB; $f.Tracks = New-Object 'Collections.Generic.List[MovieQualityChecker.Track]'
        foreach ($l in $langs) { $x = New-Object MovieQualityChecker.Track; $x.Lang = $l.Split('+')[0]; $x.Codec = 'ac3'; $x.Kbps = 640; $x.Ch = 6; $x.Stream = $f.Tracks.Count; if ($l -like '*+') { $x.Profile = 'Dolby Atmos' }; $f.Tracks.Add($x) }; $f }
    $one = & $film 'HDR10' 9000 @('rus', 'jpn+', 'ita', '', 'eng'); $two = & $film 'SDR' 20000 @('fra')
    Check ("$($C::Defaults($one.Tracks, [string[]]('ita', 'eng')))" -eq 'False True True True True') 'tracks: proposes to keep the shown languages, those not stated and the Atmos track'
    Check ($C::Better($one, 1920 * 1080, $two, 3840 * 2160) -eq 1 -and $C::Better($one, 3840 * 1600, $two, 3840 * 2160) -eq 0 -and $C::Better($two, 100, (& $film 'SDR' 30000 @('fra')), 100) -eq 1) 'tracks: best video by resolution, then HDR, then bitrate'
    $w1 = New-Object MovieQualityChecker.TrackChoice([MovieQualityChecker.Film[]]@($one), [int[]]@(3840), [int[]]@(2160), [string[]]('ita', 'eng')); $w2 = New-Object MovieQualityChecker.TrackChoice([MovieQualityChecker.Film[]]($one, $two), [int[]](3840, 3840), [int[]](2160, 2160), [string[]]('ita', 'eng'))
    Check ("$($w1.Kept(0))" -eq '1 2 3 4' -and $w1.AcceptButton.Enabled -and "$($w2.Kept(0))|$($w2.Kept(1))|$($w2.Video)" -eq '0 1 2 3 4|0|0') 'tracks: windows with the right tracks ticked'
    0..4 | ForEach-Object { $w1.List.SetItemChecked($_, $true) }; $full = $w1.AcceptButton.Enabled; 0..4 | ForEach-Object { $w1.List.SetItemChecked($_, $false) }; Check (-not $full -and -not $w1.AcceptButton.Enabled) 'tracks: cannot create with nothing to remove or nothing to keep'
    $first = $w2.Where; $w2.Folder = $Dir; $name = $C::NewName("$d\a.mkv", 'merged', $w2.Folder); Check ($first -eq $d -and $w2.Where -eq $Dir -and $name -eq "$Dir\a (merged).mkv" -and $C::NewName("$d\a.mkv", 'merged') -eq "$d\a (merged).mkv") "tracks: the merged file goes next to the video or in the chosen folder"; $w1.Dispose(); $w2.Dispose()
    $W = [MovieQualityChecker.TrackWindow]; Check (((20, 80, 540, 2600, 4000 | ForEach-Object { $W::TimeLeft($_) }) -join '|') -eq 'less than a minute|about 1 minute|about 9 minutes|about 45 minutes|about 1 h 05 min') 'tracks: time left in words'
    $stopped = New-Object MovieQualityChecker.TrackCopy('ffmpeg', $pr); $later = New-Object Threading.CancellationTokenSource 200; [void]$later.Token.Register([Delegate]::CreateDelegate([Action], $stopped, 'Stop'))   # no script block: another thread cannot run it
    $cancelled = $false; try { $stopped.Align("$d\a.mkv", 0, "$d\b.mkv", 0, 90) | Out-Null } catch [OperationCanceledException] { $cancelled = $true }
    Check ($cancelled -and -not (Test-Path "$d\stop.mkv.mqc.part")) 'tracks: Stop cancels alignment without a partial file'

    # Blu-ray: a small disc made by hand, with the tables of a real one; its video is large enough for packet numbers of more than 17 bits
    $be = { param([long]$v, [int]$n) [byte[]]@(for ($i = $n - 1; $i -ge 0; $i--) { ($v -shr (8 * $i)) -band 255 }) }; $bd = "$d\disc"; foreach ($x in 'STREAM', 'CLIPINF', 'PLAYLIST', 'BACKUP\PLAYLIST') { [void](New-Item -ItemType Directory -Force "$bd\BDMV\$x") }
    ffmpeg -v error -y -f lavfi -i 'testsrc2=size=720x576:rate=10,noise=alls=100:allf=t' -f lavfi -i 'sine=300' -f lavfi -i 'sine=500' -f lavfi -i 'sine=700' -map 0 -map 1 -map 2 -map 3 -t 8 -c:v mpeg2video -q:v 1 -g 5 -c:a ac3 -b:a 640k -f mpegts -mpegts_m2ts_mode 1 "$bd\BDMV\STREAM\00001.m2ts"
    $m2 = "$bd\BDMV\STREAM\00001.m2ts"; $packets = (Get-Item $m2).Length / 192; $coarse = @(); $fine = @(); $lastC = ''
    foreach ($l in (& $pr -v error -select_streams v -show_entries packet=pts,pos,flags -of csv=p=0 $m2)) { $q = $l.Split(','); if ($q[2] -notlike 'K*') { continue }; $spn = [long][Math]::Floor([long]$q[1] / 192); $c = ([long]$q[0] -shr 19) -band 0x3FFF; if ("$c $($spn -shr 17)" -ne $lastC) { $coarse += (& $be (([long]($fine.Count / 4) -shl 14) -bor $c) 4) + (& $be $spn 4); $lastC = "$c $($spn -shr 17)" }; $fine += & $be (((([long]$q[0] -shr 9) -band 0x7FF) -shl 17) -bor ($spn -band 0x1FFFF)) 4 }
    $coding = { param($type, $lang) [byte[]](5, $type, 0x61) + [Text.Encoding]::ASCII.GetBytes($lang) }; $langs = 'eng', 'ita', 'rus'
    $seq = (& $be 0 4) + [byte[]](0, 1) + (& $be 0 4) + [byte[]](1, 0) + (& $be 0x1001 2) + (& $be 0 4) + (& $be 0 8); $seq[3] = $seq.Count - 4
    $prog = (& $be 0 4) + [byte[]](0, 1) + (& $be 0 4) + (& $be 0x100 2) + [byte[]](4, 0) + (& $be 0x1011 2) + (& $coding 2 'xxx'); 0..2 | ForEach-Object { $prog += (& $be (0x1100 + $_) 2) + (& $coding 0x81 $langs[$_]) }; $prog[3] = $prog.Count - 4
    $map = [byte[]](0, 1) + (& $be 0x1011 2) + (& $be ((1L -shl 34) -bor ([long]($coarse.Count / 8) -shl 18) -bor ($fine.Count / 4)) 6) + (& $be 14 4) + (& $be (4 + $coarse.Count) 4) + $coarse + $fine; $cpi = (& $be ($map.Count + 2) 4) + [byte[]](0, 1) + $map
    $info = (& $be 0x20 4) + [byte[]](0, 0, 1, 1) + (& $be 0 4) + (& $be 6000000 4) + (& $be $packets 4) + (& $be 0 16); $p1 = 40 + $info.Count; $p2 = $p1 + $seq.Count; $p3 = $p2 + $prog.Count; $p4 = $p3 + $cpi.Count
    [IO.File]::WriteAllBytes("$bd\BDMV\CLIPINF\00001.clpi", [byte[]]([Text.Encoding]::ASCII.GetBytes('HDMV0200') + (& $be $p1 4) + (& $be $p2 4) + (& $be $p3 4) + (& $be $p4 4) + (& $be 0 16) + $info + $seq + $prog + $cpi + (& $be 0 4)))
    $entry = { param($id, $type, $lang) [byte[]](9, 1) + (& $be $id 2) + (& $be 0 6) + (& $coding $type $lang) }   # tracks, then a second sound that goes with tracks 1 and 3
    $stn = [byte[]](0, 0, 1, 3, 0, 0, 1, 0, 0, 0) + (& $be 0 4) + (& $entry 0x1011 2 'xxx') + (& $entry 0x1100 0x81 'eng') + (& $entry 0x1101 0x81 'ita') + (& $entry 0x1102 0x81 'rus') + (& $entry 0x1A00 0xA1 'eng') + [byte[]](2, 0, 1, 3)
    $item = [Text.Encoding]::ASCII.GetBytes('00001M2TS') + (& $be 1 2) + [byte[]](0) + (& $be 0 4) + (& $be 360000 4) + (& $be 0 12) + (& $be $stn.Count 2) + $stn; $list = (& $be 0 2) + (& $be 1 2) + (& $be 0 2) + (& $be $item.Count 2) + $item
    $mpls = [byte[]]([Text.Encoding]::ASCII.GetBytes('MPLS0200') + (& $be 40 4) + (& $be (44 + $list.Count) 4) + (& $be 0 24) + (& $be $list.Count 4) + $list + (& $be 2 4) + [byte[]](0, 0)); foreach ($x in '', 'BACKUP\') { [IO.File]::WriteAllBytes("$bd\BDMV\${x}PLAYLIST\00001.mpls", $mpls) }; [IO.File]::WriteAllText("$bd\BDMV\index.bdmv", 'x')
    $num = { param($b, $p) [long]$b[$p] * 16777216 + $b[$p + 1] * 65536 + $b[$p + 2] * 256 + $b[$p + 3] }
    # each moment of the table must be a packet where a picture of that video starts
    $good = { param($root) $b = [IO.File]::ReadAllBytes("$root\BDMV\CLIPINF\00001.clpi"); $seen = New-Object 'Collections.Generic.List[long]'; [void](New-Object MovieQualityChecker.Disc+Clip($b, [int[]]@())).Moments([Func[long, long]] { param($v) $seen.Add($v); $v }); $h = [IO.File]::OpenRead("$root\BDMV\STREAM\00001.m2ts"); $k = New-Object byte[] 192; $n = 0; foreach ($v in $seen) { $h.Position = $v * 192; [void]$h.Read($k, 0, 192); if ($k[4] -eq 0x47 -and $k[5] -eq 0x50 -and $k[6] -eq 0x11) { $n++ } }; $long = $h.Length; $h.Dispose(); "$n/$($seen.Count) $((& $num $b 56) * 192 -eq $long) $($long % 6144)" }
    $read = { param($path) $fw = $fh = 0; [MovieQualityChecker.TrackCopy]::Read($path, $pr, [ref]$fw, [ref]$fh) }; $film = & $read $bd; $first = & $good $bd
    $made = $copy.Trim($film, (Keep @(0, 2)), "$d\disc (fewer)"); [IO.Directory]::Move($made, "$d\thin"); $thin = & $read "$d\thin"; $second = & $good "$d\thin"; $count = $first.Split('/')[0]
    Check ("$($film.Tracks.Lang) $($film.Tracks.Pid)" -eq 'eng ita rus 4352 4353 4354' -and "$($thin.Tracks.Lang) $($thin.Tracks.Pid)" -eq 'eng rus 4352 4354' -and $packets -gt 131072 -and [int]$count -ge 10 -and $first -like "$count/$count True*" -and $second -eq "$count/$count True 0") "blu-ray: track removed, every moment still found: $first | $second | $([int]$packets) packets"
    $same = { param($root, $pid0) (ffmpeg -v error -nostdin -copyts -i "$root\BDMV\STREAM\00001.m2ts" -map "0:i:$pid0" -c copy -f framemd5 -) -join "`n" }; Check ((& $same $bd 0x1011) -eq (& $same "$d\thin" 0x1011) -and (& $same $bd 0x1102) -eq (& $same "$d\thin" 0x1102)) 'blu-ray: picture and sound identical, times too'
    $b = [IO.File]::ReadAllBytes("$d\thin\BDMV\PLAYLIST\00001.mpls"); $s0 = 52 + 34 - 2; $links = $b[($s0 + 16 + 4 * 16)..($b.Count - 7)][-4..-1] -join ' '
    Check ($b.Count -eq $mpls.Count - 16 -and $b[$s0 + 5] -eq 2 -and (& $num $b 12) -eq (& $num $mpls 12) - 16 -and (& $num $b 40) -eq (& $num $mpls 40) - 16 -and $links -eq '2 0 1 2' -and [Convert]::ToBase64String($b) -eq [Convert]::ToBase64String([IO.File]::ReadAllBytes("$d\thin\BDMV\BACKUP\PLAYLIST\00001.mpls")) -and (Test-Path "$d\thin\BDMV\index.bdmv")) "blu-ray: playlist without the track, links renumbered: $links"
    $h = [IO.File]::OpenWrite($m2); $h.Position = 192 * 90000; $h.Write((New-Object byte[] 19200), 0, 19200); $h.Dispose(); $none = Refused { $copy.Trim($film, (Keep @()), "$d\no") }; Check ((Refused { $copy.Trim($film, (Keep @(0, 2)), "$d\hole") }) -and $none -and -not (Test-Path "$d\hole*") -and -not (Test-Path "$d\no*")) 'blu-ray: refuses a disc with a hole or no track left, and leaves nothing behind'
    [MovieQualityChecker.Mover]::Swap($bd, "$d\thin", [Func[string, bool]] { param($x) $false }); Check ((& $read $bd).Tracks.Count -eq 2 -and -not (Test-Path "$d\thin") -and -not (Test-Path "$bd.mqc.old")) 'blu-ray: the new folder takes the place of the original'; Remove-Item -Recurse -Force $bd

    # Year written in the header of an MKV: size, date, picture, sound and the other tags stay
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x180:rate=10 -f lavfi -i sine -t 5 -metadata title=Other -c:v mpeg4 -c:a ac3 "$d\year.mkv"; $yf = "$d\year.mkv"; $B0 = [MovieQualityChecker.Bars]; $all = { "$((ffmpeg -v error -nostdin -copyts -i $yf -map 0 -c copy -f framemd5 -) -join '|') $(& $pr -v error -show_entries format_tags=title -of csv=p=0 $yf) $((Get-Item $yf).Length) $((Get-Item $yf).LastWriteTimeUtc.Ticks)" }
    $was = & $all; $says = @($Sc::DateIn($yf, $pr)); foreach ($n in 1999, 2003) { $B0::Year($yf, $n, [Func[bool]] { $Sc::DateIn($yf, $pr) -eq "$n" }); $says += $Sc::DateIn($yf, $pr) }; $now = & $all
    $B0::Set($yf, [int[]]@(0, 22, 0, 22)); $crop = ($B0::Get($yf))[1]; $both = $Sc::DateIn($yf, $pr); $B0::Set($yf, [int[]]@(0, 0, 0, 0)); $B0::Year($yf, 0, [Func[bool]] { $true }); $says += "[$($Sc::DateIn($yf, $pr))]"
    $hash = (Get-FileHash $yf).Hash; $no = (Refused { $B0::Year($yf, 1999, [Func[bool]] { $false }) }) -and (Refused { $B0::Year($yf, 0, [Func[bool]] { $true }) }) -and (Get-FileHash $yf).Hash -eq $hash
    Check (($says -join ' ') -eq ' 1999 2003 []' -and $now -eq $was -and $crop -eq 22 -and $both -eq '2003' -and $no) "year: written in the file, changed and taken away, nothing else moves: $($says -join ' ') | $($now -eq $was) $crop $both $no"

    # Black bars: only the header changes, and it can be undone
    $Bar = [MovieQualityChecker.Bars]; $look = { param($f) $fw = $fh = 0; ([MovieQualityChecker.TrackCopy]::Read($f, $pr, [ref]$fw, [ref]$fh)).Shape }; $streams = { param($f) (ffmpeg -v error -nostdin -i $f -map 0 -c copy -f streamhash -) -join ' ' }
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x136:rate=10 -f lavfi -i sine -vf pad=320:180:0:22 -g 5 -t 20 -map 0 -map 1 -map 1 -c:v mpeg4 -c:a ac3 "$d\wide.mkv"
    ffmpeg -v error -y -i "$d\wide.mkv" -vf "drawbox=color=white:t=fill:enable='between(t,8,12)'" -g 5 -c:v mpeg4 -c:a copy "$d\imax.mkv"; ffmpeg -v error -y -i "$d\wide.mkv" -map 0:v -map 0:a:0 -c copy -aspect 4:3 "$d\dvd.mkv"
    $n1 = $n2 = 0; $cut = $copy.Measure("$d\wide.mkv", 320, 180, 20, [ref]$n1); $none = $copy.Measure("$d\imax.mkv", 320, 180, 20, [ref]$n2)
    Check ("$cut|$none|$n1 $n2" -eq '0 22 0 22|0 0 0 0|8 8') "black bars: found, and not when a scene fills the picture: $cut | $none | $n1 $n2"
    $real = { param($f) $fw = $fh = 0; $copy.Real([MovieQualityChecker.TrackCopy]::Read("$d\$f", $pr, [ref]$fw, [ref]$fh)) }; $marks = @('wide.mkv', 'imax.mkv' | ForEach-Object { & $real $_ })
    $var = @('wide.mkv', 'imax.mkv' | ForEach-Object { $fw = $fh = 0; $vf = [MovieQualityChecker.TrackCopy]::Read("$d\$_", $pr, [ref]$fw, [ref]$fh); $vf.Real = $copy.Real($vf); "$($vf.Mostly) $($vf.Changes)".Replace(',', '.') })
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x180:rate=2 -g 4 -t 1500 -c:v mpeg4 "$d\full.mkv"; $nf = 0; $all = $copy.Measure("$d\full.mkv", 320, 180, 1500, [ref]$nf)
    Check (($var -join '|') -eq ' |320:136 2.35 / 1.78' -and "$all" -eq '0 0 0 0' -and $null -eq $copy.Main -and $nf -eq 12) "black bars: a changing format is told from a fixed one, a full picture needs few points: $($var -join ' | ') | $nf"
    $wide = Get-Item "$d\wide.mkv"; $wide.LastWriteTimeUtc = '2024-01-02'; $size = $wide.Length; $sound = & $streams $wide.FullName; $seen = @(& $look $wide.FullName)
    $Bar::Set($wide.FullName, $cut); $seen += & $look $wide.FullName; $hidden = "$($Bar::Get($wide.FullName))"; $same = (& $streams $wide.FullName) -eq $sound; $fewer = $copy.Trim($wide.FullName, (Keep @(0)), "$d\fewer.mkv"); $kept = "$($Bar::Get($fewer)) $(& $look $fewer)"
    $Bar::Set($wide.FullName, [int[]](0, 0, 0, 0)); $seen += & $look $wide.FullName; $wide.Refresh()
    Check (($seen -join '|') -eq '320:180|320:136|320:180' -and $hidden -eq '0 22 0 22 320 180' -and $same -and (& $streams $wide.FullName) -eq $sound -and $wide.Length -eq $size -and $wide.LastWriteTimeUtc.Year -eq 2024) "black bars: hidden and shown again, same streams, size and date: $($seen -join ' | ')"
    # 25 minutes at 2.35 with a full logo at the start and one taller scene of 35 seconds
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x136:rate=2 -vf "pad=320:180:0:22,drawbox=y=10:h=160:color=gray:t=fill:enable='between(t,700,735)',drawbox=color=white:t=fill:enable='lt(t,20)'" -g 4 -t 1500 -c:v mpeg4 "$d\tall.mkv"; $n4 = 0; $tall = $copy.Measure("$d\tall.mkv", 320, 180, 1500, [ref]$n4); $main = "$($copy.Main)"; $n5 = 0; [void]$copy.Measure("$d\wide.mkv", 320, 180, 20, [ref]$n5)
    Check ("$tall|$main" -eq '0 10 0 10|0 22 0 22' -and $null -eq $copy.Main) "black bars: a movie that changes format is cut at its tallest scene: $tall | mostly $main | $n4 points"
    $low = Start-Process ping -ArgumentList '-n 5 127.0.0.1' -WindowStyle Hidden -PassThru; Check ([MovieQualityChecker.Os]::Background($low) -and $low.PriorityClass -eq 'Idle') "black bars: the check of the list has the lowest priority"
    ffmpeg -v error -y -f lavfi -i testsrc2=size=640x360:rate=25 -t 8 -c:v rawvideo -pix_fmt yuv420p "$d\heavy.mkv"; $far = [MovieQualityChecker.TrackCopy]::Far; [MovieQualityChecker.TrackCopy]::Far = 1MB; $n3 = 0
    try { $long = Refused { $copy.Errors("-v info -nostdin -re -i `"$d\heavy.mkv`" -f null -") } } finally { [MovieQualityChecker.TrackCopy]::Far = $far }; Check $long "black bars: a file that would be read whole is given up"
    Check (($marks -join '|') -eq '320:136|' -and $Bar::Rest('16:9', [int[]](0, 60, 0, 60), 720, 480) -eq '853:360') "black bars: real shape, nothing if a scene fills the picture: $($marks -join ' | ')"
    Check ($kept -eq '0 22 0 22 320 180 320:136') "black bars: a copy with fewer tracks keeps them hidden: $kept"
    $dvd = @(& $look "$d\dvd.mkv"); $Bar::Set("$d\dvd.mkv", $cut); $dvd += & $look "$d\dvd.mkv"; $Bar::Set("$d\dvd.mkv", [int[]](0, 0, 0, 0)); $dvd += & $look "$d\dvd.mkv"
    $held = [IO.File]::OpenRead($wide.FullName); try { $inUse = Refused { $Bar::Set($wide.FullName, $cut) } } finally { $held.Close() }; [IO.File]::WriteAllText("$d\text.mkv", 'not a movie'); $odd = Refused { $Bar::Set("$d\text.mkv", $cut) }
    Check ($dvd[0] -eq '4:3' -and $dvd[2] -eq '4:3' -and $dvd[1] -eq '240:136' -and $inUse -and $odd -and [IO.File]::ReadAllText("$d\text.mkv") -eq 'not a movie') "black bars: pixels not square ($($dvd -join ' | ')); a file in use or not MKV is refused"
}

function New-Series([int]$n, [double]$value, [int]$from = 0, [int]$to = -1) {
    $a = New-Object double[] $n
    if ($to -lt 0) { $to = $n }
    for ($i = $from; $i -lt $to; $i++) { $a[$i] = $value }
    , $a
}

function Test-Scenes {
    $S = [MovieQualityChecker.Speakers]
    $front = New-Series 300 0.1; $quiet = New-Series 300 0
    $r = $S::Rate($front, $quiet, (New-Series 300 0.05 100 130), $null, $null, $null)
    $sc = @($S::Scenes($r))
    Check ($r.StartsWith('r3 s1|') -and $sc.Count -eq 2 -and $sc[0].Zone -eq 'r' -and $sc[0].Start -eq 100 -and $sc[0].Percent -eq 33) "rear burst only: $r"
    $r = $S::Rate($front, $quiet, $quiet, (New-Series 300 0.044 200 215), $quiet, (New-Series 300 0.1))
    Check ($r.StartsWith('h2 b1 r1 s1|h200:44') -and $r -notlike '*b200*') "height burst only, not behind: $r"
    $r = $S::Rate($front, $quiet, $quiet, (New-Series 300 0.044 200 215), (New-Series 300 0.03 200 215), (New-Series 300 0.1))
    Check ($r.StartsWith('h2 b2 r1 s1|h200:44') -and $r -like '* b200:30*') "height burst behind: $r"
    $r = $S::Rate($quiet, $quiet, $quiet, $null, $null, $null)
    Check ($r -eq 'r1 s1|p0-300:0') "silence: $r"
    $r = $S::Rate($front, (New-Series 300 0.1), $null, $null, $null, $null)
    $sc = @($S::Scenes($r) | Where-Object { $_.Zone -ne 'p' }); $apart = $true
    for ($i = 1; $i -lt $sc.Count; $i++) { if ($sc[$i].Start - $sc[$i - 1].Start -lt 60) { $apart = $false } }
    Check ($r.StartsWith('s5|') -and $sc.Count -eq 5 -and $apart) "5.1: no rear, 5 scenes a minute apart: $r"
    $r = 'h4 r3 s5 nt|h1911:44 r2002:31 s310:52'
    Check ($S::Summary($r) -eq 'Height 4  Rear 3  Sides 5' -and $S::Points($r) -eq 235 -and @($S::Scenes($r)).Count -eq 3 -and @($S::Scenes($r))[1].Start -eq 2002) 'result string read back'
    $r = 'h4 b2 r3 s5|h1911:44 b1911:20 r2002:31'
    Check ($S::Summary($r) -eq 'Height 4  Rear height 2  Rear 3  Sides 5' -and $S::Points($r) -eq 148 -and @($S::Scenes($r))[1].Zone -eq 'b') 'rear height read back, not counted twice in the score'

    # speakers: 3 in front, then 2 behind. From front to back, across the front only, a sound that only starts, a slow one that counts for half
    $shift = foreach ($m in @(@(4, 0, 0, 0, 0), @(0, 0, 0, 4, 0)), @(@(4, 0, 0, 0, 0), @(0, 4, 0, 0, 0)), @(@(1, 0, 0, 0, 0), @(1, 0, 0, 4, 0)), @(@(0, 0, 0, 8, 0), @(0, 0, 0, 7, 1))) { $S::Shift([double[]]$m[0], [double[]]$m[1], 3) }
    Check ("$shift" -eq '4 0 0 4') "movement: energy that changes speaker: $shift"
    $r = $S::Rate($front, $quiet, $quiet, $null, $null, $null, (New-Series 300 0.05 100 110))
    Check ($r -eq 'r1 s1 m2|m100:50 p50-110:83' -and $S::Points($r) -eq 67 -and $S::Complete('h2 r1 m1|p0:5') -and $S::Complete('s1|p0:5') -and -not $S::Complete('s1|') -and -not $S::Complete('h2 b1 r1|p0:5') -and -not $S::Complete('s1 nt|p0:5')) "movement rated, and Atmos results without it are not complete: $r"

    # best moments: every part above the average of the movie, with its length, strongest first; the levels kept on disk give the same result
    $calm = New-Series 1200 0.1; $busy = New-Series 1200 0.05 200 260; for ($i = 600; $i -lt 780; $i++) { $busy[$i] = 0.1 }
    $r = $S::Rate($calm, (New-Series 1200 0), $busy, $null, $null, $null); $pk = $S::Peak($r); $all = @($S::Scenes($r) | Where-Object { $_.Zone -eq 'p' })
    $snd = New-Object MovieQualityChecker.Speakers+Sound; $snd.Front = $calm; $snd.Sides = New-Series 1200 0; $snd.Rear = $busy; $S::Keep('k|1|1', 2, $snd); $re = $S::Reload('k|1|1', 2)
    Check (($all | ForEach-Object { "$($_.Start)+$($_.Length):$($_.Percent)" }) -join ' ' -eq '575+230:250 190+80:167' -and $pk.Start -eq 575 -and $S::Rate($re.Front, $re.Sides, $re.Rear, $re.Up, $re.Back, $re.All, $re.Moved) -eq $r -and $null -eq $S::Reload('k|1|1', 3)) "best moments: $r"

    # channel k of the decoded audio is the k-th object id: LFE 3 ignored, bed 8 up, object 10 at its height, first in front and then behind
    $meta = '  - ID: 10', '    samplePos: 0', '    pos: [0, 1, 0.5]', '  - ID: 3', '    samplePos: 0', '  - ID: 8', '    samplePos: 0', '  - ID: 10', '    samplePos: 48000', '    pos: [0, -1, 1]'
    $ch = New-Object 'Collections.Generic.List[double[]]'; $ch.Add([double[]](9, 1, 2)); $ch.Add([double[]](9, 1, 2))
    $up = New-Object double[] 2; $back = New-Object double[] 2; $all = New-Object double[] 2
    $gone = New-Object double[] 2
    $S::Heights([string[]]$meta, $ch, 0, $up, $back, $all, $gone)
    Check ($all[0] -eq 3 -and $up[0] -eq 2 -and $up[1] -eq 3 -and $back[0] -eq 0 -and $back[1] -eq 2 -and $gone[0] -eq 0 -and $gone[1] -eq 2) "height, rear height and movement from the object metadata: $gone"
    $P = [MovieQualityChecker.Players]
    Check ($P::Args('C:\x\mpc-hc64.exe', 'D:\a b.mkv', 7) -eq '"D:\a b.mkv" /start 7000' -and $P::Args('C:\x\vlc.exe', 'D:\a.mkv', 7) -eq '--start-time=7 "D:\a.mkv"' -and $null -eq $P::Args('C:\x\wmplayer.exe', 'D:\a.mkv', 7)) 'player arguments to start at a second'

    # end to end on a 7.1 file: front always, rear only between 20 and 30 s
    $d = (New-Item -ItemType Directory "$Dir\surround").FullName
    $expr = "aevalsrc=0.2*sin(2*PI*440*t)|0|0|0|0.3*sin(2*PI*600*t)*between(t\,20\,30)|0.3*sin(2*PI*700*t)*between(t\,20\,30)|0|0:c=7.1:s=48000:d=60"
    ffmpeg -v error -y -f lavfi -i $expr -c:a flac "$d\rear.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: rear.mkv' }
    New-Win
    Call 'AddToIndex' @([string[]]@($d), $null, $false)
    $null = Step-Win { (Get-F 'films').Count -eq 1 -and $null -eq (Get-F 'worker') }
    $lv = Get-F 'lv'; $lv.Items[0].Selected = $true
    $before = @(Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter 'MovieQualityChecker-*').Count
    Call 'FindScenes' @()
    $el = Step-Win { $null -eq (Get-F 'analysis') } 40
    $film = (Get-F 'films') | Select-Object -First 1
    $rear = @($S::Scenes($film.Scenes) | Where-Object { $_.Zone -eq 'r' })
    Check ($el -ge 0 -and $rear.Count -eq 1 -and $rear[0].Start -eq 20) "7.1 file: rear scene at 20 s: $($film.Scenes) (${el}s)"
    $lv = Get-F 'lv'
    Check ($lv.Columns.ContainsKey('prova') -and $lv.Columns.ContainsKey('picco') -and (Get-F 'sceneList').Items.Count -ge 1 -and $lv.SelectedItems.Count -eq 1) 'column added and scenes listed for the selected movie'
    $rows = @((Get-F 'sceneList').Items | ForEach-Object { "$($_.SubItems[2].Text)/$($_.SubItems[3].Text)/$($_.SubItems[4].Text)" })
    Check ($rows[0] -match '^\d+:\d\d/\d+/$' -and @($rows | Where-Object { $_ -match '^//\d+%$' }).Count -ge 1 -and @($rows | Where-Object { $_ -match '/\d+/\d' }).Count -eq 0) "scene list: score and percent in their own column: $($rows -join ' | ')"
    # the player may start with another track: the rated one is named, with how to choose it only if there are others
    $texts = foreach ($n in 1, 2) { $T.GetMethod('RatedText', [Reflection.BindingFlags]'Static,NonPublic').Invoke($null, [object[]]@($film.PSObject.BaseObject)).Trim(); $film.Tracks.Add((New-Object MovieQualityChecker.Track)) }; $film.Tracks.RemoveRange(1, 2)
    Check ($texts[0] -match '^Rated track: \?, .*7\.1.*\.$' -and $texts[1] -like "$($texts[0]) Choose it in the player*" -and (Get-F 'sceneHead').Text -like "*$($texts[0])*" -and (Get-F 'txtInfo').Text.Contains('[rated for the scenes]')) "rated track named: $($texts -join ' | ')"
    # right click on a scene, without showing the menu; the exe itself stands for Kodi
    $list = Get-F 'sceneList'; $list.Items[0].Selected = $true; $CacheT = [MovieQualityChecker.Cache]; $ownKodi = $CacheT::Kodi
    $texts = foreach ($k in '', $Exe) { $CacheT::Kodi = $k; $ask = New-Object ComponentModel.CancelEventArgs $true; [Windows.Forms.ToolStripDropDown].GetMethod('OnOpening', [Reflection.BindingFlags]'Instance,NonPublic').Invoke($list.ContextMenuStrip, [object[]]@($ask.PSObject.BaseObject)) | Out-Null; "$($ask.Cancel): $(@($list.ContextMenuStrip.Items | ForEach-Object { $_.Text }) -join ',')" }
    $CacheT::Kodi = $ownKodi
    Check ($texts[0] -match '^False: [^,]+\)$' -and $texts[1] -match '^False: [^,]+\),,Kodi$') "right click on a scene: $($texts -join ' | ')"
    Check (@(Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter 'MovieQualityChecker-*').Count -eq $before) 'temporary folder deleted'

    # the queue stays open: movies added while one is being analysed, each only once
    foreach ($x in 61, 62) { ffmpeg -v error -y -f lavfi -i $expr.Replace('d=60', "d=$x") -c:a flac "$d\more$x.mkv" }
    Call 'AddToIndex' @([string[]]@($d), $null, $false)
    $null = Step-Win { (Get-F 'films').Count -eq 3 -and $null -eq (Get-F 'worker') }
    function Select-Only($like) { foreach ($i in $lv.Items) { $i.Selected = $i.Tag.Name -like $like } }
    function Get-Done { @((Get-F 'films') | Where-Object { $_.Name -like 'more*' -and $_.Scenes }).Count }
    Select-Only 'more61*'; Call 'FindScenes' @(); Select-Only 'more*'; Call 'FindScenes' @(); Call 'FindScenes' @()
    $waiting = (Get-F 'soundIndex') + (Get-F 'soundQueue').Count
    $el = Step-Win { $null -eq (Get-F 'analysis') } 40
    Check ($waiting -eq 2 -and $el -ge 0 -and (Get-Done) -eq 2 -and (Get-F 'soundDone') -eq 2) "queue: the second movie added while the first runs, once ($waiting, ${el}s)"
    Select-Only 'more*'; Call 'FindScenes' @(); Call 'StopAnalysis' @()
    $el = Step-Win { $null -eq (Get-F 'analysis') } 20
    Check ($el -ge 0 -and (Get-F 'soundQueue').Count -eq 0 -and (Get-F 'soundDone') -lt 2 -and -not (Get-F 'soundPanel').Visible) 'queue: Cancel stops the movie and empties the queue'
    Select-Only 'more62*'; Call 'FindScenes' @()
    $el = Step-Win { $null -eq (Get-F 'analysis') } 40
    Check ($el -ge 0 -and (Get-F 'soundDone') -eq 1) 'queue: starts again after Cancel'
    $click = [Windows.Forms.Button].GetMethod('OnClick', $fl); $none = , [EventArgs]::Empty
    Call 'FindScenes' @(); $click.Invoke((Get-F 'btnPause'), $none); $held = Step-Win { $null -eq (Get-F 'analysis') } 3; $label = (Get-F 'btnPause').Text
    $click.Invoke((Get-F 'btnPause'), $none); $el = Step-Win { $null -eq (Get-F 'analysis') } 40; $done = Get-F 'soundDone'
    Call 'FindScenes' @(); $click.Invoke((Get-F 'btnPause'), $none); $click.Invoke((Get-F 'btnStop'), $none); $end = Step-Win { $null -eq (Get-F 'analysis') } 20
    Check ($held -eq -1 -and $label -eq 'Resume' -and $el -ge 0 -and $done -eq 1 -and $end -ge 0 -and (Get-F 'soundDone') -eq 0) "queue: Pause holds the movie, Resume ends it, Cancel works while paused ($held, $label, $el, $end)"
    # time left: worked out after 5 seconds, then counted down, still while paused
    function Set-F($n, $v) { $T.GetField($n, $fl).SetValue($w, $v) }
    function Get-Left { Call 'ShowAnalysis' @(); ((Get-F 'soundText').Text -split "`n")[1] -replace '   .*' }
    $jobs = Get-F 'soundJobs'; $job = New-Object 'MovieQualityChecker.MainForm+SoundJob'; $job.Film = $film; $job.Disk = 'x'; $job.Percent = 1; $jobs.Add($job)
    $S::Paused = $false; Set-F 'preparing' $null; $l1 = Get-Left
    Start-Sleep -Milliseconds 5200; $l2 = Get-Left; $S::Paused = $true; $null = Get-Left; $t1 = $job.Watch.Elapsed; Start-Sleep -Milliseconds 300; $null = Get-Left; $still = $t1 -eq $job.Watch.Elapsed
    $job.Percent = 50; $l3 = Get-Left; $S::Paused = $false; $jobs.Clear()
    Check ($l1 -eq 'Time left: working it out...' -and $l2 -match '^Time left: about \d+ minutes$' -and $still -and $l3 -eq 'Time left: less than a minute') "queue: time left, without the pauses: $l1 | $l2 | $still | $l3"
    # which disk: folders of the same drive together, a NAS apart
    $Os = [MovieQualityChecker.Os]; $here = $Os::Disk("$d\a.mkv"); Check ($here -ne '' -and $here -eq $Os::Disk('C:\'.Replace('C:\', [IO.Path]::GetPathRoot($d))) -and $Os::Disk('\\NAS\films\a.mkv') -eq '\\nas' -and $Os::Disk('\\nas\other\b.mkv') -eq '\\nas' -and $here -ne '\\nas') "disk of a file: $here"
    $Q = [MovieQualityChecker.QueueWindow]; $abc = [Collections.Generic.List[string]]@('a', 'b', 'c', 'd')
    $moved = foreach ($m in @(@('c', 'd'), 0), @(@('c'), -1), @(@('a', 'b'), -1), @(@('a', 'b'), 1), @(@('d'), 1)) { $Q::Moved($abc, [Collections.Generic.List[string]]$m[0], $m[1]) -join '' }
    Check (($moved -join ' ') -eq 'cdab acbd abcd cabd abcd') "queue: order after First, Up, Down: $moved"
    # another movie on the same disk: it waits. On another disk: both together
    $job.Disk = $here; $job.Percent = 10; $jobs.Add($job); Select-Only 'more*'; Call 'FindScenes' @(); $null = Step-Win { $false } 1; $held = $jobs.Count; $path = @{}; (Get-F 'films') | ForEach-Object { $path[$_.Name] = $_.FullPath }
    Call 'ShowSoundQueue' @(); $win = Get-F 'soundWindow'; $win.List.ClearSelected(); $win.List.SetSelected(2, $true); $was = @($win.List.Items) -join '|'; $first = $win.List.Items[2].Trim()
    $press = { param($text) $b = @($win.Controls | ForEach-Object { $_.Controls } | Where-Object { $_.Text -eq $text })[0]; if ($b.Enabled) { [void][Windows.Forms.Button].GetMethod('OnClick', $fl).Invoke($b, @(, [EventArgs]::Empty)) } }
    & $press 'Up'; $now = @($win.List.Items) -join '|'; $kept = @($win.List.SelectedItems) -join ''; $win.List.ClearSelected(); $win.List.SetSelected(2, $true); & $press 'Remove'; $left = $win.List.Items.Count
    Check ($held -eq 1 -and $was -match '10%' -and $win.List.Items[1].Trim() -eq $first -and $kept.Trim() -eq $first -and $left -eq 2) "queue window: same disk waits, moved up and removed: $was -> $now -> $left"
    $job.Disk = 'other'; $two = Step-Win { $jobs.Count -eq 2 } 5; Call 'ShowAnalysis' @(); $text = (Get-F 'soundText').Text -split "`n"; $null = Step-Win { $jobs.Count -eq 1 } 40; $jobs.Clear(); $el = Step-Win { $null -eq (Get-F 'analysis') } 10; $win.Close()
    Check ($two -ge 0 -and $text[0] -like 'Analysing 2 movies at once*' -and $el -ge 0 -and (Get-F 'soundDone') -eq 1 -and $null -eq (Get-F 'soundWindow')) "two disks: two movies at once: $($text[0..2] -join ' | ')"
    # sound and black bars in one read: the search for the bars alone is off here, so they can only come from there
    ffmpeg -v error -y -f lavfi -i testsrc2=size=320x136:rate=10 -f lavfi -i $expr -vf pad=320:180:0:22 -g 5 -t 60 -c:v mpeg4 -c:a flac "$d\both.mkv"
    Call 'AddToIndex' @([string[]]@($d), $null, $false); $null = Step-Win { (Get-F 'films').Count -eq 4 -and $null -eq (Get-F 'worker') }; Select-Only 'both*'; Call 'CheckBoth' @(); $asked = (Get-F 'barsAsked').Count; $el = Step-Win { $null -eq (Get-F 'analysis') } 40
    $both = (Get-F 'films') | Where-Object { $_.Name -eq 'both.mkv' }; $saved = $CacheT::Get($both.Key)
    Check ($asked -eq 1 -and $el -ge 0 -and $both.Real -eq '320:136' -and $both.Mostly -eq '' -and $saved.Real -eq '320:136' -and $S::Complete($both.Scenes) -and (Get-F 'barsAsked').Count -eq 0 -and -not (Get-F 'barsPanel').Visible) "scenes and black bars in one read: $($both.Real) $($both.Scenes) (${el}s)"
    # demos: a list of their own
    $G = [MovieQualityChecker.Group]; $movies = $G::All | Where-Object { $_.Name -eq 'Movies' }; $G::DemoUnder = 61.5; $n = (Get-F 'films').Where({ $G::Demos.Match.Invoke($_) }).Count; $m = (Get-F 'films').Where({ $movies.Match.Invoke($_) }).Count; $G::DemoUnder = 0
    Check ($G::All -contains $G::Demos -and $n -eq 3 -and $m -eq 1 -and -not $G::Demos.Match.Invoke($both)) "demos: $n apart, $m left among the movies"
    foreach ($i in $lv.Items) { $i.Selected = $false }
    Close-Win
}

try {
    if ($Part -eq 1) { Test-Pure; Test-Delete; Test-Rename; Test-Drive } elseif ($Part -eq 2) { Test-Watch } else { Test-Scenes; Test-Gaps; Test-Tracks }   # scenes first: it expects an index without any result
} finally {
    Remove-Item $Dir -Recurse -Force -ErrorAction SilentlyContinue
}
if ($script:fail) { Write-Host "Part ${Part}: $($script:fail) cases failed" } else { Write-Host "Part ${Part}: all PASS" }
exit $script:fail
