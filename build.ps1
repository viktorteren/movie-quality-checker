# Builds dist\MovieQualityChecker.exe; with -Zip also the portable version with ffprobe, ffmpeg and truehdd
# -Zip needs truehdd too (-TrueHdd PATH, or in PATH, or in %LOCALAPPDATA%\MovieQualityChecker), with LICENSE and NOTICE next to it
param([switch]$Zip, [string]$TrueHdd)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Force dist | Out-Null
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 /win32icon:assets\MovieQualityChecker.ico `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Xml.Linq.dll /r:Microsoft.VisualBasic.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /out:dist\MovieQualityChecker.exe src\MovieQualityChecker.cs src\Mix.cs src\Tracks.cs
    if ($LASTEXITCODE) { throw 'Compilation failed' }
    if ($Zip) {
        $probe = (Get-Command ffprobe.exe -CommandType Application | Select-Object -First 1).Source
        $link = @((Get-Item $probe).Target)[0]; if ($link) { $probe = $link }
        $ffmpeg = Join-Path (Split-Path $probe) 'ffmpeg.exe'
        $ff = Split-Path (Split-Path $probe)
        if (-not $TrueHdd) {
            $TrueHdd = (Get-Command truehdd.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
            if (-not $TrueHdd) { $TrueHdd = "$env:LOCALAPPDATA\MovieQualityChecker\truehdd.exe" }
        }
        if (-not (Test-Path $TrueHdd -PathType Leaf)) { throw 'truehdd.exe not found: pass -TrueHdd PATH' }
        $notes = foreach ($n in 'LICENSE', 'NOTICE') {
            $f = "$n", "truehdd-$n.txt" | ForEach-Object { Join-Path (Split-Path (Resolve-Path $TrueHdd)) $_ } | Where-Object { Test-Path $_ } | Select-Object -First 1
            if (-not $f) { throw "truehdd $n not found next to truehdd.exe" }
            @{ From = $f; To = "truehdd-$n.txt" }
        }
        $out = 'dist\Movie quality checker'
        if (Test-Path $out) { Remove-Item $out -Recurse -Force }
        New-Item -ItemType Directory $out | Out-Null
        Copy-Item dist\MovieQualityChecker.exe, $probe, $ffmpeg, $TrueHdd $out
        foreach ($n in $notes) { Copy-Item $n.From (Join-Path $out $n.To) }
        Copy-Item LICENSE "$out\LICENSE.txt"
        Copy-Item "$ff\LICENSE" "$out\ffprobe-LICENSE.txt"
        Copy-Item "$ff\README.txt" "$out\ffprobe-README.txt"
        Compress-Archive $out dist\MovieQualityChecker-portable.zip -Force
        Remove-Item $out -Recurse -Force
    }
} finally { Pop-Location }
