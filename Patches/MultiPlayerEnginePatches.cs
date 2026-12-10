using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game;
using UnityEngine;

namespace SlimeRancherMP.Patches
{
    /// <summary>
    /// Generalizes Slime Rancher 1's single-player engine assumptions so the Host's world
    /// treats connected remote players identically to the local player (despawn weighting,
    /// SpawnerTrigger, Gold/Lucky flee, Tarr/Feral targeting, client drone isolation, and
    /// knockout time protection). Zero behavioral change in single-player sessions.
    /// </summary>
    [HarmonyPatch]
    public static class MultiPlayerEnginePatches
    {
        private static readonly MethodInfo CellDirectorGetSizeMultMethod =
            AccessTools.Method(typeof(CellDirector), "GetSizeMultiplier", new Type[] { typeof(Vacuumable.Size) });
        private static readonly FieldInfo SpawnerTriggerTimeDirField =
            AccessTools.Field(typeof(SpawnerTrigger), "timeDir");
        private static readonly FieldInfo SpawnerTriggerModelField =
            AccessTools.Field(typeof(SpawnerTrigger), "model");
        private static readonly FieldInfo SpawnerTriggerSpawnerField =
            AccessTools.Field(typeof(SpawnerTrigger), "spawner");
        private static readonly FieldInfo FindConsumableSearchIdsField =
            AccessTools.Field(typeof(FindConsumable), "searchIds");
        private static readonly FieldInfo FindConsumableMaxRadField =
            AccessTools.Field(typeof(FindConsumable), "maxSearchRad");
        private static readonly FieldInfo FindConsumableMinDistField =
            AccessTools.Field(typeof(FindConsumable), "minDist");
        private static readonly FieldInfo FindConsumableMemberField =
            AccessTools.Field(typeof(FindConsumable), "member");
        private static readonly FieldInfo SlimeSubEmotionsField =
            AccessTools.Field(typeof(SlimeSubbehaviour), "emotions");
        private static readonly MethodInfo DriveCalculatorDriveMethod =
            AccessTools.Method(typeof(DriveCalculator), "Drive", new Type[] { typeof(SlimeEmotions), typeof(Identifiable.Id) });
        private static readonly FieldInfo FeralButtstompMaxDistSqrField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "MAX_DIST_SQR");

        private static readonly FieldInfo FeralButtstompFeralField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "feral");
        private static readonly FieldInfo FeralButtstompModeConfigField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "theGameModeConfig");
        private static readonly FieldInfo FeralButtstompNextTimeField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "nextStompTime");
        private static readonly FieldInfo FeralButtstompModeField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "mode");
        private static readonly FieldInfo FeralButtstompAudioField =
            AccessTools.Field(typeof(FeralSlimeButtstomp), "slimeAudio");
        private static readonly FieldInfo SlimeSubBodyField =
            AccessTools.Field(typeof(SlimeSubbehaviour), "slimeBody");
        private static readonly MethodInfo SlimeSubRotateTowardsMethod =
            AccessTools.Method(typeof(SlimeSubbehaviour), "RotateTowards", new Type[] { typeof(Vector3), typeof(float), typeof(float) });

        private static readonly FieldInfo GlareFeralField =
            AccessTools.Field(typeof(GlareAtPlayer), "feral");
        private static readonly FieldInfo GlareNextTimeField =
            AccessTools.Field(typeof(GlareAtPlayer), "nextGlareTime");
        private static readonly FieldInfo GlareMaxDistField =
            AccessTools.Field(typeof(GlareAtPlayer), "maxGlareDistance");
        private static readonly FieldInfo GlareMinDistField =
            AccessTools.Field(typeof(GlareAtPlayer), "minGlareDistance");
        private static readonly FieldInfo GlareIsGlaringField =
            AccessTools.Field(typeof(GlareAtPlayer), "isGlaring");
        private static readonly FieldInfo GlareStopTimeField =
            AccessTools.Field(typeof(GlareAtPlayer), "stopGlareTime");
        private static readonly FieldInfo GlareMinDelayField =
            AccessTools.Field(typeof(GlareAtPlayer), "minGlareDelay");

        private static bool IsClientSyncingActors()
        {
            if (!SessionAuthority.IsClientMode) return false;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return false;
            if (WorldSyncController.IsLoadingWorld()) return false;
            return true;
        }

        // --- 1. Fair Multi-Player Despawn Weighting ---

        [HarmonyPatch(typeof(CellDirector), "GetDespawnWeight", new Type[] { typeof(GameObject) })]
        [HarmonyPostfix]
        private static void CellDirector_GetDespawnWeight_Postfix(CellDirector __instance, GameObject actor, ref float __result)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null || actor == null) return;

            RegionRegistry.RegionSetId regSet = __instance.region != null
                ? __instance.region.setId
                : RegionRegistry.RegionSetId.UNSET;
            float minSqr = PlayerTargetResolver.GetMinSqrDistanceToAnyPlayer(actor.transform.position, regSet);
            if (minSqr >= float.MaxValue * 0.5f) return;

            float mult = 1f;
            Vacuumable vac = actor.GetComponent<Vacuumable>();
            if (vac != null && CellDirectorGetSizeMultMethod != null)
            {
                try
                {
                    object val = CellDirectorGetSizeMultMethod.Invoke(__instance, new object[] { vac.size });
                    if (val is float) mult = (float)val;
                }
                catch { }
            }

            float multiWeight = minSqr * mult;
            if (multiWeight < __result)
            {
                __result = multiWeight;
            }
        }

        // --- 2. Player Main Collider & Gold/Lucky Slime Flee + SpawnerTrigger ---

        [HarmonyPatch(typeof(PhysicsUtil), "IsPlayerMainCollider", new Type[] { typeof(Collider) })]
        [HarmonyPostfix]
        private static void PhysicsUtil_IsPlayerMainCollider_Postfix(Collider collider, ref bool __result)
        {
            if (__result) return;
            if (PlayerTargetResolver.HasRemotePlayersInActiveSession() && PlayerTargetResolver.IsRemotePlayerCollider(collider))
            {
                __result = true;
            }
        }

        [HarmonyPatch(typeof(GoldSlimeFlee), "OnTriggerEnter", new Type[] { typeof(Collider) })]
        [HarmonyPostfix]
        private static void GoldSlimeFlee_OnTriggerEnter_Postfix(GoldSlimeFlee __instance, Collider collider)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null || collider == null) return;
            if (__instance.IsFleeing()) return;
            if (PlayerTargetResolver.IsRemotePlayerCollider(collider))
            {
                __instance.StartFleeing(collider.gameObject);
            }
        }

        [HarmonyPatch(typeof(SpawnerTrigger), "OnTriggerEnter", new Type[] { typeof(Collider) })]
        [HarmonyPostfix]
        private static void SpawnerTrigger_OnTriggerEnter_Postfix(SpawnerTrigger __instance, Collider collider)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null || collider == null) return;
            if (!PlayerTargetResolver.IsRemotePlayerCollider(collider)) return;

            try
            {
                TimeDirector timeDir = SpawnerTriggerTimeDirField != null ? SpawnerTriggerTimeDirField.GetValue(__instance) as TimeDirector : null;
                SpawnerTriggerModel model = SpawnerTriggerModelField != null ? SpawnerTriggerModelField.GetValue(__instance) as SpawnerTriggerModel : null;
                DirectedActorSpawner spawner = SpawnerTriggerSpawnerField != null ? SpawnerTriggerSpawnerField.GetValue(__instance) as DirectedActorSpawner : null;
                if (timeDir == null || model == null || spawner == null) return;
                if (!timeDir.HasReached(model.nextTriggerTime)) return;
                if (!spawner.CanSpawnSomething()) return;

                if (Randoms.SHARED.GetProbability(__instance.chanceOfTrigger))
                {
                    float countFactor = (SceneContext.Instance != null && SceneContext.Instance.ModDirector != null)
                        ? SceneContext.Instance.ModDirector.SlimeCountFactor()
                        : 1f;
                    int count = Mathf.RoundToInt(Randoms.SHARED.GetInRange(__instance.minSpawn, __instance.maxSpawn) * countFactor);
                    if (count > 0)
                    {
                        __instance.StartCoroutine(spawner.Spawn(count, Randoms.SHARED));
                    }
                }

                model.nextTriggerTime = timeDir.HoursFromNow(Randoms.SHARED.GetInRange(__instance.avgGameHoursBetweenTrigger * 0.5f, __instance.avgGameHoursBetweenTrigger * 1.5f));
            }
            catch (Exception ex)
            {
                if (Plugin.Log != null) Plugin.Log.LogWarning("[SRMP] Error en SpawnerTrigger remoto: " + ex.Message);
            }
        }

        // --- 3. Multi-Player Slime AI Targeting (GotoPlayer/Tarr/Feral/Glare) ---

        [HarmonyPatch(typeof(SlimeSubbehaviour), "GetGotoPos", new Type[] { typeof(GameObject) })]
        [HarmonyPrefix]
        private static bool SlimeSubbehaviour_GetGotoPos_Prefix(GameObject obj, ref Vector3 __result)
        {
            if (obj != null && PlayerTargetResolver.HasRemotePlayersInActiveSession() && PlayerTargetResolver.IsRemotePlayerObject(obj))
            {
                __result = obj.transform.position + Vector3.up;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(FindConsumable), "FindNearestConsumable", new Type[] { typeof(float) }, new ArgumentType[] { ArgumentType.Ref })]
        [HarmonyPostfix]
        private static void FindConsumable_FindNearestConsumable_Postfix(FindConsumable __instance, ref float drive, ref GameObject __result)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null) return;
            if (FindConsumableSearchIdsField == null) return;

            Dictionary<Identifiable.Id, DriveCalculator> searchIds =
                FindConsumableSearchIdsField.GetValue(__instance) as Dictionary<Identifiable.Id, DriveCalculator>;
            if (searchIds == null) return;

            DriveCalculator playerCalc;
            if (!searchIds.TryGetValue(Identifiable.Id.PLAYER, out playerCalc) || playerCalc == null) return;

            float maxRad = FindConsumableMaxRadField != null ? (float)FindConsumableMaxRadField.GetValue(__instance) : 15f;
            float minDist = FindConsumableMinDistField != null ? (float)FindConsumableMinDistField.GetValue(__instance) : 0f;
            RegionMember member = FindConsumableMemberField != null ? FindConsumableMemberField.GetValue(__instance) as RegionMember : null;
            RegionRegistry.RegionSetId regSet = member != null ? member.setId : RegionRegistry.RegionSetId.UNSET;

            float remoteSqr;
            GameObject remotePlayer = PlayerTargetResolver.GetNearestRemotePlayerObject(
                __instance.transform.position,
                regSet,
                minDist * minDist,
                maxRad * maxRad,
                out remoteSqr);
            if (remotePlayer == null) return;

            float remoteDrive = 0f;
            SlimeEmotions emotions = SlimeSubEmotionsField != null ? SlimeSubEmotionsField.GetValue(__instance) as SlimeEmotions : null;
            if (emotions != null && DriveCalculatorDriveMethod != null)
            {
                try
                {
                    object dObj = DriveCalculatorDriveMethod.Invoke(playerCalc, new object[] { emotions, Identifiable.Id.PLAYER });
                    if (dObj is float) remoteDrive = (float)dObj;
                }
                catch { }
            }
            if (remoteDrive <= 0f) return;

            // Scale drive by proximity identically to FindConsumable
            float distFactor = 1f - Mathf.Clamp01(Mathf.Sqrt(remoteSqr) / Mathf.Max(0.01f, maxRad));
            float weightedDrive = Mathf.Clamp(remoteDrive * (0.5f + 0.5f * distFactor), 0f, 1f);

            if (__result == null)
            {
                __result = remotePlayer;
                drive = weightedDrive;
                return;
            }

            float existingSqr = (__result.transform.position - __instance.transform.position).sqrMagnitude;
            if (remoteSqr < existingSqr && weightedDrive >= drive * 0.9f)
            {
                __result = remotePlayer;
                drive = weightedDrive;
            }
        }

        [HarmonyPatch(typeof(FeralSlimeButtstomp), "Relevancy", new Type[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void FeralSlimeButtstomp_Relevancy_Postfix(FeralSlimeButtstomp __instance, ref float __result)
        {
            if (__result > 0f || !PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null) return;
            if (FeralButtstompFeralField == null || FeralButtstompNextTimeField == null) return;

            SlimeFeral feral = FeralButtstompFeralField.GetValue(__instance) as SlimeFeral;
            if (feral == null || !feral.IsFeral()) return;

            GameModeConfig cfg = FeralButtstompModeConfigField != null ? FeralButtstompModeConfigField.GetValue(__instance) as GameModeConfig : null;
            if (cfg != null && cfg.GetModeSettings() != null && cfg.GetModeSettings().preventHostiles) return;

            float nextStomp = (float)FeralButtstompNextTimeField.GetValue(__instance);
            if (Time.time < nextStomp) return;

            float maxDistSqr = (FeralButtstompMaxDistSqrField != null && FeralButtstompMaxDistSqrField.GetValue(null) is float)
                ? (float)FeralButtstompMaxDistSqrField.GetValue(null)
                : 144f;
            float remoteSqr;
            GameObject remote = PlayerTargetResolver.GetNearestRemotePlayerObject(
                __instance.transform.position,
                RegionRegistry.RegionSetId.UNSET,
                0f,
                maxDistSqr,
                out remoteSqr);
            if (remote != null)
            {
                __result = Randoms.SHARED.GetInRange(0.75f, 0.95f);
            }
        }

        [HarmonyPatch(typeof(FeralSlimeButtstomp), "LaunchAction")]
        [HarmonyPrefix]
        private static bool FeralSlimeButtstomp_LaunchAction_Prefix(FeralSlimeButtstomp __instance)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null) return true;

            float maxDistSqr = (FeralButtstompMaxDistSqrField != null && FeralButtstompMaxDistSqrField.GetValue(null) is float)
                ? (float)FeralButtstompMaxDistSqrField.GetValue(null)
                : 144f;
            GameObject nearest = PlayerTargetResolver.GetNearestPlayerObject(
                __instance.transform.position,
                RegionRegistry.RegionSetId.UNSET,
                maxDistSqr);
            if (nearest == null || !PlayerTargetResolver.IsRemotePlayerObject(nearest)) return true;

            // Launch toward remote player using exact native parabola & audio
            try
            {
                Vector3 targetPos = nearest.transform.TransformPoint(new Vector3(0f, 1.0f, 0f));
                Vector3 delta = targetPos - __instance.transform.position;
                float dist = Mathf.Sqrt(Mathf.Max(0.01f, delta.sqrMagnitude));
                Vector3 dir = delta / dist;

                if (SlimeSubRotateTowardsMethod != null)
                {
                    SlimeSubRotateTowardsMethod.Invoke(__instance, new object[] { dir, 360f, 1f });
                }

                Rigidbody rb = SlimeSubBodyField != null ? SlimeSubBodyField.GetValue(__instance) as Rigidbody : null;
                if (rb != null)
                {
                    float g = Physics.gravity.magnitude;
                    float speed = Mathf.Sqrt(Mathf.Max(1f, dist * g));
                    Vector3 forceDir = (dir + Vector3.up).normalized;
                    rb.AddForce(forceDir * speed * rb.mass, ForceMode.Impulse);
                }

                SlimeAudio audio = FeralButtstompAudioField != null ? FeralButtstompAudioField.GetValue(__instance) as SlimeAudio : null;
                if (audio != null && audio.slimeSounds != null)
                {
                    audio.Play(audio.slimeSounds.jumpCue);
                    audio.Play(audio.slimeSounds.voiceJumpCue);
                    audio.Play(audio.slimeSounds.stompJumpCue);
                }

                if (FeralButtstompModeField != null)
                {
                    Type modeType = FeralButtstompModeField.FieldType;
                    if (modeType.IsEnum)
                    {
                        FeralButtstompModeField.SetValue(__instance, Enum.ToObject(modeType, 1));
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        [HarmonyPatch(typeof(GlareAtPlayer), "Relevancy", new Type[] { typeof(bool) })]
        [HarmonyPostfix]
        private static void GlareAtPlayer_Relevancy_Postfix(GlareAtPlayer __instance, ref float __result)
        {
            if (__result > 0f || !PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null) return;
            if (GlareFeralField == null || GlareNextTimeField == null || GlareMaxDistField == null || GlareMinDistField == null) return;

            SlimeFeral feral = GlareFeralField.GetValue(__instance) as SlimeFeral;
            if (feral == null || !feral.IsFeral()) return;
            if (Time.time < (float)GlareNextTimeField.GetValue(__instance)) return;

            float maxD = (float)GlareMaxDistField.GetValue(__instance);
            float minD = (float)GlareMinDistField.GetValue(__instance);
            float remoteSqr;
            GameObject remote = PlayerTargetResolver.GetNearestRemotePlayerObject(
                __instance.transform.position,
                RegionRegistry.RegionSetId.UNSET,
                minD * minD,
                maxD * maxD,
                out remoteSqr);
            if (remote != null)
            {
                __result = Randoms.SHARED.GetInRange(0.4f, 0.7f);
            }
        }

        [HarmonyPatch(typeof(GlareAtPlayer), "Action")]
        [HarmonyPrefix]
        private static bool GlareAtPlayer_Action_Prefix(GlareAtPlayer __instance)
        {
            if (!PlayerTargetResolver.HasRemotePlayersInActiveSession() || __instance == null) return true;

            float maxD = GlareMaxDistField != null ? (float)GlareMaxDistField.GetValue(__instance) : 25f;
            GameObject nearest = PlayerTargetResolver.GetNearestPlayerObject(
                __instance.transform.position,
                RegionRegistry.RegionSetId.UNSET,
                maxD * maxD);
            if (nearest == null || !PlayerTargetResolver.IsRemotePlayerObject(nearest)) return true;

            try
            {
                bool isGlaring = GlareIsGlaringField != null && (bool)GlareIsGlaringField.GetValue(__instance);
                if (isGlaring && GlareStopTimeField != null && Time.time >= (float)GlareStopTimeField.GetValue(__instance))
                {
                    GlareIsGlaringField.SetValue(__instance, false);
                    if (GlareNextTimeField != null && GlareMinDelayField != null)
                    {
                        GlareNextTimeField.SetValue(__instance, Time.time + (float)GlareMinDelayField.GetValue(__instance));
                    }
                    return false;
                }

                Vector3 lookTarget = nearest.transform.TransformPoint(new Vector3(0f, 1.4f, 0f));
                Vector3 delta = lookTarget - __instance.transform.position;
                if (delta.sqrMagnitude > 0.001f && SlimeSubRotateTowardsMethod != null)
                {
                    SlimeSubRotateTowardsMethod.Invoke(__instance, new object[] { delta.normalized, 5f, 1f });
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        // --- 4. Client Drone Simulation Lock ---

        [HarmonyPatch(typeof(DroneSubbehaviourPlexer), "RegistryFixedUpdate")]
        [HarmonyPrefix]
        private static bool DroneSubbehaviourPlexer_RegistryFixedUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        // --- 5. Knockout / Death Fast-Forward Isolation on Client ---

        [HarmonyPatch(typeof(PlayerDeathHandler), "OnDeath")]
        [HarmonyPrefix]
        private static void PlayerDeathHandler_OnDeath_Prefix()
        {
            WorldSyncController.IsLocalDeathFastForward = true;
        }

        [HarmonyPatch(typeof(PlayerDeathHandler), "OnDeath")]
        [HarmonyPostfix]
        private static void PlayerDeathHandler_OnDeath_Postfix()
        {
            WorldSyncController.IsLocalDeathFastForward = false;
        }

        [HarmonyPatch(typeof(PlayerDeathHandler), "ResetPlayerLocation")]
        [HarmonyPrefix]
        private static void PlayerDeathHandler_ResetPlayerLocation_Prefix()
        {
            WorldSyncController.IsLocalDeathFastForward = true;
        }

        [HarmonyPatch(typeof(PlayerDeathHandler), "ResetPlayerLocation")]
        [HarmonyPostfix]
        private static void PlayerDeathHandler_ResetPlayerLocation_Postfix()
        {
            WorldSyncController.IsLocalDeathFastForward = false;
        }

        // --- 6. Client Toy Shop Purchase Routing ---

        [HarmonyPatch(typeof(ToyShopUI), "InstantiateToy")]
        [HarmonyPrefix]
        private static void ToyShopUI_InstantiateToy_Prefix()
        {
            if (IsClientSyncingActors() && !WorldSyncController.IsApplyingRemote)
            {
                WorldSyncController.IsClientExpelling = true;
                WorldSyncController.LastClientExpelledObj = null;
            }
        }

        [HarmonyPatch(typeof(ToyShopUI), "InstantiateToy")]
        [HarmonyPostfix]
        private static void ToyShopUI_InstantiateToy_Postfix()
        {
            bool wasSpawning = WorldSyncController.IsClientExpelling;
            GameObject spawnedObj = WorldSyncController.LastClientExpelledObj;
            WorldSyncController.IsClientExpelling = false;
            WorldSyncController.LastClientExpelledObj = null;

            if (!wasSpawning || spawnedObj == null || WorldSyncController.Instance == null || !IsClientSyncingActors()) return;

            Identifiable.Id ident = Identifiable.GetId(spawnedObj);
            if (!WorldSyncController.IsSyncableIdent(ident)) return;

            RegionRegistry.RegionSetId reg = (SceneContext.Instance != null && SceneContext.Instance.RegionRegistry != null)
                ? SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId()
                : RegionRegistry.RegionSetId.HOME;

            Rigidbody rb = spawnedObj.GetComponent<Rigidbody>();
            Vector3 vel = rb != null ? rb.velocity : Vector3.zero;
            WorldSyncController.Instance.RequestHostSpawnActor(ident, reg, spawnedObj.transform.position, spawnedObj.transform.rotation, vel);
            WorldSyncController.DestroyTempClientObject(spawnedObj);
        }
    }
}
