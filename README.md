# SlimeRancherMP (v0.4.0)

Mod cooperativo **desacoplado de Steam** con **migración de host en caliente**, replicación P2P/nube y arquitectura preparada para ranchos instanciados para **Slime Rancher 1** usando **BepInEx 5.4**, **HarmonyX** y **LiteNetLib (UDP)**.

La simulación es dirigida por una autoridad temporal (`SessionAuthority`) y cada jugador/mundo cuenta con identificadores persistentes (`PlayerUUID`, `WorldUUID`, `InstanceId`). El **Cliente** carga la partida en memoria sin tocar sus archivos locales, conserva su inventario/mejoras personales por `PlayerUUID` (persistidos en sidecar `.srmp` v2) y, si el Host se desconecta, puede asumir la autoridad **en caliente sin recargar escena** guardando en un slot local dedicado (`SRMP_<ShortWorldId>`).

---

## Requisitos

- **Slime Rancher (Steam)** instalado en `C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher` (configurable en `build.ps1` y `SlimeRancherMP.csproj`).
- **BepInEx 5.4.x** (probado con 5.4.23.6) y **HarmonyX** (`0Harmony.dll`).
- **.NET Framework 4.6+ / `csc.exe`** (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`).

> Nota sobre el compilador: el proyecto usa `csc.exe` (C# 5.0). No utilices sintaxis de C# 6+ (`$""`, `?.`, `=>`, `nameof()`, `out var`, tuplas).

---

## Compilar e instalar

Desde PowerShell en la carpeta del proyecto (`C:\Users\Ferale\Documents\SlimeRancherMP`):

```powershell
# Compilar mod (embebe LiteNetLib.dll y despliega a BepInEx)
powershell -ExecutionPolicy Bypass -File .\build.ps1

# (Opcional) Compilar servidor autohospedable de salas online / NAT / Relay
powershell -ExecutionPolicy Bypass -File .\RelayServer\build-relay.ps1

# (Desarrollo) Lanzar Host + Cliente lado a lado con autoconexion
powershell -ExecutionPolicy Bypass -File .\dev-launch.ps1 -Build
```

*(Asegúrate de cerrar todas las ventanas de `SlimeRancher.exe` antes de compilar si no usas ScriptEngine F6).*

---

## Modos de conexión (`F10`)

1. **Steam (Internet, recomendado y sin abrir puertos)**: usa los Lobbies y el P2P/Relay nativo de Steamworks del propio Slime Rancher (AppID `433340`, sin Spacewar ni servidores externos). Pulsa **Crear en Steam** y luego **Invitar Amigos de Steam (Shift+Tab)** o comparte el **Código Steam**; tus amigos también pueden hacer clic derecho en tu nombre en Steam -> **Unirse a partida**.
2. **Sala Online (UDP + Código + NAT Punchthrough / Relay)**: alternativa independiente de Steam para jugar con amigos de Epic/GOG/Game Pass; inicia `RelayServer\bin\SlimeRancherMP.RelayServer.exe` (puerto UDP `27016`), pulsa **Crear Sala Online** y comparte el código.
3. **UDP Directo (LAN / IP directa / ZeroTier / Radmin VPN)**: pulsa **Crear Host** (puerto `27015` por defecto) y en el Cliente introduce la IP del Host -> **Unirse (Cliente)**.
4. **TCP LAN (clásico)**: respaldo fiable por TCP seleccionable en la pestaña **TCP LAN** del menú `F10`.

### Controles
- **`F10`**: Abrir/cerrar menú Multiplayer (conectar, opciones de sincronización, lista de jugadores, botón **TP**, herramientas QA y chat).
- **`Y`**: Abrir chat rápido.

---

## Qué está sincronizado

- **Jugadores y Avatar de Beatrix**: posición, rotación, inclinación de cámara, animación procedural completa (caminar, correr, saltar, jetpack, aterrizaje, succión, disparo con retroceso/FX y sujeción) y etiqueta de nombre.
- **Actores (Slimes, Plorts, Comida, Cajas, Ornamentos, Juguetes y Ecos)**: simulación autoritativa en el Host con lotes UDP v4 comprimidos ~70% (~13–15 B/actor, hasta 75 actores por paquete), reparto justo por jugador, despertar headless de regiones remotas (`RemoteRegionModule`), marionetas en Cliente (`PuppetActor`) con ownership temporal de Vacpack, expresiones faciales/aura Feral y tombstones anti-duplicación.
- **Perfiles por `PlayerUUID` (`.srmp` v2) y Continuidad**: Vacpack, mejoras personales y última posición guardados por jugador de forma independiente al `.sav` del Host, replicación P2P periódica (`WorldReplicaSync`), **migración de Host en caliente** (con traspaso de sala en `RelayServer` y vinculación automática a slot local `SRMP_<ShortWorldId>`) y sincronización en la **Nube opcional** (`RelayServer --cloud-port 27017`).
- **Progreso, Mundo y Máquina de Llamadas (Range Exchange)**: llaves compartidas (deltas autoritativos), puertas (`AccessDoor`), Gordos (`GordoEat` sin recompensas duplicadas en Cliente), cápsulas del tesoro (`TreasurePod`), ranuras de puzle (`PuzzleSlot`), `WorldModel` determinista (economía, clima y tormentas de fuego) y Range Exchange (`ExchangeDirector` + hitos de Ogden/Mochi/Viktor).
- **Economía, Silos, Cultivos y Gadgets (Bloque B)**: Newbucks compartidos (deltas autoritativos), mercado de Plorts (`EconomyDirector`), Silos (`SiloStorage` / `SiloCatcher`), plantado/retirada de cultivos (`GardenCatcher` / `LandPlot`) y Gadgets (`GadgetSite`).
- **Ciencia Slime, Mundo y Rancho (Bloque C)**: Refinería, planos e inventario de gadgets (`GadgetDirector`), interruptores (`WorldStateMasterSwitch`), Oasis (`Oasis`), velocidad de comederos (`SlimeFeeder`), pausa independiente sin congelar `Time.timeScale` y avance de tiempo al dormir (`TimeDirector.FastForwardTo`).

---

## Documentación adicional

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): arquitectura técnica, protocolo binario (`PacketType` 1–49, `ProtocolVersion = 4`), flujo de red y parches Harmony.
- [docs/ROADMAP.md](docs/ROADMAP.md): bloques completados y próximos pasos (`v0.4.0` completado -> `v0.5.0` Multi-`RegionSetId`, Ranchos Instanciados y `WorldRules`).
