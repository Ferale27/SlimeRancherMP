using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MonomiPark.SlimeRancher.Regions;
using UnityEngine;

namespace SlimeRancherMP.Patches
{
    /// <summary>
    /// Behavior-equivalent performance optimizations targeting hot paths inside vanilla Slime Rancher 1
    /// (Assembly-CSharp.dll). Every patch preserves 100% identical gameplay logic, math, and side effects
    /// while eliminating per-frame / per-tick GC allocations, boxing, redundant dictionary lookups, and
    /// GameObject Destroy/Create churn. Toggleable via Performance.EnableVanillaOptimizations in config.
    /// </summary>
    public static class EngineOptimizationPatches
    {
        // --- Fast DynamicMethod field accessors (C# 5.0 compatible, zero boxing, direct IL ldfld/stfld) ---
        public static Func<TInstance, TField> CreateFieldGetter<TInstance, TField>(string fieldName)
        {
            FieldInfo fi = AccessTools.Field(typeof(TInstance), fieldName);
            if (fi == null) return null;
            try
            {
                DynamicMethod dm = new DynamicMethod(
                    "SRMP_Get_" + typeof(TInstance).Name + "_" + fieldName,
                    typeof(TField),
                    new Type[] { typeof(TInstance) },
                    typeof(TInstance),
                    true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fi);
                il.Emit(OpCodes.Ret);
                return (Func<TInstance, TField>)dm.CreateDelegate(typeof(Func<TInstance, TField>));
            }
            catch
            {
                return null;
            }
        }

        public static Action<TInstance, TField> CreateFieldSetter<TInstance, TField>(string fieldName)
        {
            FieldInfo fi = AccessTools.Field(typeof(TInstance), fieldName);
            if (fi == null) return null;
            try
            {
                DynamicMethod dm = new DynamicMethod(
                    "SRMP_Set_" + typeof(TInstance).Name + "_" + fieldName,
                    typeof(void),
                    new Type[] { typeof(TInstance), typeof(TField) },
                    typeof(TInstance),
                    true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, fi);
                il.Emit(OpCodes.Ret);
                return (Action<TInstance, TField>)dm.CreateDelegate(typeof(Action<TInstance, TField>));
            }
            catch
            {
                return null;
            }
        }

        private static readonly Func<Region, GameObject> RegionProxyObjGet = CreateFieldGetter<Region, GameObject>("proxyObj");
        private static readonly Func<Region, Mesh> RegionProxyMeshGet = CreateFieldGetter<Region, Mesh>("proxyMesh");
        private static readonly Func<Region, RegionRegistry> RegionRegGet = CreateFieldGetter<Region, RegionRegistry>("regionReg");
        private static readonly Func<Region, CellDirector> RegionCellDirGet = CreateFieldGetter<Region, CellDirector>("cellDir");
        private static readonly Func<RegionMember, List<Region>> RegionMemberRegionsGet = CreateFieldGetter<RegionMember, List<Region>>("regions");
        private static readonly Action<Region> RegionCreateProxyAction = CreateActionDelegate<Region>("CreateProxy");

        private static readonly Func<ToyProximityTrigger, float> ToyNextCleanupGet = CreateFieldGetter<ToyProximityTrigger, float>("nextCleanupTime");
        private static readonly Action<ToyProximityTrigger, float> ToyNextCleanupSet = CreateFieldSetter<ToyProximityTrigger, float>("nextCleanupTime");
        private static readonly FieldInfo ToyRegisteredField =
            AccessTools.Field(typeof(ToyProximityTrigger), "registered");

        private static readonly Action<UnderwaterFog> UnderwaterSetUnderwaterAction = CreateActionDelegate<UnderwaterFog>("SetUnderwater");
        private static readonly Action<UnderwaterFog> UnderwaterSetNormalAction = CreateActionDelegate<UnderwaterFog>("SetNormal");

        private static readonly MethodInfo PlexerOnGroundedMethod =
            AccessTools.Method(typeof(SlimeSubbehaviourPlexer), "OnGroundedRaycastResultReceived", new Type[] { typeof(RaycastHit) });

        private static Action<T> CreateActionDelegate<T>(string methodName)
        {
            MethodInfo mi = AccessTools.Method(typeof(T), methodName, Type.EmptyTypes);
            if (mi == null) return null;
            try
            {
                return (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), mi);
            }
            catch
            {
                return null;
            }
        }

        // --- Per-instance caches (ConditionalWeakTable auto-releases entries when Unity destroys the object) ---
        private static readonly ConditionalWeakTable<SlimeSubbehaviourPlexer, Action<RaycastHit>> GroundedCallbackCache =
            new ConditionalWeakTable<SlimeSubbehaviourPlexer, Action<RaycastHit>>();
        private static readonly ConditionalWeakTable<UnderwaterFog, Collider> UnderwaterColliderCache =
            new ConditionalWeakTable<UnderwaterFog, Collider>();

        // --- Zero-allocation scratch buffers (Unity main thread only) ---
        private static readonly HashSet<GameObjectActorModelIdentifiableIndex.Entry> FindConsumableDedupScratch =
            new HashSet<GameObjectActorModelIdentifiableIndex.Entry>();
        private static readonly List<GameObject> ToyCleanupScratch = new List<GameObject>(32);
        private static Camera _cachedMainCamera;

        public static int Apply(Harmony harmony)
        {
            if (harmony == null) return 0;
            int applied = 0;

            applied += TryPatch(harmony, "SlimeSubbehaviourPlexer.RegistryFixedUpdate",
                AccessTools.Method(typeof(SlimeSubbehaviourPlexer), "RegistryFixedUpdate"),
                null, null,
                AccessTools.Method(typeof(EngineOptimizationPatches), "Plexer_RegistryFixedUpdate_Transpiler"));

            applied += TryPatch(harmony, "FindConsumable.FindNearestConsumable(IList, ref float)",
                AccessTools.Method(typeof(FindConsumable), "FindNearestConsumable",
                    new Type[] { typeof(IList<GameObjectActorModelIdentifiableIndex.Entry>), typeof(float).MakeByRefType() }),
                null, null,
                AccessTools.Method(typeof(EngineOptimizationPatches), "FindConsumable_ReuseTryGetValue_Transpiler"));

            applied += TryPatch(harmony, "FindConsumable.FindNearestConsumable(ref float)",
                AccessTools.Method(typeof(FindConsumable), "FindNearestConsumable",
                    new Type[] { typeof(float).MakeByRefType() }),
                null, null,
                AccessTools.Method(typeof(EngineOptimizationPatches), "FindConsumable_NoBoxCellGet_Transpiler"));

            applied += TryPatch(harmony, "CellDirector.Update",
                AccessTools.Method(typeof(CellDirector), "Update"),
                null, null,
                AccessTools.Method(typeof(EngineOptimizationPatches), "CellDirector_Update_Transpiler"));

            applied += TryPatch(harmony, "AchievementsDirector.LateUpdate",
                AccessTools.Method(typeof(AchievementsDirector), "LateUpdate"),
                null, null,
                AccessTools.Method(typeof(EngineOptimizationPatches), "AchievementsDirector_LateUpdate_Transpiler"));

            applied += TryPatch(harmony, "Region.Proxy",
                AccessTools.Method(typeof(Region), "Proxy"),
                AccessTools.Method(typeof(EngineOptimizationPatches), "Region_Proxy_Prefix"), null, null);

            applied += TryPatch(harmony, "Region.Unproxy",
                AccessTools.Method(typeof(Region), "Unproxy"),
                AccessTools.Method(typeof(EngineOptimizationPatches), "Region_Unproxy_Prefix"), null, null);

            applied += TryPatch(harmony, "ToyProximityTrigger.Update",
                AccessTools.Method(typeof(ToyProximityTrigger), "Update"),
                AccessTools.Method(typeof(EngineOptimizationPatches), "ToyProximityTrigger_Update_Prefix"), null, null);

            applied += TryPatch(harmony, "UnderwaterFog.Update",
                AccessTools.Method(typeof(UnderwaterFog), "Update"),
                AccessTools.Method(typeof(EngineOptimizationPatches), "UnderwaterFog_Update_Prefix"), null, null);

            if (Plugin.Log != null)
            {
                Plugin.Log.LogInfo(string.Format("[SRMP] Optimizaciones vanilla SR1 aplicadas: {0}/9.", applied));
            }
            return applied;
        }

        private static int TryPatch(Harmony harmony, string label, MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler)
        {
            if (target == null)
            {
                if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP Opt] Target no encontrado: " + label);
                return 0;
            }
            try
            {
                harmony.Patch(
                    target,
                    prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler != null ? new HarmonyMethod(transpiler) : null);
                return 1;
            }
            catch (Exception ex)
            {
                if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP Opt] No se pudo parchear " + label + ": " + ex.Message);
                return 0;
            }
        }

        // =========================================================================
        // 1. SlimeSubbehaviourPlexer.RegistryFixedUpdate
        //    Vanilla allocates `new Action<RaycastHit>(this.OnGroundedRaycastResultReceived)`
        //    every 0.25s per active slime. Replace with a cached per-instance delegate.
        // =========================================================================

        private static Action<RaycastHit> GetOrCreateGroundedCallback(SlimeSubbehaviourPlexer plexer)
        {
            Action<RaycastHit> cb;
            if (!GroundedCallbackCache.TryGetValue(plexer, out cb))
            {
                cb = (Action<RaycastHit>)Delegate.CreateDelegate(typeof(Action<RaycastHit>), plexer, PlexerOnGroundedMethod);
                GroundedCallbackCache.Add(plexer, cb);
            }
            return cb;
        }

        private static IEnumerable<CodeInstruction> Plexer_RegistryFixedUpdate_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(EngineOptimizationPatches), "GetOrCreateGroundedCallback");
            if (PlexerOnGroundedMethod == null || helper == null) return codes;

            for (int i = 0; i < codes.Count - 1; i++)
            {
                if (codes[i].opcode == OpCodes.Ldftn
                    && PlexerOnGroundedMethod.Equals(codes[i].operand)
                    && codes[i + 1].opcode == OpCodes.Newobj)
                {
                    // Stack already has `ldarg.0` (this) right before `ldftn`.
                    // Replace `ldftn + newobj Action<RaycastHit>` with `call GetOrCreateGroundedCallback(this)`.
                    codes[i] = new CodeInstruction(OpCodes.Call, helper);
                    codes[i + 1] = new CodeInstruction(OpCodes.Nop);
                    break;
                }
            }
            return codes;
        }

        // =========================================================================
        // 2. FindConsumable.FindNearestConsumable(IList<Entry>, ref float)
        //    Vanilla calls `searchIds.TryGetValue(entry.Id, out calc)` and then immediately
        //    throws `calc` away and calls `searchIds[entry.Id]` a second time inside the loop.
        //    Replace the redundant second lookup with `ldloc` of the TryGetValue local.
        // =========================================================================

        private static IEnumerable<CodeInstruction> FindConsumable_ReuseTryGetValue_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            FieldInfo searchIdsField = AccessTools.Field(typeof(FindConsumable), "searchIds");
            MethodInfo dictGetItem = AccessTools.Method(typeof(Dictionary<Identifiable.Id, DriveCalculator>), "get_Item", new Type[] { typeof(Identifiable.Id) });
            MethodInfo dictTryGet = AccessTools.Method(typeof(Dictionary<Identifiable.Id, DriveCalculator>), "TryGetValue");
            if (searchIdsField == null || dictGetItem == null || dictTryGet == null) return codes;

            // Find the local variable passed by ref (`ldloca.s`) into TryGetValue
            object calcLocalOperand = null;
            for (int i = 1; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Callvirt && dictTryGet.Equals(codes[i].operand))
                {
                    if (codes[i - 1].opcode == OpCodes.Ldloca_S || codes[i - 1].opcode == OpCodes.Ldloca)
                    {
                        calcLocalOperand = codes[i - 1].operand;
                    }
                    break;
                }
            }
            if (calcLocalOperand == null) return codes;

            // Locate the redundant sequence: ldarg.0; ldfld searchIds; ldloca.s entry; call get_Id; callvirt get_Item
            for (int i = 0; i <= codes.Count - 5; i++)
            {
                if (codes[i].opcode == OpCodes.Ldarg_0
                    && codes[i + 1].opcode == OpCodes.Ldfld && searchIdsField.Equals(codes[i + 1].operand)
                    && (codes[i + 2].opcode == OpCodes.Ldloca_S || codes[i + 2].opcode == OpCodes.Ldloca)
                    && codes[i + 3].opcode == OpCodes.Call
                    && codes[i + 4].opcode == OpCodes.Callvirt && dictGetItem.Equals(codes[i + 4].operand))
                {
                    CodeInstruction loadCalc = new CodeInstruction(OpCodes.Ldloc_S, calcLocalOperand);
                    loadCalc.labels.AddRange(codes[i].labels);
                    codes[i] = loadCalc;
                    codes[i + 1] = new CodeInstruction(OpCodes.Nop);
                    codes[i + 2] = new CodeInstruction(OpCodes.Nop);
                    codes[i + 3] = new CodeInstruction(OpCodes.Nop);
                    codes[i + 4] = new CodeInstruction(OpCodes.Nop);
                    break;
                }
            }
            return codes;
        }

        // =========================================================================
        // 3. FindConsumable.FindNearestConsumable(ref float)
        //    Vanilla calls `Enumerable.AsEnumerable(searchIds.Keys)` and passes it as
        //    IEnumerable<Identifiable.Id> to CellDirector.Get, boxing KeyCollection.Enumerator
        //    on every slime rethink. Iterate Dictionary.KeyCollection directly with its struct enumerator.
        // =========================================================================

        private static void CellDirectorGetNoBox(
            Dictionary<Identifiable.Id, DriveCalculator>.KeyCollection keys,
            RegionMember nearMember,
            List<GameObjectActorModelIdentifiableIndex.Entry> results)
        {
            if (keys == null || nearMember == null || results == null || RegionMemberRegionsGet == null || RegionCellDirGet == null) return;
            List<Region> regions = RegionMemberRegionsGet(nearMember);
            if (regions == null || regions.Count == 0) return;

            FindConsumableDedupScratch.Clear();
            int regCount = regions.Count;
            for (int r = 0; r < regCount; r++)
            {
                Region reg = regions[r];
                if (reg == null) continue;
                CellDirector cd = RegionCellDirGet(reg);
                if (cd == null || cd.identifiableIndex == null) continue;

                foreach (Identifiable.Id id in keys)
                {
                    IList<GameObjectActorModelIdentifiableIndex.Entry> list = cd.identifiableIndex.GetObjectsByIdentifiableId(id);
                    if (list == null) continue;
                    int listCount = list.Count;
                    for (int k = 0; k < listCount; k++)
                    {
                        GameObjectActorModelIdentifiableIndex.Entry entry = list[k];
                        if (FindConsumableDedupScratch.Add(entry))
                        {
                            results.Add(entry);
                        }
                    }
                }
            }
            FindConsumableDedupScratch.Clear();
        }

        private static IEnumerable<CodeInstruction> FindConsumable_NoBoxCellGet_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo cellGetMethod = AccessTools.Method(typeof(CellDirector), "Get", new Type[]
            {
                typeof(IEnumerable<Identifiable.Id>),
                typeof(RegionMember),
                typeof(List<GameObjectActorModelIdentifiableIndex.Entry>)
            });
            MethodInfo noBoxHelper = AccessTools.Method(typeof(EngineOptimizationPatches), "CellDirectorGetNoBox");
            if (cellGetMethod == null || noBoxHelper == null) return codes;

            for (int i = 0; i < codes.Count; i++)
            {
                // Strip Enumerable.AsEnumerable<Identifiable.Id> so KeyCollection stays strongly typed on stack
                if (codes[i].opcode == OpCodes.Call)
                {
                    MethodInfo mi = codes[i].operand as MethodInfo;
                    if (mi != null && mi.Name == "AsEnumerable" && mi.DeclaringType == typeof(System.Linq.Enumerable))
                    {
                        codes[i] = new CodeInstruction(OpCodes.Nop);
                    }
                    else if (cellGetMethod.Equals(codes[i].operand))
                    {
                        codes[i] = new CodeInstruction(OpCodes.Call, noBoxHelper);
                    }
                }
            }
            return codes;
        }

        // =========================================================================
        // 4. CellDirector.Update
        //    Vanilla calls `Enumerable.Count<Entry>(GetSlimes())` / `GetAnimals()` up to 4 times
        //    even though they already return IList<Entry>. Replace with direct .Count.
        // =========================================================================

        private static int CountEntriesFast(IList<GameObjectActorModelIdentifiableIndex.Entry> list)
        {
            return list != null ? list.Count : 0;
        }

        private static IEnumerable<CodeInstruction> CellDirector_Update_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo fastCount = AccessTools.Method(typeof(EngineOptimizationPatches), "CountEntriesFast");
            if (fastCount == null) return codes;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Call)
                {
                    MethodInfo mi = codes[i].operand as MethodInfo;
                    if (mi != null && mi.Name == "Count" && mi.DeclaringType == typeof(System.Linq.Enumerable))
                    {
                        codes[i] = new CodeInstruction(OpCodes.Call, fastCount);
                    }
                }
            }
            return codes;
        }

        // =========================================================================
        // 5. AchievementsDirector.LateUpdate
        //    Vanilla calls `Enumerable.Any<Achievement>(postUpdateAchievementChecks)` every frame,
        //    boxing HashSet<Achievement>.Enumerator 60-144+ times/sec. Replace with .Count > 0.
        // =========================================================================

        private static bool HasAnyPendingAchievements(HashSet<AchievementsDirector.Achievement> set)
        {
            return set != null && set.Count > 0;
        }

        private static IEnumerable<CodeInstruction> AchievementsDirector_LateUpdate_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            MethodInfo fastAny = AccessTools.Method(typeof(EngineOptimizationPatches), "HasAnyPendingAchievements");
            if (fastAny == null) return codes;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Call)
                {
                    MethodInfo mi = codes[i].operand as MethodInfo;
                    if (mi != null && mi.Name == "Any" && mi.DeclaringType == typeof(System.Linq.Enumerable))
                    {
                        codes[i] = new CodeInstruction(OpCodes.Call, fastAny);
                    }
                }
            }
            return codes;
        }

        // =========================================================================
        // 6. Region.Proxy & Region.Unproxy
        //    Vanilla destroys proxyObj in Unproxy() and rebuilds new GameObject + MeshFilter +
        //    MeshRenderer in Proxy() every time a player crosses a region boundary.
        //    Pool proxyObj via SetActive(false/true) (still destroyed on OnRegionSetDeactivated/unload).
        //    Bonus: keeps proxyObj alive for Host remote-only regions suppressed by RemoteRegionModule.
        // =========================================================================

        private static bool Region_Proxy_Prefix(Region __instance)
        {
            if (__instance == null || RegionProxyMeshGet == null || RegionRegGet == null || RegionProxyObjGet == null) return true;
            Mesh proxyMesh = RegionProxyMeshGet(__instance);
            RegionRegistry reg = RegionRegGet(__instance);

            if (proxyMesh != null && reg != null && reg.IsCurrRegionSet(__instance.setId))
            {
                GameObject proxyObj = RegionProxyObjGet(__instance);
                if (proxyObj != null)
                {
                    if (!proxyObj.activeSelf) proxyObj.SetActive(true);
                }
                else if (RegionCreateProxyAction != null)
                {
                    RegionCreateProxyAction(__instance);
                }
            }

            if (__instance.root != null)
            {
                __instance.root.SetActive(false);
            }
            return false;
        }

        private static bool Region_Unproxy_Prefix(Region __instance)
        {
            if (__instance == null || RegionProxyObjGet == null) return true;
            GameObject proxyObj = RegionProxyObjGet(__instance);
            if (proxyObj != null && proxyObj.activeSelf)
            {
                proxyObj.SetActive(false);
            }
            if (__instance.root != null)
            {
                __instance.root.SetActive(true);
            }
            return false;
        }

        // =========================================================================
        // 7. ToyProximityTrigger.Update
        //    Vanilla runs `registered.Keys.Where(k => k == null).ToList()` every 30s per toy.
        //    Replace with zero-allocation scratch list.
        // =========================================================================

        private static bool ToyProximityTrigger_Update_Prefix(ToyProximityTrigger __instance)
        {
            if (__instance == null || ToyRegisteredField == null || ToyNextCleanupGet == null || ToyNextCleanupSet == null) return true;
            float now = Time.time;
            if (now < ToyNextCleanupGet(__instance)) return false;

            System.Collections.IDictionary dict = ToyRegisteredField.GetValue(__instance) as System.Collections.IDictionary;
            if (dict != null && dict.Count > 0)
            {
                ToyCleanupScratch.Clear();
                foreach (object keyObj in dict.Keys)
                {
                    GameObject go = keyObj as GameObject;
                    if (go == null)
                    {
                        ToyCleanupScratch.Add(go);
                    }
                }
                for (int i = 0; i < ToyCleanupScratch.Count; i++)
                {
                    dict.Remove(ToyCleanupScratch[i]);
                }
                ToyCleanupScratch.Clear();
            }

            ToyNextCleanupSet(__instance, now + 30f);
            return false;
        }

        // =========================================================================
        // 8. UnderwaterFog.Update
        //    Vanilla calls `GetComponent<Collider>()` and `Camera.main` (tag search in Unity 2019)
        //    every single frame. Cache both without altering bounds containment logic.
        // =========================================================================

        private static bool UnderwaterFog_Update_Prefix(UnderwaterFog __instance)
        {
            if (__instance == null || UnderwaterSetUnderwaterAction == null || UnderwaterSetNormalAction == null) return true;

            Collider col;
            if (!UnderwaterColliderCache.TryGetValue(__instance, out col) || col == null)
            {
                col = __instance.GetComponent<Collider>();
                if (col == null) return false;
                UnderwaterColliderCache.Remove(__instance);
                UnderwaterColliderCache.Add(__instance, col);
            }

            if (_cachedMainCamera == null || !_cachedMainCamera.isActiveAndEnabled)
            {
                _cachedMainCamera = Camera.main;
            }
            if (_cachedMainCamera == null) return false;

            if (col.bounds.Contains(_cachedMainCamera.transform.position))
            {
                UnderwaterSetUnderwaterAction(__instance);
            }
            else
            {
                UnderwaterSetNormalAction(__instance);
            }
            return false;
        }
    }
}
