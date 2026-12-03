$ErrorActionPreference = "Stop"

$gameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher"
$managedDir = "$gameDir\SlimeRancher_Data\Managed"
$bepCore = "$gameDir\BepInEx\core"
$pluginsDir = "$gameDir\BepInEx\plugins"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDll = "$srcDir\SlimeRancherMP.dll"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $pluginsDir)) {
    New-Item -ItemType Directory -Path $pluginsDir -Force | Out-Null
}

$refs = @(
    "$bepCore\BepInEx.dll",
    "$bepCore\0Harmony.dll",
    "$managedDir\Assembly-CSharp.dll",
    "$managedDir\Assembly-CSharp-firstpass.dll",
    "$managedDir\UnityEngine.dll",
    "$managedDir\UnityEngine.CoreModule.dll",
    "$managedDir\UnityEngine.PhysicsModule.dll",
    "$managedDir\UnityEngine.IMGUIModule.dll",
    "$managedDir\UnityEngine.InputLegacyModule.dll",
    "$managedDir\UnityEngine.TextRenderingModule.dll",
    "$managedDir\UnityEngine.AudioModule.dll",
    "$managedDir\UnityEngine.UIModule.dll",
    "$managedDir\UnityEngine.AnimationModule.dll"
)

$refArgs = $refs | ForEach-Object { "/r:$_" }
$csFiles = Get-ChildItem $srcDir -Recurse -Filter *.cs | Select-Object -ExpandProperty FullName

& $csc /target:library /optimize+ /nologo /out:$outDll $refArgs $csFiles

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Copy-Item $outDll "$pluginsDir\SlimeRancherMP.dll" -Force
Write-Output "Build & deploy succeeded: $pluginsDir\SlimeRancherMP.dll"
