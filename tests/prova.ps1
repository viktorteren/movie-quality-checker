# Prova la sorveglianza dell'indice senza mostrare la finestra: powershell -STA -File tests\prova.ps1 [exe]
# Richiede ffmpeg e ffprobe nel PATH. Esce con 1 se un caso fallisce. -Dir serve solo alla seconda fase (app riaperta).
param([string]$Exe = "$PSScriptRoot\..\dist\MovieQualityChecker.exe", [string]$Dir)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$fase2 = [bool]$Dir
if (-not $fase2) {
    $Dir = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ('mqc-prova-' + [guid]::NewGuid().ToString('N')))).FullName
    $env:MQC_CACHE = "$Dir\cache.xml"
}
[void][Reflection.Assembly]::LoadFrom($Exe)
[MovieQualityChecker.Cache]::Load()
$Sc = [MovieQualityChecker.Scanner]; $Ca = [MovieQualityChecker.Cache]; $pr = $Sc::FindProbe($PSScriptRoot); $fl = [Reflection.BindingFlags]'Instance,NonPublic'
$R = "$Dir\film"; $script:fail = 0

function New-Win { $script:w = New-Object MovieQualityChecker.MainForm($pr, [string[]]@()); $script:T = $w.GetType(); $null = $w.Handle; [void][Windows.Forms.Control].GetMethod('CreateControl', $fl, $null, [Type[]]@([bool]), $null).Invoke($w, @($true)) }
function Get-F($n) { , $T.GetField($n, $fl).GetValue($w) }
function Call($n, $a) { [void]$T.GetMethod($n, $fl).Invoke($w, $a) }
function Close-Win { (Get-F 'watch').Stop(); foreach ($eye in @((Get-F 'eyes').Values)) { $eye.Dispose() }; $w.Dispose(); $Ca::Save() }
function Get-Names { ((Get-F 'films') | ForEach-Object { $_.FullPath.Replace($R, '') } | Sort-Object) -join ' ' }
function Step-Win([scriptblock]$cond, [int]$sec = 20) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $sec) { [Windows.Forms.Application]::DoEvents(); if (& $cond) { return [math]::Round($sw.Elapsed.TotalSeconds, 1) }; Start-Sleep -Milliseconds 40 }; -1 }
function Check($ok, $name) { if ($ok) { Write-Host "PASS $name" } else { $script:fail++; Write-Host "FAIL $name" } }
function Test-It($name, [scriptblock]$act, [string]$want, [int]$sec = 20) {
    & $act
    $el = Step-Win { (Get-Names) -eq $want -and $null -eq (Get-F 'worker') } $sec
    Check ($el -ge 0) "$name (${el}s)"
    if ($el -lt 0) { Write-Host "     atteso: $want"; Write-Host "     trovato: $(Get-Names)" }
}
function New-Clip($path, [int]$sec, $format = 'matroska') {
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -t $sec -c:v mpeg4 -c:a ac3 -f $format $path
    if ($LASTEXITCODE) { throw "ffmpeg: $path" }
}

if ($fase2) {
    New-Win
    Check ($Ca::Roots.Count -gt 0 -and $Ca::Known().Count -gt 0) "app riaperta: indice e film noti riletti dal file"
    Call 'StartQuiet' @($false)
    Test-It 'ad app chiusa: rinominato, spostato, cartella sparita' {} '\A\sub2\riga nuova.mkv \B\Disco \B\in corso.mkv \B\nuovo.mkv \B\sub\altro nome.mkv \C\solo rinominato.mkv'
    Check ($Ca::Roots -contains "$R\C\solo rinominato.mkv" -and $Sc::Fresh -eq 0) "file singolo rinominato ad app chiusa: resta in indice, letti $($Sc::Fresh)"
    $lv = Get-F 'lv'
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film hdr tipo ita eng fra altre video dim cartella') 'dopo la riapertura le colonne sono le stesse'
    Call 'ResetColumns' @()
    Check ((($lv.Columns | ForEach-Object { $_.Name }) -join ' ') -eq 'film tipo ita eng rus altre video hdr dim cartella') 'ripristina le colonne'
    function Get-Tip($col) {
        $b = $lv.Items[0].SubItems[$lv.Columns[$col].Index].Bounds
        $ev = New-Object Windows.Forms.MouseEventArgs([Windows.Forms.MouseButtons]::None, 0, ($b.X + 3), ($b.Y + 3), 0)
        [void][Windows.Forms.Control].GetMethod('OnMouseMove', $fl).Invoke($lv, [object[]]@($ev.PSObject.BaseObject))
        (Get-F 'tip').GetToolTip($lv)
    }
    $w.Width = 1900
    Check ((Get-Tip 'hdr') -like '*SDR:*' -and (Get-Tip 'tipo') -eq '') 'spiegazione al passaggio sulla colonna HDR'
    Check ($Ca::Excluded.Count -eq 1) 'dopo la riapertura resta esclusa'
    $menu = Get-F 'dirMenu'; $ev = New-Object ComponentModel.CancelEventArgs
    [void][Windows.Forms.ToolStripDropDown].GetMethod('OnOpening', $fl).Invoke($menu, [object[]]@($ev.PSObject.BaseObject))
    Check (-not $ev.Cancel -and $menu.Items[3].DropDownItems.Count -eq 1) 'menu con la cartella esclusa'
    Test-It 'inclusa di nuovo: tornano i film, anche quello nuovo' { Call 'Include' @($Ca::Excluded[0]) } '\A\sub2\riga nuova.mkv \B\Disco \B\extra\x.mkv \B\extra\y.mkv \B\in corso.mkv \B\nuovo.mkv \B\sub\altro nome.mkv \C\solo rinominato.mkv'
    $lv = Get-F 'lv'; $find = Get-F 'txtFind'; $all = $lv.Items.Count
    $find.Text = 'NOME  altro'
    Check ($lv.Items.Count -eq 1 -and (Get-F 'tree').Nodes[1].Text -match '^Film +\(1\)$') 'ricerca di due parole in ordine invertito: resta un film'
    $find.Text = ''
    Check ($all -gt 1 -and $lv.Items.Count -eq $all) 'ricerca svuotata: tornano tutti'
    Close-Win

    foreach ($root in @($Ca::Roots)) { $Ca::Remove($root) }
    $disco = "$Dir\disco"; New-Item -ItemType Directory "$disco\film" | Out-Null
    New-Clip "$disco\film\uno.mkv" 8; New-Clip "$disco\film\due.mkv" 9
    $used = [IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1) }
    $letter = 'W', 'V', 'U', 'T', 'Q', 'P' | Where-Object { $used -notcontains $_ } | Select-Object -First 1
    $R = "${letter}:"
    subst $R $disco
    if ($LASTEXITCODE) { throw "subst $R non riuscito" }
    try {
        New-Win
        Test-It 'unita accesa' { Call 'AddToIndex' @([string[]]@("$R\"), $null, $false) } '\film\due.mkv \film\uno.mkv'
        $null = Step-Win { $false } 2
        subst $R /D
        foreach ($z in 1, 2) { Call 'Note' @("$R\", 0); Call 'Note' @("$R\film\uno.mkv", 0); $null = Step-Win { $false } 3 }
        Check ((Get-Names) -eq '\film\due.mkv \film\uno.mkv' -and $Ca::Roots.Count -eq 1) "unita spenta: i film restano in elenco"
        [IO.File]::Move("$disco\film\uno.mkv", "$disco\uno.mkv")
        subst $R $disco
        Test-It 'unita riaccesa, con un file spostato nel frattempo' { Call 'Note' @("$R\", 0) } '\film\due.mkv \uno.mkv'
        Close-Win
    } finally { if (Test-Path "$R\") { subst $R /D } }
    exit $script:fail
}

try {
    foreach ($d in 'A\sub', 'B', 'C', 'D', 'Disco\BDMV\STREAM', 'clip') { New-Item -ItemType Directory "$R\$d" -Force | Out-Null }
    New-Clip "$R\A\uno.mkv" 1; New-Clip "$R\A\sub\due.mkv" 2; New-Clip "$R\C\singolo.mkv" 3; New-Clip "$R\clip\c4.mkv" 4
    New-Clip "$R\clip\c5.mkv" 5; New-Clip "$R\D\sei.mkv" 6; New-Clip "$R\C\sette.mkv" 7; New-Clip "$R\Disco\BDMV\STREAM\00000.m2ts" 2 'mpegts'

    $fel = '<ffprobe><component><component_entry key="nlq_offset" value="512"/><component_entry key="vdr_in_max" value="1048576"/><component_entry key="linear_deadzone_slope" value="2048"/></component></ffprobe>'
    $mel = '<ffprobe><component nlq_offset="0" vdr_in_max="8388608" linear_deadzone_slope="0"/><component nlq_offset="0" vdr_in_max="8388608" linear_deadzone_slope="0"/></ffprobe>'
    $none = '<ffprobe><frames/></ffprobe>'
    $lit = '<ffprobe><side_datum key="max_content" value="403"/><side_datum key="max_average" value="263"/><side_datum key="max_luminance" value="10000000/10000"/></ffprobe>'
    Check ($Sc::Layer($fel) -eq 'FEL' -and $Sc::Layer($mel) -eq 'MEL' -and $Sc::Layer($none) -eq '') 'Layer: FEL, MEL, senza campi'
    Check ($Sc::Light($lit) -eq '403/263/1000' -and $Sc::Light($fel) -eq '' -and $Sc::Light($none) -eq '') 'Light: valori e senza campi'
    $film = New-Object MovieQualityChecker.Film; $film.Dv = '7'; $film.El = 'FEL'; $film.Hdr = 'HDR10'
    Check ($film.HdrHelp -clike '*FEL:*' -and $film.HdrHelp -clike '*HDR10:*' -and $film.HdrHelp -cnotlike '*MEL:*') 'HdrHelp di un DV 7 FEL'

    New-Item -ItemType Directory "$Dir\hdr" | Out-Null
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -t 1 -c:v libx265 -pix_fmt yuv420p10le -x265-params "log-level=none:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=403,263" -c:a ac3 "$Dir\hdr\h.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: h.mkv' }
    $key = $Ca::KeyOf((Get-Item "$Dir\hdr\h.mkv"))
    $null = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($Ca::Get($key).Nits -eq '403/263/1000') "HDR10: luminosita' letta ($($Ca::Get($key).Nits))"
    $track = $Ca::Get($key).Tracks[0]; $track.Kbps = 1234; $track.Measured = $true; $Ca::Save()
    $xml = [xml][IO.File]::ReadAllText($env:MQC_CACHE); foreach ($node in $xml.SelectNodes('//f[@n]')) { $node.RemoveAttribute('n') }; $xml.Save($env:MQC_CACHE)
    $Ca::Load()
    Check ($null -eq $Ca::Get($key).Nits) 'file in cache senza n'
    $again = $Sc::Scan([string[]]@("$Dir\hdr"), $pr, 1, $null, $false, $false)
    Check ($again[0].Nits -eq '403/263/1000' -and $again[0].Tracks[0].Kbps -eq 1234 -and $again[0].Tracks[0].Measured -and $Sc::Fresh -eq 0) "riletto solo il fotogramma: il bitrate misurato resta"

    New-Win
    Test-It 'analisi iniziale' { Call 'AddToIndex' @([string[]]@("$R\A", "$R\B", "$R\D", "$R\C\singolo.mkv", "$R\C\sette.mkv"), $null, $false) } '\A\sub\due.mkv \A\uno.mkv \C\sette.mkv \C\singolo.mkv \D\sei.mkv'
    $null = Step-Win { $false } 2
    Test-It 'spostato da A a B' { [IO.File]::Move("$R\A\uno.mkv", "$R\B\uno.mkv") } '\A\sub\due.mkv \B\uno.mkv \C\sette.mkv \C\singolo.mkv \D\sei.mkv'
    Test-It 'rinominato' { [IO.File]::Move("$R\B\uno.mkv", "$R\B\altro nome.mkv") } '\A\sub\due.mkv \B\altro nome.mkv \C\sette.mkv \C\singolo.mkv \D\sei.mkv'
    Test-It 'aggiunto, disco intero, cartella rinominata' { Copy-Item "$R\clip\c4.mkv" "$R\B\quattro.mkv"; [IO.Directory]::Move("$R\Disco", "$R\B\Disco"); [IO.Directory]::Move("$R\A\sub", "$R\A\sub2") } '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\quattro.mkv \C\sette.mkv \C\singolo.mkv \D\sei.mkv'
    Test-It 'file singolo rinominato: resta in indice' { [IO.File]::Move("$R\C\singolo.mkv", "$R\C\nuovo.mkv") } '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\quattro.mkv \C\nuovo.mkv \C\sette.mkv \D\sei.mkv'
    Test-It 'file singolo poi spostato in B' { [IO.File]::Move("$R\C\nuovo.mkv", "$R\B\nuovo.mkv") } '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\nuovo.mkv \B\quattro.mkv \C\sette.mkv \D\sei.mkv'
    Test-It 'cancellati' { [IO.File]::Delete("$R\B\quattro.mkv"); [IO.File]::Delete("$R\C\sette.mkv") } '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\nuovo.mkv \D\sei.mkv'

    $bytes = [IO.File]::ReadAllBytes("$R\clip\c5.mkv"); $half = [int]($bytes.Length / 2)
    $h = New-Object IO.FileStream("$R\B\in corso.mkv", 'Create', 'ReadWrite', 'ReadWrite')
    $h.Write($bytes, 0, $half); $h.Flush(); $null = Step-Win { $false } 6
    Check ((Get-Names) -notlike '*in corso*') 'file in scrittura non ancora mostrato'
    $h.Write($bytes, $half, $bytes.Length - $half); $h.Close()
    Test-It 'scrittura finita' {} '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\in corso.mkv \B\nuovo.mkv \D\sei.mkv' 30
    $base = '\A\sub2\due.mkv \B\altro nome.mkv \B\Disco \B\in corso.mkv \B\nuovo.mkv \D\sei.mkv'
    Test-It 'sottocartella nuova' { New-Item -ItemType Directory "$R\B\extra" | Out-Null; Copy-Item "$R\clip\c4.mkv" "$R\B\extra\x.mkv" } ($base.Replace('\B\in corso.mkv', '\B\extra\x.mkv \B\in corso.mkv'))
    Test-It 'sottocartella esclusa: i film spariscono' { Call 'Exclude' @("$R\B\extra") } $base
    Copy-Item "$R\clip\c5.mkv" "$R\B\extra\y.mkv"; $null = Step-Win { $false } 6
    Check ((Get-Names) -eq $base) 'file nuovo in cartella esclusa: non compare'
    ffmpeg -v error -y -f lavfi -i testsrc=size=160x120:rate=10 -f lavfi -i sine -f lavfi -i sine -map 0 -map 1 -map 2 -t 10 -c:v mpeg4 -c:a ac3 -ac:a:0 2 -metadata:s:a:0 language=rus -metadata:s:a:1 language=fre "$R\C\solo.mkv"
    if ($LASTEXITCODE) { throw 'ffmpeg: solo.mkv' }
    Test-It 'file singolo aggiunto' { Call 'AddToIndex' @([string[]]@("$R\C\solo.mkv"), $null, $false) } ($base.Replace('\D\sei.mkv', '\C\solo.mkv \D\sei.mkv'))
    $T.GetField('folder', $fl).SetValue($w, ''); Call 'Rebuild' @()
    $lv = Get-F 'lv'
    function Get-Cell($col) { ($lv.Items | Where-Object { $_.Tag.Name -eq 'solo.mkv' }).SubItems[$lv.Columns[$col].Index].Text }
    Call 'ToggleColumn' @('rus')
    Check (-not $lv.Columns.ContainsKey('rus') -and (Get-Cell 'altre') -like 'rus:*') 'colonna russo tolta: la traccia passa in Altre lingue'
    Call 'ToggleColumn' @('fra')
    Check ($lv.Columns.ContainsKey('fra') -and (Get-Cell 'fra') -like 'DD*') 'colonna francese aggiunta (codice fre)'
    $lv.Columns['hdr'].DisplayIndex = 1; Call 'SaveOrder' @()
    $layout = ($Ca::Columns | ForEach-Object { $_.Key }) -join ' '
    Check ($layout -eq 'film hdr tipo ita eng fra altre video dim cartella') "colonne riordinate: $layout"
    Close-Win

    [IO.File]::Move("$R\C\solo.mkv", "$R\C\solo rinominato.mkv")
    [IO.File]::Move("$R\A\sub2\due.mkv", "$R\A\sub2\riga nuova.mkv")
    New-Item -ItemType Directory "$R\B\sub" | Out-Null; [IO.File]::Move("$R\B\altro nome.mkv", "$R\B\sub\altro nome.mkv")
    Remove-Item "$R\D" -Recurse -Force
    powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $PSCommandPath -Exe $Exe -Dir $Dir
    $script:fail += $LASTEXITCODE
} finally {
    Remove-Item $Dir -Recurse -Force -ErrorAction SilentlyContinue
}
if ($script:fail) { Write-Host "$($script:fail) casi falliti"; exit 1 }
Write-Host 'Tutto PASS'
