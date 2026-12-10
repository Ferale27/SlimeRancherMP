$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$version = "0.4.1"

# 1. Build mod (embeds LiteNetLib.dll inside SlimeRancherMP.dll)
Write-Output "Compilando SlimeRancherMP v$version..."
& powershell -ExecutionPolicy Bypass -File "$root\build.ps1"
if ($LASTEXITCODE -ne 0) { throw "Error compilando el mod." }

# 2. Prepare staging folder
$releaseDir = "$root\release"
$stageDir = "$releaseDir\SlimeRancherMP-v$version"
$zipPath = "$releaseDir\SlimeRancherMP-v$version.zip"

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Path "$stageDir\BepInEx\plugins" -Force | Out-Null

# 3. Copy self-contained plugin DLL + EOS native runtime DLL
Copy-Item "$root\SlimeRancherMP.dll" "$stageDir\BepInEx\plugins\SlimeRancherMP.dll" -Force
$eosNative = "$root\lib\EOSSDK-Win64-Shipping.dll"
if (Test-Path $eosNative) {
    Copy-Item $eosNative "$stageDir\BepInEx\plugins\EOSSDK-Win64-Shipping.dll" -Force
}

# 4. Write 1-click installer script (Instalar-SlimeRancherMP.bat)
$installerBat = @'
@echo off
chcp 65001 >nul
title Instalador de SlimeRancherMP v0.4.1
echo ====================================================
echo      Instalador rapido de SlimeRancherMP v0.4.1
echo ====================================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$srcDll = Join-Path '%~dp0' 'BepInEx\plugins\SlimeRancherMP.dll';" ^
  "if (-not (Test-Path $srcDll)) { Write-Host 'ERROR: No se encuentra BepInEx\plugins\SlimeRancherMP.dll junto al instalador.' -ForegroundColor Red; exit 1 };" ^
  "$candidates = @(" ^
  "  'C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher'," ^
  "  'C:\Program Files\Steam\steamapps\common\Slime Rancher'," ^
  "  'D:\SteamLibrary\steamapps\common\Slime Rancher'," ^
  "  'E:\SteamLibrary\steamapps\common\Slime Rancher'," ^
  "  'C:\Program Files\Epic Games\SlimeRancher'," ^
  "  'D:\Epic Games\SlimeRancher'" ^
  ");" ^
  "$vdf = 'C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf';" ^
  "if (Test-Path $vdf) {" ^
  "  $txt = Get-Content $vdf -Raw;" ^
  "  foreach ($m in [regex]::Matches($txt, '\"path\"\s+\"([^\"]+)\"')) {" ^
  "    $lib = $m.Groups[1].Value -replace '\\\\', '\';" ^
  "    $candidates += (Join-Path $lib 'steamapps\common\Slime Rancher');" ^
  "  }" ^
  "};" ^
  "$gameDir = $null;" ^
  "foreach ($c in ($candidates | Select-Object -Unique)) {" ^
  "  if (Test-Path (Join-Path $c 'SlimeRancher.exe')) { $gameDir = $c; break }" ^
  "};" ^
  "if ($gameDir) {" ^
  "  Write-Host ('Juego detectado en: ' + $gameDir) -ForegroundColor Green;" ^
  "  $resp = Read-Host 'Pulsa ENTER para instalar aqui (o pega otra ruta si prefieres)';" ^
  "  if (-not [string]::IsNullOrWhiteSpace($resp)) { $gameDir = $resp.Trim('\"', ' ') }" ^
  "} else {" ^
  "  Write-Host 'No se detecto automaticamente SlimeRancher.exe.' -ForegroundColor Yellow;" ^
  "  $gameDir = (Read-Host 'Pega o arrastra aqui la carpeta donde esta SlimeRancher.exe').Trim('\"', ' ');" ^
  "};" ^
  "if (-not (Test-Path (Join-Path $gameDir 'SlimeRancher.exe'))) {" ^
  "  Write-Host 'ERROR: No se encontro SlimeRancher.exe en esa carpeta.' -ForegroundColor Red; exit 1" ^
  "};" ^
  "$pluginsDir = Join-Path $gameDir 'BepInEx\plugins';" ^
  "New-Item -ItemType Directory -Path $pluginsDir -Force | Out-Null;" ^
  "Copy-Item $srcDll (Join-Path $pluginsDir 'SlimeRancherMP.dll') -Force;" ^
  "$eosSrc = Join-Path '%~dp0' 'BepInEx\plugins\EOSSDK-Win64-Shipping.dll';" ^
  "if (Test-Path $eosSrc) { Copy-Item $eosSrc (Join-Path $pluginsDir 'EOSSDK-Win64-Shipping.dll') -Force };" ^
  "Write-Host '';" ^
  "Write-Host 'OK: SlimeRancherMP instalado en:' -ForegroundColor Green;" ^
  "Write-Host ('    ' + (Join-Path $pluginsDir 'SlimeRancherMP.dll'));" ^
  "$hasBep = (Test-Path (Join-Path $gameDir 'winhttp.dll')) -and (Test-Path (Join-Path $gameDir 'BepInEx\core\BepInEx.dll'));" ^
  "if (-not $hasBep) {" ^
  "  Write-Host '';" ^
  "  Write-Host 'AVISO: Parece que aun no tienes BepInEx 5 (x64) instalado.' -ForegroundColor Yellow;" ^
  "  Write-Host 'Sin BepInEx el mod no cargara al abrir el juego.' -ForegroundColor Yellow;" ^
  "  Write-Host 'Descarga BepInEx_win_x64_5.4.23.2.zip y descomprimelo dentro de:' -ForegroundColor Cyan;" ^
  "  Write-Host ('  ' + $gameDir) -ForegroundColor Cyan;" ^
  "  $open = Read-Host 'Quieres abrir ahora la pagina oficial de descarga de BepInEx 5? (S/N)';" ^
  "  if ($open -match '^[sSyY]') { Start-Process 'https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2' }" ^
  "} else {" ^
  "  Write-Host '';" ^
  "  Write-Host 'BepInEx 5 detectado correctamente! Todo listo.' -ForegroundColor Green;" ^
  "  Write-Host 'Abre Slime Rancher y pulsa F10 para abrir el menu Multiplayer.' -ForegroundColor Cyan;" ^
  "}"

echo.
pause
'@
[System.IO.File]::WriteAllText("$stageDir\Instalar-SlimeRancherMP.bat", $installerBat, (New-Object System.Text.UTF8Encoding($false)))

# 5. Write simple player installation guide (LEEME_INSTALACION.txt)
$readmeTxt = @'
========================================================
  SlimeRancherMP v0.4.1 - Guia rapida de instalacion
========================================================

PASO 1: Instalar BepInEx 5 (solo la primera vez)
--------------------------------------------------------
1. Descarga "BepInEx_win_x64_5.4.23.2.zip" desde:
   https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2
2. Abre la carpeta de Slime Rancher:
   - En Steam: clic derecho en Slime Rancher -> Administrar -> Ver archivos locales.
   - En Epic/GOG: la carpeta donde esta SlimeRancher.exe.
3. Descomprime el contenido del ZIP de BepInEx dentro de esa carpeta
   (deben quedar "winhttp.dll" y la carpeta "BepInEx" junto a SlimeRancher.exe).

PASO 2: Instalar SlimeRancherMP
--------------------------------------------------------
- Opcion facil: haz doble clic en "Instalar-SlimeRancherMP.bat" y pulsa ENTER.
- Opcion manual: copia la carpeta "BepInEx" de este ZIP dentro de la carpeta
  de Slime Rancher (quedara "BepInEx\plugins\SlimeRancherMP.dll").

PASO 3: Jugar con amigos (pulsa F10 dentro del juego)
--------------------------------------------------------
  A) MODO RECOMENDADO PARA TODOS (PESTANA "Online"):
     Funciona en Steam, Epic, GOG y Game Pass, atraviesa CGNAT,
     NO pide cuenta de Epic, NO pide VPN y NO hay que abrir puertos.
     - Host: entra a tu partida, pulsa F10 -> pestana "Online" -> "Crear Sala".
       Copia el codigo de 6 letras y pasaselo a tu amigo.
     - Amigo: en el menu principal, pulsa F10 -> pestana "Online", pega el
       codigo de 6 letras y pulsa "Unirse".

  B) SI AMBOS JUGAIS EN STEAM (PESTANA "Steam"):
     - Host: pulsa "Crear en Steam" -> "Invitar Amigos de Steam" (Shift+Tab).
     - Amigo: acepta la invitacion o haz clic derecho en Steam -> "Unirse a partida".

  C) P2P DIRECTO SIN SERVICIOS EXTERNOS (PESTANA "P2P Directo"):
     - Incluye IPv6 directo, UPnP automatico, STUN Hole Punching (codigo SRMP-...)
       y auto-deteccion de LAN / Radmin VPN / Tailscale.

CONTROLES EN PARTIDA
--------------------------------------------------------
- F10 : Abrir / cerrar menu Multiplayer (conectar, TP a amigos, chat, nube)
- Y   : Abrir chat rapido
'@
[System.IO.File]::WriteAllText("$stageDir\LEEME_INSTALACION.txt", $readmeTxt, (New-Object System.Text.UTF8Encoding($false)))

# 6. Create ZIP archive
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath)

# 7. Write ready-to-use GitHub Release Notes
$releaseNotes = @'
## Instalación rápida (2 minutos)

1. **Instala BepInEx 5 (x64)** *(solo la primera vez)*:
   - Descarga **`BepInEx_win_x64_5.4.23.2.zip`** desde [BepInEx Releases](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2).
   - Descomprímelo dentro de la carpeta del juego (donde está `SlimeRancher.exe`).
2. **Instala `SlimeRancherMP`**:
   - Descarga **`SlimeRancherMP-v0.4.1.zip`** de los archivos adjuntos de esta release y descomprímelo.
   - Ejecuta **`Instalar-SlimeRancherMP.bat`** (detecta automáticamente Steam/Epic y copia el mod) — o arrastra la carpeta `BepInEx` a la carpeta de Slime Rancher.
3. **Abre Slime Rancher y pulsa `F10`** para conectar.

---

## Cómo jugar por internet sin pagar servidores ni VPN (incluso con CGNAT)

| Caso | Pestaña en `F10` | Cómo conectar |
| :--- | :--- | :--- |
| **Cualquier copia (Steam, Epic, GOG, Game Pass — atraviesa 100% CGNAT)** *(recomendado)* | **Online** | Host: **Crear Sala** → pasa el código de 6 letras. Amigo: pega el código → **Unirse**. *(Usa EOS DeviceID anónimo: 0 cuentas, 0 Epic Launcher, 0 VPN, 0 puertos).* |
| **Ambos jugáis en Steam** | **Steam** | Host: **Crear en Steam** → **Invitar Amigos de Steam (`Shift+Tab`)**. Amigo: aceptar invitación o clic derecho → *Unirse a partida*. |
| **P2P Directo sin servicios externos** | **P2P Directo** | **IPv6**, **UPnP automático**, **STUN Hole Punching** (`SRMP-...`) o **LAN / VPN**. |
| **Servidor Relay propio / TCP LAN** | **Avanzado** | `RelayServer` propio (puerto `27016`) o `TCP LAN`. |

---

## Novedades principales de `v0.4.1` (Base SR1 + Optimizaciones Vanilla)

- **Des-singleplayerización del motor de Slime Rancher** *(cero cambios en single-player)*:
  - `CellDirector.GetDespawnWeight` calcula el despawn respecto al jugador más cercano (evita despawnear slimes delante de un Cliente que explora lejos).
  - Los avatares remotos disparan `SpawnerTrigger`, huida de **Gold / Lucky Slimes** (`GoldSlimeFlee`, `PhysicsUtil.IsPlayerMainCollider`) y son objetivos válidos de **Tarrs y Slimes Feral** (`GotoPlayer`, `FeralSlimeButtstomp`, `GlareAtPlayer`).
  - Compras de juguetes en **Toy Shop** desde Cliente enrutadas al Host, bloqueo de simulación divergente de **Drones** en Cliente, y protección del reloj global ante **knockouts** individuales de Clientes.
- **Optimizaciones del motor vanilla de Slime Rancher 1 (100 % fieles a vanilla, toggle `Performance.EnableVanillaOptimizations`)**:
  - 5 transpilers IL: elimina asignaciones de delegados en `SlimeSubbehaviourPlexer`, doble lookup y *boxing* de `KeyCollection` en `FindConsumable`, `Enumerable.Count` en `CellDirector.Update` y *boxing* cada frame en `AchievementsDirector.LateUpdate`.
  - Pooling de `Region.proxyObj` con `SetActive` (evita destruir/recrear proxies al cambiar de región y elimina huecos en el horizonte del Host), `ToyProximityTrigger` sin LINQ y `UnderwaterFog` sin `GetComponent`/`Camera.main` por frame.
  - Rutas calientes SRMP: huella de cambios en `PlayerProfileModule` (corta escrituras a disco cada 5 s en reposo), caché de `SlimeFaceAnimator`/`PuppetActor`/`RegionMember` + `DynamicMethod` sin *boxing* a 15 Hz y `SceneRegistry` sin asignaciones (`SceneKey`).
- **Hardening crítico de Gameplay, Red, Migración, Nube y `RelayServer`**:
  - Fin del re-bloqueo UDP y doble release al lanzar objetos con Vacpack; fallbacks `includeInactive=true` + `GameModel` para parcelas, puertas, cápsulas, oasis y Gordos en regiones inactivas; sin duplicados en `TreasurePod` ni `ResetPrices` a mitad de día; `scale` y `isGlitch` en puppets; supresión de `Terrain` en regiones remotas del Host.
  - Migración de Host sin autodestrucción por doble evento, flush previo a cerrar sockets, drenado fiable de desconexión TCP LAN, preservación del sidecar local al descargar de la Nube/hostear réplicas, `RelayServer` endurecido, teardown limpio en `F6`, eliminación de fuga de `Material` en `RemotePlayerAvatar` y `MultiplayerUI` seguro en `OnGUI`.
'@
[System.IO.File]::WriteAllText("$releaseDir\RELEASE_NOTES_v$version.md", $releaseNotes, (New-Object System.Text.UTF8Encoding($false)))

$zipSizeKb = [Math]::Round((Get-Item $zipPath).Length / 1024, 1)
Write-Output "Release empaquetada: $zipPath ($zipSizeKb KB)"
Write-Output "Notas de release: $releaseDir\RELEASE_NOTES_v$version.md"
