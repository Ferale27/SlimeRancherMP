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

### Hallazgos de pruebas en vivo (v0.2.0)
- TPs de QA, avance de tiempo (`+6h`) y bloqueo de spawn directo en Cliente funcionan según lo esperado.
- **Pendiente de corregir**:
  - `CurrencySync`: `PlayerModel.SetCurrency` sincroniza el saldo pero no dispara la animación `+N` en el HUD del otro jugador (aplicar delta vía `AddCurrency`/`SpendCurrency`).
  - **Pausa local (`Esc`)**: actualmente congela `Time.timeScale = 0` solo en quien pausa; en sesión multijugador debe bloquearse la congelación de `Time.timeScale`.

---

## Plan de Versiones y Próximos Pasos

- **v0.3.0 (`ProtocolVersion = 3`) — Refactor de Cimientos ("La partida no es de nadie")**
  - Identidad persistente y autoridad desacoplada: `PlayerUUID`, `WorldUUID`, `WorldToken`, `SessionAuthority` (`IsLocalAuthority`, orden determinista `JoinSeq`).
  - Unificación de `ActorId` autoritativo en `GameModel.InstantiateActor(long actorId, ...)` en Cliente para habilitar migración de host.
  - Etiquetado de `InstanceId` (`"World"` vs `PlayerUUID`) en paquetes y filtro espacial/avatares por instancia.
  - Separación de `PlayerProfile` (Vacpack/mejoras por `PlayerUUID`) frente al `SavedGame` del mundo.
  - `ITransport` + pooling de `PacketWriter`/`PacketReader` (cero GC en 15-20 Hz) + integración base de **LiteNetLib** (UDP + código de sala / NAT punchthrough / relay).
  - Registro de escena `SceneRegistry` (eliminar `FindObjectsOfType` en runtime), trocear `WorldSyncController.cs` en módulos y bloquear `Time.timeScale = 0` en pausa MP.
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
