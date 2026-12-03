# Arquitectura Técnica de SlimeRancherMP

## 1. Visión general

`SlimeRancherMP` utiliza un modelo **Host-authoritative** sobre TCP con framing por longitud (`NetPacket`, `ProtocolVersion = 2`, tamaño máximo de paquete `16 MB`).

- **Host**: ejecuta la IA de slimes, spawners, ciclos de recursos, comederos, colectores y Gordos. Emite snapshots periódicos de actores cercanos (`ActorStateBatch`) y eventos fiables para cambios de estado.
- **Cliente**: al conectarse, recibe el `SavedGame` del Host comprimido con GZip (`WorldSaveData`), lo carga en memoria mediante `FileStorageProvider` parcheado (sin leer ni sobrescribir archivos del disco local) y bloquea sus sistemas autónomos locales (*Client Simulation Lock*).

---

## 2. Estructura de carpetas

```text
SlimeRancherMP/
├── Plugin.cs                   # Entrada BepInEx, config, Application.runInBackground y Harmony.PatchAll
├── build.ps1                   # Compilación con csc.exe (C# 5.0) y copia a BepInEx\plugins
├── SlimeRancherMP.csproj       # Definición de proyecto y referencias a Unity/BepInEx/Assembly-CSharp
├── Net/
│   ├── PacketType.cs           # Enum PacketType (1..38)
│   ├── NetPacket.cs            # PacketWriter / PacketReader y framing binario
│   ├── NetworkTransport.cs     # TcpListener / TcpClient (NoDelay=true) y cola main-thread
│   └── NetworkManager.cs       # Handshake, roster, ping/RTT, chat y enrutado de paquetes
├── Game/
│   ├── WorldSyncController.cs  # Estado mundial, WorldSaveData, actores, Rancho, Bloques A/B/C
│   ├── PuppetActor.cs          # Interpolación de actores en Cliente y ownership al aspirar/soltar
│   └── RemotePlayerAvatar.cs   # Prefab oficial de Beatrix (RanchHouseUI) + animación procedural Bip001
├── Patches/
│   └── GamePatches.cs          # Todos los parches Harmony (clase marcada con [HarmonyPatch])
├── UI/
│   └── MultiplayerUI.cs        # Menú F10, chat rápido Y y HUD de sesión
└── docs/
    ├── ARCHITECTURE.md
    └── ROADMAP.md
```

---

## 3. Protocolo de paquetes (`PacketType`)

| Rango | Paquetes | Propósito |
| :--- | :--- | :--- |
| `1–6` | `Handshake`, `HandshakeAck`, `PlayerJoined`, `PlayerLeft`, `PlayerTransform`, `ChatMessage` | Sesión, roster y movimiento de jugadores |
| `7–8, 14–15` | `WorldTimeSync`, `CurrencySync`, `Ping`, `Pong` | Hora del mundo, Newbucks compartidos y latencia |
| `9–11, 16–21` | `ActorSpawned`, `ActorStateBatch`, `ActorDestroyed`, `ClientSpawnActorRequest`, `ClientDestroyActorRequest`, `ActorClaimOwnership`, `ActorReleaseOwnership`, `ActorClientUpdate` | Sincronización espacial de actores y propiedad temporal de Vacpack |
| `12–13` | `PlotReplaced`, `PlotUpgraded` | Construcción y mejoras de parcelas del rancho |
| `18, 22` | `WorldSnapshot`, `WorldSaveData` | Carga inicial de partida del Host en memoria (`SavedGame` GZip) |
| `23–27` *(Bloque A)* | `KeysSync`, `DoorStateSync`, `GordoSync`, `TreasurePodOpened`, `PuzzleSlotFilled` | Llaves, puertas, Gordos, cápsulas y puzles |
| `28–33` *(Bloque B)* | `PlortSold`, `MarketSync`, `SiloSync`, `GadgetPlaced`, `GadgetRemoved`, `GadgetRotated` | Mercado de plorts, silos y sitios de gadgets |
| `34–38` *(Bloque C)* | `GadgetsInventorySync`, `SwitchStateSync`, `OasisLiveSync`, `FeederSpeedSync`, `TimeFastForward` | Refinería/planos/gadgets, interruptores, oasis, comedero y dormir |

---

## 4. Decisiones clave y restricciones técnicas

1. **Compilador C# 5.0 (`csc.exe` v4.0.30319)**:
   Todas las ediciones deben respetar C# 5.0 (sin interpolación `$""`, `?.`, `=>`, `out var`, `nameof()`).
2. **HarmonyX `PatchAll(Assembly)`**:
   En `0Harmony.dll` incluido con BepInEx 5.4.23.6, `PatchAll` ignora clases que no tengan `[HarmonyPatch]` en la declaración de la clase (`GamePatches`).
3. **Parches de guardado virtual en Cliente (`FileStorageProvider`)**:
   Al recibir `WorldSaveData`, el Cliente intercepta `HasGameData`, `GetGameId` y `GetGameData` para el ID virtual `"__SRMP_REMOTE_GAME__"` y bloquea `AutoSaveDirector.SaveAllNow` / `SaveGame` en modo Cliente para no corromper las partidas locales.
4. **Vacpack del Cliente sin duplicación (`WeaponVacuum.Expel`)**:
   `WeaponVacuum.Expel` recibe el *prefab* del inventario en `toExpel`, no la instancia creada. El parche captura el objeto instanciado dentro de `GameModel.InstantiateActor` mientras `IsClientExpelling` está activo, lo destruye localmente de forma limpia y solicita al Host su spawn autoritativo (`ClientSpawnActorRequest`).
5. **Avatar de Beatrix (`RemotePlayerAvatar`)**:
   Clona `RanchHouseUI.beatrixPrefab` (`BeatrixWithCamSetup`), elimina `Camera`, `AudioListener`, `Light`, `Canvas` y `Collider`, normaliza la escala a altura `1.72` y aplica animaciones procedurales sobre los huesos `Bip001` en `LateUpdate()`.
