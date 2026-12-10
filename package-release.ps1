$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$version = "0.4.0"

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

# 3. Copy single self-contained plugin DLL
Copy-Item "$root\SlimeRancherMP.dll" "$stageDir\BepInEx\plugins\SlimeRancherMP.dll" -Force

# 4. Write 1-click installer script (Instalar-SlimeRancherMP.bat)
$installerBat = @'
@echo off
chcp 65001 >nul
title Instalador de SlimeRancherMP v0.4.0
echo ====================================================
echo      Instalador rapido de SlimeRancherMP v0.4.0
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
  "Write-Host '';" ^
  "Write-Host 'OK: SlimeRancherMP.dll instalado en:' -ForegroundColor Green;" ^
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
  SlimeRancherMP v0.4.0 - Guia rapida de instalacion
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
El mod incluye varias opciones GRATUITAS sin servidor propio:

  A) SI AMBOS JUGAIS EN STEAM (LA MAS FACIL - SALTA CGNAT):
     - Host: entra a tu partida, pulsa F10 -> pestana "Steam" -> "Crear en Steam".
       Pulsa "Invitar Amigos de Steam" o copia el Codigo Steam.
     - Amigo: acepta la invitacion de Steam (o clic derecho en tu amigo ->
       "Unirse a partida"), o pega el Codigo Steam en F10 -> "Unirse".

  B) SI ALGUNO NO TIENE STEAM (P2P SIN SERVIDOR - IPv6 / UPnP / STUN):
     - Host: entra a tu partida, pulsa F10 -> pestana "P2P Directo" -> "Crear Host P2P".
       Espera 2 segundos, pulsa "Copiar" en "Tu Codigo Host" y pasaselo a tu amigo.
     - Amigo: en el menu principal, pulsa F10 -> "P2P Directo", pega el codigo
       y pulsa "Unirse P2P".
       * Si teneis IPv6, UPnP o VPN, conectara solo al instante.
       * Si estais en CGNAT Cono, el amigo copia "Tu Respuesta" y se la pasa al
         Host, que la pega en "Resp. Cliente" y pulsa "Punch".

  C) SI AMBOS TENEIS CGNAT SIMETRICO ESTRICTO Y NO USAIS STEAM:
     - Instalad Radmin VPN (https://www.radmin-vpn.com/) o Tailscale (ambos gratis)
       y unios a la misma red privada.
     - El mod detectara la IP VPN automaticamente en F10 -> "P2P Directo":
       Host pulsa "Crear Host IP" y pasa la IP detectada; el amigo la pega y
       pulsa "Unirse por IP".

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
   - Descarga **`SlimeRancherMP-v0.4.0.zip`** de los archivos adjuntos de esta release y descomprímelo.
   - Ejecuta **`Instalar-SlimeRancherMP.bat`** (detecta automáticamente Steam/Epic y copia el mod) — o arrastra la carpeta `BepInEx` a la carpeta de Slime Rancher.
3. **Abre Slime Rancher y pulsa `F10`** para conectar.

---

## Cómo jugar por internet sin pagar servidores (incluso con CGNAT)

| Caso | Pestaña en `F10` | Cómo conectar |
| :--- | :--- | :--- |
| **Ambos jugáis en Steam** *(recomendado, atraviesa 100% CGNAT)* | **Steam** | Host: **Crear en Steam** → **Invitar Amigos de Steam** (o copiar código). Amigo: aceptar invitación o pegar código. |
| **Sin Steam / Cross-store (IPv6, UPnP o CGNAT Cono)** | **P2P Directo** | Host: **Crear Host P2P** → copiar código `SRMP-...`. Amigo: pegar → **Unirse P2P** (si hay CGNAT Cono, el amigo pasa *Tu Respuesta* al Host → **Punch**). |
| **Sin Steam + CGNAT Simétrico estricto** | **P2P Directo** | Instala **Radmin VPN** o **Tailscale** (gratis). El mod detecta tu IP VPN automáticamente: Host → **Crear Host IP**, Amigo → pega la IP y pulsa **Unirse por IP**. |
| **Servidor Relay propio (opcional)** | **Sala Online** | Usa `RelayServer` (puerto UDP `27016`) para salas con código de 6 letras. |

---

## Novedades principales de `v0.4.0`

- **Steamworks P2P y Lobbies nativos (`AppID 433340`)**: invitaciones directas desde Steam, unión desde la lista de amigos, códigos Base36, fragmentación P2P para guardados grandes y migración de Host en sala.
- **P2P Sin Servidor contra CGNAT**: soporte **IPv6 dual-stack**, **UPnP IGD automático**, **STUN RFC 5389** con diagnóstico de NAT (Cono vs Simétrico), **UDP Hole Punching** con códigos `SRMP-...` y auto-detección de **Radmin VPN / Tailscale / ZeroTier**.
- **Protocolo v4 comprimido (~70% menos tráfico UDP)**: hasta 75 actores por paquete `ActorStateBatch` con varint, offsets cuantizados 2,5 mm y cuaterniones *smallest-three*.
- **Mundo determinista + Range Exchange**: sincronización de economía (`econSeed`/`marketSaturation`), clima, tormentas de fuego y máquina de llamadas (`ExchangeDirector` + hitos de Ogden/Mochi/Viktor).
- **Renderizado headless de regiones remotas en el Host**: ahorra GPU/CPU en zonas donde solo está un jugador remoto.
- **Migración de Host en caliente sin recargar escena** + vinculación automática a slot local `SRMP_<ShortWorldId>` + replicación P2P periódica (`.sav` + `.srmp`) + sincronización en la Nube opcional.
'@
[System.IO.File]::WriteAllText("$releaseDir\RELEASE_NOTES_v$version.md", $releaseNotes, (New-Object System.Text.UTF8Encoding($false)))

$zipSizeKb = [Math]::Round((Get-Item $zipPath).Length / 1024, 1)
Write-Output "Release empaquetada: $zipPath ($zipSizeKb KB)"
Write-Output "Notas de release: $releaseDir\RELEASE_NOTES_v$version.md"
