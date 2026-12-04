$ErrorActionPreference = "Stop"

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent $dir
$outDir = "$dir\bin"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$liteNet = "$rootDir\lib\LiteNetLib.dll"

if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

& $csc /target:exe /optimize+ /nologo /out:"$outDir\SlimeRancherMP.RelayServer.exe" /r:$liteNet "$dir\Program.cs"
if ($LASTEXITCODE -ne 0) {
    throw "RelayServer compilation failed with exit code $LASTEXITCODE"
}

Copy-Item $liteNet "$outDir\LiteNetLib.dll" -Force
Write-Output "RelayServer built: $outDir\SlimeRancherMP.RelayServer.exe"
