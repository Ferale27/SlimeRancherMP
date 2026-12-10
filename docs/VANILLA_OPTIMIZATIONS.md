# Optimizaciones del Motor Vanilla de Slime Rancher 1 (`v0.4.1`)

Este documento detalla las optimizaciones aplicadas por `SlimeRancherMP` sobre rutas calientes del bytecode IL de `Assembly-CSharp.dll` (Slime Rancher 1) y sobre la propia capa de sincronización del mod.

## Principios de diseño

1. **Equivalencia estricta de comportamiento (100 % fiel a vanilla)**: cada parche ejecuta exactamente la misma matemática, las mismas condiciones y los mismos efectos secundarios que el código original de Monomi Park; únicamente elimina asignaciones de GC, *boxing*, búsquedas redundantes y destrucción/recreación repetitiva de `GameObject`s.
2. **Activación configurable (`A/B benchmarking`)**: todas las optimizaciones sobre el código vanilla de SR1 se aplican a través de `Patches/EngineOptimizationPatches.cs` y se pueden activar o desactivar desde `BepInEx/config/com.ferale.slimeranchermp.cfg`:
   ```ini
   [Performance]
   EnableVanillaOptimizations = true
   ```
3. **Acceso a campos privados sin reflexión en caliente (C# 5.0)**: se emplean delegados compilados mediante `DynamicMethod` (`CreateFieldGetter<T, F>` / `CreateFieldSetter<T, F>`) y `Delegate.CreateDelegate` (`Action<T>`), logrando `ldfld`/`stfld` nativos sin *boxing* ni `FieldInfo.GetValue`.
4. **Limpieza automática sin fugas**: las cachés por instancia usan `ConditionalWeakTable<TKey, TValue>`, liberando entradas automáticamente cuando Unity destruye el componente.

---

## 1. Optimizaciones sobre el motor vanilla (`Patches/EngineOptimizationPatches.cs`)

| # | Objetivo en `Assembly-CSharp.dll` | Técnica Harmony | Problema detectado en el IL vanilla | Optimización aplicada y equivalencia |
| :--- | :--- | :--- | :--- | :--- |
| 1 | `SlimeSubbehaviourPlexer.RegistryFixedUpdate` | Transpiler (2 IL) | Cada 0,25 s por cada slime activo, asigna un nuevo delegado `new Action<RaycastHit>(this.OnGroundedRaycastResultReceived)` al encolar el raycast de suelo en `RaycastBatcher`. En un rancho/Host con 250–400 slimes activos genera >1.000 delegados/s al GC. | Reemplaza `ldftn + newobj Action<RaycastHit>` por `GetOrCreateGroundedCallback(this)` respaldado por `ConditionalWeakTable`. Cero asignaciones tras la primera comprobación; misma firma y callback. |
| 2 | `FindConsumable.FindNearestConsumable(IList<Entry>, ref float)` | Transpiler (5 IL) | Dentro del bucle por candidato llama a `searchIds.TryGetValue(entry.Id, out calc)` y unos opcodes después descarta `calc` y ejecuta `searchIds[entry.Id]` de nuevo (doble hash lookup por candidato en cada pensamiento de IA). | Reemplaza la segunda consulta `searchIds[entry.Id]` por `ldloc.s` del resultado ya obtenido en `TryGetValue`. Reduce a la mitad los lookups de diccionario en IA de slimes. |
| 3 | `FindConsumable.FindNearestConsumable(ref float)` | Transpiler (2 IL) | Llama a `Enumerable.AsEnumerable(searchIds.Keys)` y pasa `IEnumerable<Identifiable.Id>` a `CellDirector.Get(...)`, provocando *boxing* en heap del enumerador struct `Dictionary.KeyCollection.Enumerator` en cada búsqueda de comida/jugador. | Elimina `AsEnumerable` y redirige a `CellDirectorGetNoBox(KeyCollection, RegionMember, List<Entry>)`, que recorre `KeyCollection` con enumerador struct (0 *boxing*) y usa un `HashSet<Entry>` estático reutilizable (`FindConsumableDedupScratch`). |
| 4 | `CellDirector.Update` | Transpiler (4 IL) | Llama hasta 4 veces por tick a `Enumerable.Count<Entry>(GetSlimes())` / `GetAnimals()`, aunque ambos ya devuelven `IList<Entry>`. | Reemplaza las 4 llamadas LINQ por `CountEntriesFast(IList<Entry>)` (`list.Count` directo). |
| 5 | `AchievementsDirector.LateUpdate` | Transpiler (1 IL) | Ejecuta `Enumerable.Any<Achievement>(postUpdateAchievementChecks)` **todos los frames**, haciendo *boxing* de `HashSet<Achievement>.Enumerator` 60–144+ veces por segundo incluso con la cola vacía. | Reemplaza `Enumerable.Any` por `HasAnyPendingAchievements` (`set != null && set.Count > 0`). Cero asignaciones por frame. |
| 6 | `Region.Proxy` y `Region.Unproxy` | Prefixes (2 parches) | Al entrar en una región, `Unproxy()` destruye `proxyObj` (`Destroyer.Destroy(proxyObj)`); al alejarse, `Proxy()` vuelve a ejecutar `CreateProxy()` (`new GameObject`, `AddComponent<MeshFilter>`, `AddComponent<MeshRenderer>`). Además, en Host multijugador impedía reutilizar `proxyObj` en `RemoteRegionModule`. | Mantiene `proxyObj` en pool con `SetActive(false)` en `Unproxy` y `SetActive(true)` en `Proxy` (solo llama `CreateProxy()` la primera vez). `OnRegionSetDeactivated` y la descarga de escena siguen destruyendo `proxyObj` normalmente. Beneficio extra: elimina huecos visuales en el horizonte del Host en regiones remotas suprimidas. |
| 7 | `ToyProximityTrigger.Update` | Prefix | Cada 30 s por cada juguete de slime ejecuta `registered.Keys.Where(k => k == null).ToList()`, creando iterador LINQ y una `List` temporal. | Reemplaza la limpieza por un bucle sobre un buffer reutilizable estático (`ToyCleanupScratch`), manteniendo exactamente el intervalo de 30 s y el borrado de claves destruidas. |
| 8 | `UnderwaterFog.Update` | Prefix | Ejecuta `GetComponent<Collider>()` y `Camera.main` (búsqueda por tag `MainCamera` en Unity 2019) **todos los frames**. | Cachea `Collider` por instancia (`ConditionalWeakTable`) y cachea `Camera.main` (solo re-resuelve si es `null` o `!isActiveAndEnabled`), invocando `SetUnderwater`/`SetNormal` mediante delegados compilados `Action<UnderwaterFog>`. |

---

## 2. Optimizaciones en rutas calientes de `SlimeRancherMP`

| Archivo | Problema anterior | Optimización aplicada |
| :--- | :--- | :--- |
| `Game/Sync/PlayerProfileModule.cs` | Cada Cliente enviaba `PlayerProfileSync` cada 3 s sin detectar cambios, y el Host marcaba `_dirty = true` siempre, disparando `File.WriteAllBytes` síncrono en el hilo principal cada 5 s aunque todos los jugadores estuvieran quietos. | Huella digital (`ComputeProfileFingerprint`, con cuantización espacial de 0,5 m) en Cliente + comparación estructural (`AreProfilesEquivalent`) en Host: solo se transmite y escribe a disco cuando cambia posición (>0,5 m), instancia, inventario o mejoras. |
| `Game/Sync/ActorSyncModule.cs` | A 15 Hz por hasta 260 actores (~3.900/s): el Host ejecutaba `GetComponent<SlimeFaceAnimator>()` en cada slime y 2× `GetComponent` inútiles en cada plort/pollo/caja/juguete; el Cliente ejecutaba `GetComponent<PuppetActor>()`, `GetComponent<RegionMember>()` y `FieldInfo.GetValue("hibernating")` (*boxing* de `bool`) por cada actor recibido; y ambos hacían `Enum.IsDefined` (reflexión + *boxing*) por jugador remoto. | Caché de `SlimeFaceAnimator` por `actorId` en Host (`_hostFaceAnimators`), omisión total de `GetComponent` cuando `ActorModel` no es `SlimeModel`/`ProduceModel`, caché de `PuppetActor` y `RegionMember` por `hostActorId` en Cliente, lector `DynamicMethod` sin *boxing* para `RegionMember.hibernating`, y validación `O(1)` de `RegionSetId` sin `Enum.IsDefined`. |
| `Game/Sync/RemoteRegionModule.cs` | `Enum.IsDefined(typeof(RegionRegistry.RegionSetId), rpSet)` con *boxing* en cada tick de regiones remotas. | Comprobación de rango entero directa (`0..6`). |
| `Core/SceneRegistry.cs` | Concatenación de string `instanceId + "::" + id` en cada búsqueda `O(1)`. | Clave `struct SceneKey : IEquatable<SceneKey>` sin asignaciones. |
| `Game/RemotePlayerAvatar.cs` | `r.materials` clonando materiales nativos por renderer, `Animator.SetBool("...")` por string cada frame y 2× `Camera.main` por frame por avatar. | `r.sharedMaterials` + `MaterialPropertyBlock`, `Animator.StringToHash`, y caché de `Camera.main` + limpieza en `OnDestroy()`. |

---

## 3. Verificación técnica

- **Compilación**: `SlimeRancherMP.dll` (`build.ps1`, C# 5.0) sin errores ni warnings.
- **Verificación contra `Assembly-CSharp.dll`**:
  - **12/12** accesores compilados (`DynamicMethod` getters/setters y `Action<T>` delegates) resueltos no nulos.
  - **5/5** transpilers Harmony verificados sobre las instrucciones originales de `Assembly-CSharp.dll`:
    - `Plexer_RegistryFixedUpdate_Transpiler`: 2 instrucciones IL reescritas (`GetOrCreateGroundedCallback`).
    - `FindConsumable_ReuseTryGetValue_Transpiler`: 5 instrucciones IL reescritas (reutiliza local de `TryGetValue`).
    - `FindConsumable_NoBoxCellGet_Transpiler`: 2 instrucciones IL reescritas (`CellDirectorGetNoBox`).
    - `CellDirector_Update_Transpiler`: 4 instrucciones IL reescritas (`CountEntriesFast`).
    - `AchievementsDirector_LateUpdate_Transpiler`: 1 instrucción IL reescrita (`HasAnyPendingAchievements`).
  - **4/4** prefixes (`Region.Proxy`, `Region.Unproxy`, `ToyProximityTrigger.Update`, `UnderwaterFog.Update`) verificados.
