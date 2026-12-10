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
- **v0.3.2 (`ProtocolVersion = 3`) — Hardening de Red, Concurrencia y Arreglos de Base del Motor [COMPLETADO]**
  - Sub-lotes `ActorStateBatch` seguros para MTU (máx. 20 actores/paquete) para mantener tráfico UDP `Unreliable` real sin head-of-line blocking.
  - Envío de `WorldSaveData` devuelto al hilo principal tras compresión GZip en `ThreadPool`.
  - Limpieza de peers Relay al desconectarse el servidor de salas, fixes de NRE/fuga en `RelayServer`, guardia post-`Shutdown` en `NetworkManager.Update` y reemplazo limpio de peers obsoletos al reconectar con el mismo `PlayerUUID`.
  - Filtrado de actores por `RegionSetId`, visibilidad de objetos sujetos por Vacpack para 3+ jugadores, supresión de gravedad en Host bajo ownership remoto y validación de `RegionSetId` en botón `TP`.
  - Deltas autoritativos para `CurrencySync` y `KeysSync`, sincronización de retirada de cultivos (`LandPlot.DestroyAttached`), juguetes/ecos en `IsSyncableIdent`, cooldown en `SceneRegistry`, recarga segura de sidecar `.srmp` al iniciar Host desde menú, limpieza de mejoras heredadas del Host en Cliente y activación de animaciones extendidas de Beatrix (`animFlags` + `syncedVel`).
  - **Arreglos de base sobre Slime Rancher (retrocompatibles con `ProtocolVersion = 3`)**:
    - Fix crítico en `LiteNetLibTransport`: `_nextPeerId` arranca en `2` (el Host es siempre `#1`), corrigiendo la colisión `PlayerId == 1` bajo UDP que descartaba `PlayerTransform` en ambos sentidos y congelaba la posición del Cliente en el Host.
    - `SceneRegistry` y `ActorSyncModule` migrados a consultas `O(1)` directas sobre `GameModel` (elimina `FindObjectsOfType` en runtime y corrige misses en objetos/actores hibernados).
    - Indexación y despertar seguro de marionetas hibernadas en Cliente (`RegionMember.UpdateRegionMembership(true)` sin corromper `hibernating`/DOTween al cargar) manteniendo cobertura completa de `GameModel.AllActors()` en Host.
    - Bloqueo nativo `SlimeSubbehaviourPlexer.RegisterBehaviorBlocker()`/`UnregisterBehaviorBlocker()` en Host (con restauración segura en release/disconnect/timeout/destroy/reset), quitando el chequeo por slime en cada `FixedUpdate`.
    - Bloqueo de `CellDirector.Update`/`Despawn`, `SlimeEmotions.RegistryUpdate`, `SlimeFaceAnimator.RegistryUpdate`, `SlimeFeral.RegistryUpdate`, `SpawnerTrigger.OnTriggerEnter`, `DirectedActorSpawner.CanSpawnSomething`, rechazo de spawns locales fantasma en Cliente y cola `_deferredRemoteDestroys` + tombstone en `DestroyRemoteActor`.
    - Sincronización de expresiones faciales de slimes (21 estados: Happy, Angry, Hungry, Starving, Scared, Elated, Feral, Chomp, etc.) y estado/aura Feral empaquetados en el byte `resState` (`0x80 | expr | feral | glitch`) sin romper `ProtocolVersion = 3`, más corrección de orientación del vórtice `vacFX` en `RemotePlayerAvatar` usando la base real de `vacOrigin.transform.up`.
    - `PuppetActor` migrado a bucle de interpolación centralizado en `ActorSyncModule.TickClientPuppets` + ownership dirigido por eventos en `Vacuumable.capture`/`release`/`SetHeld` + `WeaponVacuum.ExpelHeld` (animación/velocidad exacta en el mismo frame) + `TimeDirector.Unpause`.
- **v0.4.0 (`ProtocolVersion = 4`) — Capa 2: Persistencia, Continuidad y Compresión de Protocolo**
  - **Enfoque "desde la base" en protocolo y motor**:
    - Compresión ~70% de `ActorStateBatch` (de ~53 B/actor a ~16 B/actor: `ident` solo en spawn, `regionSetId` en cabecera, `actorId` compacto, posiciones cuantizadas/relativas, rotación *smallest-three* 4 B y bitmask para `ProduceModel` → ~65–75 actores por paquete UDP).
    - Sincronización unificada de `WorldModel` (`econSeed`, `marketSaturation`, clima y tormentas de fuego del Desierto de Cristal) + `GameModel.nextActorId` en el heartbeat de tiempo (reemplazando el offset `+100_000_000L` en Cliente).
    - Desacoplar en el Host la deshibernación de física/colisiones frente al renderizado (`Region.Unproxy` sin `MeshRenderer`/`ParticleSystem` para regiones solo remotas).
  - Replicación P2P periódica del `.sav` + `.srmp` (incluyendo perfil del Host y `LastHostPlayerUuid`) con `SaveVersion` incremental en hilo secundario.
  - Migración de Host en caliente sin recargar escena apoyada en `GameModel` coherente + `SessionAuthority.GetNextAuthorityCandidate()` y traspaso de sala en `RelayServer`.
  - Sincronización en la Nube opcional (toggle al crear mundo) con `GET /latest/{WorldUUID}`, `POST /upload`, `WorldToken` y detección de conflicto (`BaseVersion`).
- **v0.5.0 (`ProtocolVersion = 5`) — Capa 3: Multi-`RegionSetId`, Ranchos Instanciados y WorldRules**
  - Romper el límite single-player de 1 solo `RegionSetId` en `RegionRegistry`/`RegionLoader` (mantener refCounts independientes por `RegionSetId` activo mientras haya jugadores en distintas zonas como Rancho vs. Mochi/Ogden/Viktor).
  - Ranchos instanciados por jugador (hidratación en sitio al entrar/teletransportarse, hibernación de ranchos vacíos, permisos de visita).
  - Sistema centralizado de modificadores de partida (`WorldRules`).
- **v0.6.0+ -> v1.0.0 — UI Nativa UGUI y Release Público**
  - Reemplazar `OnGUI` por menús integrados en la estética UGUI de Slime Rancher 1.
  - Empaquetado limpio para GitHub Releases (`SlimeRancherMP.dll` + `README.md`).
