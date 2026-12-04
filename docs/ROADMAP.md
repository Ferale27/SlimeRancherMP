# Roadmap de SlimeRancherMP

## Completado

- **v0.2.0 Core (Host-authoritative)**
  - Conexión directa del Cliente desde el menú principal recibiendo el `SavedGame` completo en memoria (`WorldSaveData`).
  - Bloqueo de simulación autónoma en Cliente (`DirectedActorSpawner`, `SpawnResource`, `SlimeSubbehaviourPlexer`, `ChickenRandomMove`, `ResourceCycle`, `SlimeEat`).
  - `PuppetActor` con ownership temporal de Vacpack y tombstones anti-duplicación.
  - `Application.runInBackground = true` para pruebas en múltiples ventanas.
  - **Herramientas QA (`UI/MultiplayerUI.cs`)**: ventana desplegable desde `F10` con botones de `+1000 Newbucks`, `+1 Llave`, spawn rápido delante del jugador, teletransporte a Gordo/TreasurePod/Puerta cerrada, `+10 Refinería` y avance de tiempo `+6h`.
- **Avatar Oficial de Beatrix**
  - Modelo oficial extraído de `RanchHouseUI.beatrixPrefab` sin bloques residuales y con animaciones procedurales `Bip001` + rayo de succión.
- **Bloque A — Progreso y Exploración**
  - Llaves compartidas (`PlayerState.AddKey` / `SpendKey`), puertas (`AccessDoor.CurrState`), Gordos (`GordoEat.SetEatenCount` sin recompensas duplicadas en Cliente), `TreasurePod.Activate` y `PuzzleSlot.OnFilledChanged`.
- **Bloque B — Economía, Silos y Gadgets**
  - Mercado de Plorts (`EconomyDirector.RegisterSold` y `ResetPrices` / `marketSaturation`).
  - Silos (`SiloStorage.MaybeAddIdentifiable` y `SiloCatcher.Remove`, con respaldo en `LandPlotModel.siloAmmo`).
  - Gadgets (`GadgetSite`: colocación, retirada y rotación).
- **Bloque C — Ciencia Slime y Mundo**
  - Refinería, planos e inventario de gadgets (`GadgetDirector` / `GadgetsModel`).
  - Interruptores del mundo (`WorldStateMasterSwitch.SetStateForAll`) y Oasis (`Oasis.SetLive`).
  - Comedero y colector de corrales (`SlimeFeeder.SetFeederSpeed`, bloqueo en Cliente de `ProcessFeedOperation` y `PlortCollector.StartCollection`) y avance de tiempo al dormir (`TimeDirector.FastForwardTo`).

### Hallazgos de pruebas en vivo (v0.2.0) — Resueltos en v0.3.0
- `CurrencySync`: ahora aplica delta con `PlayerState.AddCurrency(..., CoinsType.NORM)` / `SpendCurrency` para disparar la animación `+N` en el HUD.
- Pausa local (`Esc`): parcheado `TimeDirector.Pause` + guardia en `WorldSyncController.Update` para mantener `Time.timeScale = 1f` en multijugador.
- Botón QA de spawn en Cliente: ahora solicita el spawn a la Autoridad vía `RequestHostSpawnActor`.

- **v0.3.0 (`ProtocolVersion = 3`) — Refactor de Cimientos ("La partida no es de nadie") [COMPLETADO]**
  - `Core/SessionIdentity.cs` y `Core/SessionAuthority.cs`: `PlayerUUID` persistente en config, `WorldMetadata` (`WorldUUID`, `WorldToken`, `SaveVersion`), autoridad desacoplada y lista determinista por `JoinSeq`.
  - `Core/SceneRegistry.cs`: caché por `(InstanceId, Id)` eliminando `FindObjectsOfType` en runtime.
  - `Net/ITransport.cs`, `Net/PacketPool` (`PacketWriter.Rent()`), `HandshakeRejected`, `InstanceId` en `PlayerTransform`/actores/rancho.
  - `Game/Sync/*`: división de `WorldSyncController.cs` en `ActorSyncModule`, `RanchModule`, `WorldProgressModule`, `SaveSyncModule` (GZip en `ThreadPool`) y `PlayerProfileModule` (Vacpack/mejoras por `PlayerUUID`).
  - `ActorId` unificados en Cliente mediante `GameModel.InstantiateActor(long, ...)`.
  - Carga de regiones multi-jugador en Host (`RemoteRegionModule` + reparto justo por jugador en `ActorSyncModule`) para simular slimes, recursos y cajas allá donde explore cada jugador dentro del mismo `RegionSetId`.
- **v0.3.1 (`ProtocolVersion = 3`) — Online Plug-and-Play + Ornamentos [COMPLETADO]**
  - Transporte UDP `LiteNetLibTransport : ITransport` (`LiteNetLib.dll` embebida en `SlimeRancherMP.dll`): canales `ReliableOrdered`, `Sequenced` (`PlayerTransform`) y `Unreliable` (`ActorStateBatch`), con fragmentación automática para `WorldSaveData`.
  - Conexión online por **Código de Sala**, **NAT Punchthrough** y **Relay UDP automático de respaldo** (`RelayServer/` autohospedable en puerto `27016`), manteniendo `UDP Directo` y `TCP LAN` en el menú `F10`.
  - Sincronización de ornamentos (`Identifiable.IsOrnament`) preservando `_defaultUseGravity` en `PuppetActor`.
- **v0.4.0 (`ProtocolVersion = 4`) — Capa 2: Persistencia y Continuidad**
  - Replicación P2P periódica del `.sav` con `SaveVersion` incremental en hilo secundario.
  - Migración de Host en caliente sin recargar escena.
  - Sincronización en la Nube opcional (toggle al crear mundo) con `GET /latest/{WorldUUID}`, `POST /upload`, `WorldToken` y detección de conflicto (`BaseVersion`).
- **v0.5.0 (`ProtocolVersion = 5`) — Capa 3: Ranchos Instanciados y WorldRules**
  - Ranchos instanciados por jugador (hidratación en sitio al entrar/teletransportarse, hibernación de ranchos vacíos, permisos de visita).
  - Sistema centralizado de modificadores de partida (`WorldRules`).
- **v0.6.0+ -> v1.0.0 — UI Nativa UGUI y Release Público**
  - Reemplazar `OnGUI` por menús integrados en la estética UGUI de Slime Rancher 1.
  - Empaquetado limpio para GitHub Releases (`SlimeRancherMP.dll` + `README.md`).
