# SlimeRancherMP (v0.4.0)

Mod cooperativo **desacoplado de Steam** con **migración de host en caliente**, replicación P2P/nube y arquitectura preparada para ranchos instanciados para **Slime Rancher 1** usando **BepInEx 5.4**, **HarmonyX** y **LiteNetLib (UDP)**.

La simulación es dirigida por una autoridad temporal (`SessionAuthority`) y cada jugador/mundo cuenta con identificadores persistentes (`PlayerUUID`, `WorldUUID`, `InstanceId`). El **Cliente** carga la partida en memoria sin tocar sus archivos locales, conserva su inventario/mejoras personales por `PlayerUUID` (persistidos en sidecar `.srmp` v2) y, si el Host se desconecta, puede asumir la autoridad **en caliente sin recargar escena** guardando en un slot local dedicado (`SRMP_<ShortWorldId>`).

---

## Instalación rápida (para jugadores — 2 minutos)

1. **Instala BepInEx 5 (x64)** *(solo la primera vez)*:
   - Descarga `BepInEx_win_x64_5.4.23.2.zip` desde [BepInEx Releases](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2).
   - Descomprímelo en la carpeta de Slime Rancher (donde está `SlimeRancher.exe`; en Steam: clic derecho en el juego → *Administrar* → *Ver archivos locales*).
2. **Instala `SlimeRancherMP`**:
   - Descarga **`SlimeRancherMP-v0.4.0.zip`** desde la sección [Releases](https://github.com/Ferale27/SlimeRancherMP/releases) y descomprímelo.
   - Haz doble clic en **`Instalar-SlimeRancherMP.bat`** (o copia la carpeta `BepInEx` dentro de la carpeta del juego).
3. **Abre el juego y pulsa `F10`** para abrir el menú Multiplayer.

---

## Modos de conexión por internet (`F10`) — Sin pagar servidores

1. **Steam (recomendado si ambos jugáis en Steam — atraviesa 100% CGNAT)**:
   - Usa los Lobbies y el P2P/Relay nativo de Steamworks del propio Slime Rancher (`AppID 433340`, sin Spacewar ni servidores externos).
   - Host: entra a tu partida → `F10` → pestaña **Steam** → **Crear en Steam** → **Invitar Amigos de Steam** (o copia el Código Steam).
   - Amigo: acepta la invitación en Steam (o clic derecho → *Unirse a partida*) o pega el Código Steam en `F10` → **Unirse**.
2. **P2P Directo Sin Servidor (IPv6 / UPnP / STUN Hole Punching + Auto-VPN)**:
   - Ideal si alguno juega en **Epic / GOG / Game Pass** o quieres conectar sin Steam y sin servidor propio.
   - Host: `F10` → pestaña **P2P Directo** → **Crear Host P2P** → espera 2 s (analiza IPv6, UPnP, STUN y VPN) y copia **Tu Código Host (`SRMP-...`)**.
   - Amigo: en el menú principal, `F10` → **P2P Directo** → pega el código → **Unirse P2P**.
     - Si tenéis **IPv6 global** (muchas operadoras con CGNAT IPv4 lo incluyen), **UPnP** o **VPN**, conecta directo al instante.
     - Si estáis bajo **CGNAT tipo Cono**, el cliente copia **Tu Respuesta** y el Host la pega en **Resp. Cliente** → **Punch** para abrir paso UDP directo.
   - **Si ambos estáis bajo CGNAT Simétrico estricto y no usáis Steam**: instalad **Radmin VPN** o **Tailscale** (gratuitos). El mod detecta automáticamente la IP VPN en la pestaña **P2P Directo** para conectar con **Crear Host IP** / **Unirse por IP**.
3. **Sala Online (UDP + Código + NAT Punchthrough / Relay propio)**:
   - Opcional si decides autohospedar `RelayServer\bin\SlimeRancherMP.RelayServer.exe` (puerto UDP `27016`).
4. **TCP LAN (clásico)**: respaldo fiable por TCP seleccionable en la pestaña **TCP LAN** del menú `F10`.

### Controles
- **`F10`**: Abrir/cerrar menú Multiplayer (conectar, opciones de sincronización, lista de jugadores, botón **TP**, herramientas QA y chat).
- **`Y`**: Abrir chat rápido.

---

## Compilar desde código fuente (desarrolladores)

Requisitos: **Slime Rancher**, **BepInEx 5.4.x**, **HarmonyX** y **.NET Framework 4.6+ / `csc.exe`** (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`, sintaxis **C# 5.0** — sin `$""`, `?.`, `=>`, `nameof()`, `out var`).

```powershell
# Compilar mod (embebe LiteNetLib.dll y despliega a BepInEx)
powershell -ExecutionPolicy Bypass -File .\build.ps1

# Empaquetar ZIP de release para clientes (con instalador automatico)
powershell -ExecutionPolicy Bypass -File .\package-release.ps1

# (Opcional) Compilar servidor autohospedable de salas online / NAT / Relay
powershell -ExecutionPolicy Bypass -File .\RelayServer\build-relay.ps1

# (Desarrollo) Lanzar Host + Cliente lado a lado con autoconexion
powershell -ExecutionPolicy Bypass -File .\dev-launch.ps1 -Build
```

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
