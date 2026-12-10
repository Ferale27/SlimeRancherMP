$ErrorActionPreference = "Stop"

$gameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher"
$managedDir = "$gameDir\SlimeRancher_Data\Managed"
$bepCore = "$gameDir\BepInEx\core"
$pluginsDir = "$gameDir\BepInEx\plugins"
$scriptsDir = "$gameDir\BepInEx\scripts"
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$outDll = "$srcDir\SlimeRancherMP.dll"
$outPdb = "$srcDir\SlimeRancherMP.pdb"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $pluginsDir)) {
    New-Item -ItemType Directory -Path $pluginsDir -Force | Out-Null
}

Copy-Item "$srcDir\lib\LiteNetLib.dll" "$pluginsDir\LiteNetLib.dll" -Force
$eosNativeSrc = "$srcDir\lib\EOSSDK-Win64-Shipping.dll"
if (Test-Path $eosNativeSrc) {
    $eosDst = "$pluginsDir\EOSSDK-Win64-Shipping.dll"
    if (-not (Test-Path $eosDst) -or ((Get-Item $eosDst).Length -ne (Get-Item $eosNativeSrc).Length)) {
        try { Copy-Item $eosNativeSrc $eosDst -Force } catch {}
    }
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
    "$managedDir\UnityEngine.AnimationModule.dll",
    "$managedDir\UnityEngine.ParticleSystemModule.dll",
    "$managedDir\UnityEngine.TerrainModule.dll",
    "$srcDir\lib\LiteNetLib.dll"
)

$refArgs = $refs | ForEach-Object { "/r:$_" }
$resArg = "/resource:`"$srcDir\lib\LiteNetLib.dll`",SlimeRancherMP.LiteNetLib.dll"
$csFiles = Get-ChildItem $srcDir -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(RelayServer|obj|bin)\\' } |
    Select-Object -ExpandProperty FullName

& $csc /target:library /optimize+ /debug:pdbonly /nologo $resArg /out:$outDll $refArgs $csFiles

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

if (Test-Path "$pluginsDir\ScriptEngine.dll") {
    if (-not (Test-Path $scriptsDir)) {
        New-Item -ItemType Directory -Path $scriptsDir -Force | Out-Null
    }
    if (Test-Path "$pluginsDir\SlimeRancherMP.dll") {
        Remove-Item "$pluginsDir\SlimeRancherMP.dll" -Force
    }
    Copy-Item $outDll "$scriptsDir\SlimeRancherMP.dll" -Force
    if (Test-Path $outPdb) {
        Copy-Item $outPdb "$scriptsDir\SlimeRancherMP.pdb" -Force
    }
    Write-Output "Build & hot-reload deploy succeeded: $scriptsDir\SlimeRancherMP.dll (pulsa F6 en el juego para recargar)"
} else {
    Copy-Item $outDll "$pluginsDir\SlimeRancherMP.dll" -Force
    Write-Output "Build & deploy succeeded: $pluginsDir\SlimeRancherMP.dll"
}
