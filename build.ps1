# Compila dist\MovieQualityChecker.exe; con -Zip crea anche la versione portatile con ffprobe
param([switch]$Zip)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Force dist | Out-Null
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 /win32icon:assets\MovieQualityChecker.ico `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Xml.dll /r:System.Xml.Linq.dll /r:Microsoft.VisualBasic.dll /out:dist\MovieQualityChecker.exe src\MovieQualityChecker.cs
    if ($LASTEXITCODE) { throw 'Compilazione fallita' }
    if ($Zip) {
        $probe = (Get-Command ffprobe.exe -CommandType Application | Select-Object -First 1).Source
        $link = @((Get-Item $probe).Target)[0]; if ($link) { $probe = $link }
        $ff = Split-Path (Split-Path $probe)
        $out = 'dist\Movie quality checker'
        if (Test-Path $out) { Remove-Item $out -Recurse -Force }
        New-Item -ItemType Directory $out | Out-Null
        Copy-Item dist\MovieQualityChecker.exe, $probe $out
        Copy-Item "$ff\LICENSE" "$out\LICENZA-ffprobe.txt"
        Copy-Item "$ff\README.txt" "$out\LEGGIMI-ffprobe.txt"
        Compress-Archive $out dist\MovieQualityChecker-portatile.zip -Force
        Remove-Item $out -Recurse -Force
    }
} finally { Pop-Location }
