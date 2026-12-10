# Arquitectura Técnica de SlimeRancherMP (v0.3.2)

## 1. Visión general ("La partida no es de nadie")

`SlimeRancherMP` desacopla la **autoridad temporal de simulación** (`SessionAuthority`) de la **identidad persistente** de jugadores y mundos (`PlayerUUID`, `WorldUUID`, `WorldToken`, `InstanceId`), sobre una abstracción `ITransport` (`ProtocolVersion = 3`, tamaño máximo de paquete `16 MB`).

- **Autoridad actual (`SessionAuthority.IsLocalAuthority`)**: ejecuta la IA de slimes, spawners, ciclos de recursos, comederos, colectores y Gordos. Emite lotes espaciales (`ActorStateBatch`, máx. 20 actores/paquete UDP `Unreliable`) escaneando `GameModel.AllActors()` por `InstanceId` y `RegionSetId` sin presión de GC, y pausa la IA de slimes bajo ownership remoto mediante `SlimeSubbehaviourPlexer.RegisterBehaviorBlocker()`.
- **Cliente (`SessionAuthority.IsClientMode`)**: recibe el `SavedGame` comprimido con GZip (`WorldSaveData`, compresión en hilo secundario con envío devuelto al hilo principal), lo carga en memoria mediante `FileStorageProvider` parcheado (sin tocar partidas locales), mantiene los **mismos `ActorId`** en `GameModel` mediante `InstantiateActor(long, ...)`, bloquea simulación/despawns/emociones locales (`CellDirector`, `SlimeEmotions`, `SlimeSubbehaviourPlexer`, etc.), gestiona ownership de Vacpack dirigido por eventos (`Vacuumable.capture`/`release`/`SetHeld`) con bucle de interpolación centralizado en `ActorSyncModule`, y conserva su inventario/mejoras personales vía `PlayerProfileSync` por `PlayerUUID`.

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
│   └── SceneRegistry.cs               # Caché O(1) respaldado por GameModel (incluye objetos hibernados)
├── Net/
│   ├── PacketType.cs                  # Enum PacketType (1..43)
│   ├── NetPacket.cs                   # ProtocolVersion=3, PacketWriter con pooling (Rent/Dispose)
│   ├── ITransport.cs                  # Interfaz de transporte (LiteNetLib UDP / TCP LAN)
│   ├── LiteNetLibTransport.cs         # Transporte UDP con chunking, NAT punchthrough y relay fallback
│   ├── NetworkTransport.cs            # Implementación TCP length-prefixed de ITransport (LAN)
│   └── NetworkManager.cs              # Handshake con UUIDs, salas online/LAN, roster, ping y chat
├── Game/
│   ├── WorldSyncController.cs         # Coordinador modular y guard reentrante de aplicación remota
│   ├── PuppetActor.cs                 # Estado de marioneta en Cliente (tick centralizado + eventos Vacuumable)
│   ├── RemotePlayerAvatar.cs          # Prefab oficial de Beatrix + animación procedural + filtro InstanceId
│   └── Sync/
│       ├── ActorSyncModule.cs         # Actores unificados, wake de RegionMember, tick de puppets y RegisterBehaviorBlocker
│       ├── RanchModule.cs             # Parcelas, mejoras, silos, comederos, mercado, gadgets y Newbucks HUD
│       ├── WorldProgressModule.cs     # Llaves, puertas, Gordos, cápsulas, puzles, refinería, oasis y tiempo
│       ├── SaveSyncModule.cs          # SavedGame + compresión GZip en ThreadPool + WorldSnapshot
│       ├── PlayerProfileModule.cs     # Vacpack, mejoras y posición por PlayerUUID
│       └── RemoteRegionModule.cs      # Deshibernación y des-proxy de regiones por jugador remoto en Host
├── Patches/
│   └── GamePatches.cs                 # Parches Harmony (pausa MP, bloqueo CellDirector/SlimeEmotions, eventos Vacuumable)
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
   `TimeDirector.Pause` y `TimeDirector.Unpause` mantienen `Time.timeScale = 1f` cuando `SessionAuthority.IsSessionActive` está activo, evitando congelamientos o parpadeos a `0` al abrir/cerrar `Esc`.
4. **`ActorId` unificados y consultas `O(1)` sobre `GameModel`**:
   `ActorSyncModule.EnsurePuppetActor` invoca `GameModel.InstantiateActor(long actorId, ...)` vía reflexión cacheada para mantener los mismos `ActorId` en todos los peers. `SceneRegistry` y `ActorSyncModule` consultan directamente los diccionarios de `GameModel` (`AllLandPlots`, `AllDoors`, `AllGordos`, `AllPods`, `AllSlots`, `AllSwitches`, `AllOases`, `AllGadgetSites`, `GetActorModel`, `AllActors`) en `O(1)` — evitando `FindObjectsOfType` y resolviendo también objetos en regiones hibernadas.
5. **Integración nativa con los subsistemas del motor ("arreglar desde la base")**:
   - **Despertar limpio de marionetas hibernadas (`RegionMember.UpdateRegionMembership(true)`)**: `ActorSyncModule` no manipula `Rigidbody`/`Vacuumable`/`ResourceCycle` de actores hibernados al indexarlos en carga y, cuando una marioneta remota recibe posición dentro de una región activa del Cliente, invoca `RegionMember.UpdateRegionMembership(true)` para deshibernarla con sus renderers/colliders intactos. En el Host, `FillSortedNearbyActors` escanea `GameModel.AllActors()` sin GC (< 0,05 ms) para no perder nunca slimes en el aire, en bordes de corral o de mods fuera de `Region.bounds`.
   - **Bloqueo nativo de IA en Host**: al ceder ownership temporal al Cliente, el Host llama a `SlimeSubbehaviourPlexer.RegisterBehaviorBlocker()` / `UnregisterBehaviorBlocker()` y restaura gravedad/bloqueo en release, timeout, desconexión, destrucción o `Reset()`, eliminando comprobaciones Harmony por cada slime en `FixedUpdate`.
   - **Simulación limpia en Cliente y caras/estados de slimes**: `CellDirector.Update`/`Despawn`, `SlimeEmotions.RegistryUpdate`, `SlimeFaceAnimator.RegistryUpdate`, `SlimeFeral.RegistryUpdate`, `SpawnerTrigger.OnTriggerEnter` y `DirectedActorSpawner.CanSpawnSomething` quedan bloqueados en Cliente. El byte `resState` de `ActorSpawned`/`ActorStateBatch` (antes `255` en slimes, 100% retrocompatible con `ProtocolVersion = 3`) codifica con el bit `0x80` la expresión facial viva (`SlimeFaceAnimator.currState.facialExpression`, 21 expresiones), `isFeral` (aura feral vía `SlimeFeral.SetFeral`/`ClearFeral`) e `isGlitch`. Cualquier instanciación local no autorizada de un actor sincronizable fuera de `IsLoadingGame`/`IsApplyingRemote`/`IsClientExpelling` se descarta de inmediato, y los paquetes `ActorDestroyed` recibidos mientras el Cliente carga se difieren (`_deferredRemoteDestroys`) con tombstone anti-resurrección UDP.
   - **Alineación exacta de `vacFX` en `RemotePlayerAvatar`**: al clonar `WeaponVacuum.vacFX`, el offset rotacional `_vacFxBaseLocalRot` se calcula en espacio mundo respecto al eje real de succión (`vacOrigin.transform.up`), compensando las rotaciones intermedias de `vac shape` para que el vórtice salga alineado con el cañón.
   - **Puppets centralizados y dirigidos por eventos**: `PuppetActor` no usa `MonoBehaviour.Update()` individual; `ActorSyncModule.TickClientPuppets` interpola solo puppets activos/despiertos en un bucle único y los hooks `Vacuumable.capture`/`release`/`SetHeld` + `WeaponVacuum.ExpelHeld` disparan transiciones de ownership y animación de disparo en el mismo frame.
