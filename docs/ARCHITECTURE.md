# Arquitectura Técnica de SlimeRancherMP (v0.3.1)

## 1. Visión general ("La partida no es de nadie")

`SlimeRancherMP` desacopla la **autoridad temporal de simulación** (`SessionAuthority`) de la **identidad persistente** de jugadores y mundos (`PlayerUUID`, `WorldUUID`, `WorldToken`, `InstanceId`), sobre una abstracción `ITransport` (`ProtocolVersion = 3`, tamaño máximo de paquete `16 MB`).

- **Autoridad actual (`SessionAuthority.IsLocalAuthority`)**: ejecuta la IA de slimes, spawners, ciclos de recursos, comederos, colectores y Gordos. Emite lotes espaciales (`ActorStateBatch`) filtrados por `InstanceId` usando buffers reutilizables sin presión de GC.
- **Cliente (`SessionAuthority.IsClientMode`)**: recibe el `SavedGame` comprimido con GZip (`WorldSaveData`, compresión en hilo secundario), lo carga en memoria mediante `FileStorageProvider` parcheado (sin tocar partidas locales), mantiene los **mismos `ActorId`** en `GameModel` mediante `InstantiateActor(long, ...)` y conserva su inventario/mejoras personales vía `PlayerProfileSync` por `PlayerUUID`.

---

## 2. Estructura de carpetas

```text
SlimeRancherMP/
├── Plugin.cs                          # Entrada BepInEx, PlayerUUID persistente, config y Harmony
├── build.ps1                          # Compilación con csc.exe (C# 5.0) y deploy
├── SlimeRancherMP.csproj              # Definición de proyecto y referencias
├── Core/
│   ├── SessionIdentity.cs             # PlayerUUID, WorldMetadata (WorldUUID/Token/SaveVersion), InstanceId
│   ├── SessionAuthority.cs            # Autoridad temporal, lista ordenada por JoinSeq para migración
│   └── SceneRegistry.cs               # Caché de parcelas, silos, comederos, puertas, gordos y gadgets
├── Net/
│   ├── PacketType.cs                  # Enum PacketType (1..43)
│   ├── NetPacket.cs                   # ProtocolVersion=3, PacketWriter con pooling (Rent/Dispose)
│   ├── ITransport.cs                  # Interfaz de transporte (LiteNetLib UDP / TCP LAN)
│   ├── LiteNetLibTransport.cs         # Transporte UDP con chunking, NAT punchthrough y relay fallback
│   ├── NetworkTransport.cs            # Implementación TCP length-prefixed de ITransport (LAN)
│   └── NetworkManager.cs              # Handshake con UUIDs, salas online/LAN, roster, ping y chat
├── Game/
│   ├── WorldSyncController.cs         # Coordinador modular (~260 líneas) y guard reentrante de remoto
│   ├── PuppetActor.cs                 # Interpolación de actores en Cliente y ownership de Vacpack
│   ├── RemotePlayerAvatar.cs          # Prefab oficial de Beatrix + animación procedural + filtro InstanceId
│   └── Sync/
│       ├── ActorSyncModule.cs         # Actores unificados por ActorId, lotes espaciales sin GC y ownership
│       ├── RanchModule.cs             # Parcelas, mejoras, silos, comederos, mercado, gadgets y Newbucks HUD
│       ├── WorldProgressModule.cs     # Llaves, puertas, Gordos, cápsulas, puzles, refinería, oasis y tiempo
│       ├── SaveSyncModule.cs          # SavedGame + compresión GZip en ThreadPool + WorldSnapshot
│       ├── PlayerProfileModule.cs     # Vacpack, mejoras y posición por PlayerUUID
│       └── RemoteRegionModule.cs      # Deshibernación y des-proxy de regiones por jugador remoto en Host
├── Patches/
│   └── GamePatches.cs                 # Parches Harmony (incluye bloqueo de freeze Time.timeScale en pausa MP)
├── UI/
│   └── MultiplayerUI.cs               # Menú F10 (Sala Online / UDP / TCP), chat Y, HUD y QA
├── RelayServer/
│   ├── Program.cs                     # Servidor Rendezvous/NAT Punchthrough/Relay UDP (puerto 27016)
│   └── build-relay.ps1                # Compilación standalone con csc.exe
├── lib/
│   └── LiteNetLib.dll                 # Embebido como recurso en SlimeRancherMP.dll
└── docs/
    ├── ARCHITECTURE.md
    └── ROADMAP.md
```

---

## 3. Protocolo de paquetes (`PacketType`, v3)

| Rango | Paquetes | Propósito |
| :--- | :--- | :--- |
| `1–6, 39` | `Handshake`, `HandshakeAck`, `HandshakeRejected`, `PlayerJoined`, `PlayerLeft`, `PlayerTransform`, `ChatMessage` | Sesión con `PlayerUUID`/`WorldUUID`/`JoinSeq`, `InstanceId` y rechazo explícito de versión |
| `7–8, 14–15` | `WorldTimeSync`, `CurrencySync`, `Ping`, `Pong` | Hora del mundo, Newbucks compartidos (con delta HUD) y latencia |
| `9–11, 16–21` | `ActorSpawned`, `ActorStateBatch`, `ActorDestroyed`, `ClientSpawnActorRequest`, `ClientDestroyActorRequest`, `ActorClaimOwnership`, `ActorReleaseOwnership`, `ActorClientUpdate` | Sincronización espacial de actores por `InstanceId` con `ActorId` unificados |
| `12–13` | `PlotReplaced`, `PlotUpgraded` | Construcción y mejoras de parcelas por `InstanceId` |
| `18, 22` | `WorldSnapshot`, `WorldSaveData` | Carga inicial de partida del mundo (`WorldUUID` + `SaveVersion` + `SavedGame` GZip) |
| `23–27` *(Bloque A)* | `KeysSync`, `DoorStateSync`, `GordoSync`, `TreasurePodOpened`, `PuzzleSlotFilled` | Llaves, puertas, Gordos, cápsulas y puzles |
| `28–33` *(Bloque B)* | `PlortSold`, `MarketSync`, `SiloSync`, `GadgetPlaced`, `GadgetRemoved`, `GadgetRotated` | Mercado de plorts, silos y sitios de gadgets |
| `34–38` *(Bloque C)* | `GadgetsInventorySync`, `SwitchStateSync`, `OasisLiveSync`, `FeederSpeedSync`, `TimeFastForward` | Refinería/planos/gadgets, interruptores, oasis, comedero y dormir |
| `40–41` *(v0.3.0)* | `PlayerProfileSync`, `InstanceChanged` | Perfil personal por `PlayerUUID` y cambio de instancia |

---

## 4. Decisiones clave y restricciones técnicas

1. **Compilador C# 5.0 (`csc.exe` v4.0.30319)**:
   Todas las ediciones deben respetar C# 5.0 (sin `$""`, `?.`, `=>`, `out var`, `nameof()`).
2. **Guard reentrante de aplicación remota**:
   `WorldSyncController.BeginApplyingRemote()` / `EndApplyingRemote()` usa contador de profundidad (`_applyingRemoteDepth`) para evitar resets prematuros en llamadas anidadas.
3. **Pausa independiente sin congelar simulación**:
   `TimeDirector.Pause` mantiene `Time.timeScale = 1f` cuando `SessionAuthority.IsSessionActive` está activo, permitiendo abrir el menú `Esc` sin detener la física ni desincronizar a los demás jugadores.
4. **`ActorId` unificados para Migración de Host**:
   `ActorSyncModule.EnsurePuppetActor` invoca `GameModel.InstantiateActor(long actorId, ...)` vía reflexión cacheada para garantizar que Host y Clientes compartan exactamente los mismos `ActorId` dentro de `GameModel.AllActors()`.
