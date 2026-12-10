using System;
using HarmonyLib;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game;
using SlimeRancherMP.Game.Sync;
using UnityEngine;

namespace SlimeRancherMP.Patches
{
    /// <summary>
    /// Harmony patches synchronizing Mosaic Slime / Mosaic Largo floating explosive glints
    /// (GlintController, ExplodeOnTouching, DestroyOnWater) with zero impact on single-player.
    /// </summary>
    [HarmonyPatch]
    public static class GlintSyncPatches
    {
        private static bool IsClientBlockingGlints()
        {
            return SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncActors.Value;
        }

        private static bool IsClientSyncingActors()
        {
            if (!SessionAuthority.IsClientMode) return false;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return false;
            if (WorldSyncController.IsLoadingWorld()) return false;
            return true;
        }

        private static bool IsHostSyncingActors()
        {
            if (!SessionAuthority.IsLocalAuthority) return false;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return false;
            if (WorldSyncController.IsLoadingWorld()) return false;
            return true;
        }

        // --- Block autonomous Client Glint simulation (even during save-load, while keeping RegisteredActorBehaviour.Start intact for Host Migration) ---

        [HarmonyPatch(typeof(GlintController), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool GlintController_RegistryUpdate_Prefix()
        {
            return !IsClientBlockingGlints();
        }

        [HarmonyPatch(typeof(GlintController), "Initialize")]
        [HarmonyPrefix]
        private static bool GlintController_Initialize_Prefix()
        {
            return !IsClientBlockingGlints();
        }

        // --- Client slime visibility / cleanup & water dousing ---

        [HarmonyPatch(typeof(GlintController), "OnEnable")]
        [HarmonyPostfix]
        private static void GlintController_OnEnable_Postfix(GlintController __instance)
        {
            if (IsClientSyncingActors() && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnClientSlimeActiveChanged(__instance, true);
            }
        }

        [HarmonyPatch(typeof(GlintController), "OnDisable")]
        [HarmonyPostfix]
        private static void GlintController_OnDisable_Postfix(GlintController __instance)
        {
            if (IsClientSyncingActors() && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnClientSlimeActiveChanged(__instance, false);
            }
        }

        [HarmonyPatch(typeof(GlintController), "OnDestroy")]
        [HarmonyPrefix]
        private static void GlintController_OnDestroy_Prefix(GlintController __instance)
        {
            if (SessionAuthority.IsClientMode && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnClientSlimeDestroyed(__instance);
            }
        }

        [HarmonyPatch(typeof(GlintController), "AddLiquid")]
        [HarmonyPrefix]
        private static bool GlintController_AddLiquid_Prefix(GlintController __instance, Identifiable.Id liquidId)
        {
            if (!IsClientSyncingActors() || WorldSyncController.Instance == null) return true;
            if (Identifiable.IsWater(liquidId))
            {
                WorldSyncController.Instance.Glints.OnClientSlimeWatered(__instance);
            }
            return false;
        }

        // --- Host authoritative Glint lifecycle hooks ---

        [HarmonyPatch(typeof(GlintController), "ChangePhase")]
        [HarmonyPrefix]
        private static void GlintController_ChangePhase_Prefix(GlintController __instance, object __0, out GameObject __state)
        {
            __state = null;
            if (IsHostSyncingActors() && WorldSyncController.Instance != null)
            {
                __state = WorldSyncController.Instance.Glints.OnHostChangePhasePre(__instance, __0);
            }
        }

        [HarmonyPatch(typeof(GlintController), "ChangePhase")]
        [HarmonyPostfix]
        private static void GlintController_ChangePhase_Postfix(GlintController __instance, object __0, GameObject __state)
        {
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnHostChangePhasePost(__instance, __0, __state);
            }
        }

        [HarmonyPatch(typeof(GlintController), "DestroyAllGlints")]
        [HarmonyPrefix]
        private static void GlintController_DestroyAllGlints_Prefix(GlintController __instance)
        {
            if (IsHostSyncingActors() && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnHostDestroyAllPre(__instance);
            }
        }

        [HarmonyPatch(typeof(GlintController), "DestroyAllGlints")]
        [HarmonyPostfix]
        private static void GlintController_DestroyAllGlints_Postfix()
        {
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnHostDestroyAllPost();
            }
        }

        [HarmonyPatch(typeof(GlintController), "OnBeforeRecycle")]
        [HarmonyPrefix]
        private static void GlintController_OnBeforeRecycle_Prefix(GameObject gameObject)
        {
            if (IsHostSyncingActors() && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.Glints.OnHostBeforeRecycle(gameObject);
            }
        }

        // --- Glint Explosion sync (ExplodeOnTouching) ---

        [HarmonyPatch(typeof(ExplodeOnTouching), "OnCollisionEnter")]
        [HarmonyPrefix]
        private static bool ExplodeOnTouching_OnCollisionEnter_Prefix(ExplodeOnTouching __instance)
        {
            if (IsClientSyncingActors() && __instance != null && WorldSyncController.Instance != null)
            {
                if (WorldSyncController.Instance.Glints.IsSyncedClientGlint(__instance.gameObject))
                {
                    // Wait for authoritative Host explosion position & timing (prevents premature/double explosions)
                    return false;
                }
            }
            return true;
        }

        [HarmonyPatch(typeof(ExplodeOnTouching), "Explode")]
        [HarmonyPrefix]
        private static bool ExplodeOnTouching_Explode_Prefix(ExplodeOnTouching __instance)
        {
            if (__instance == null || WorldSyncController.Instance == null) return true;

            if (IsClientSyncingActors())
            {
                GlintSyncModule glints = WorldSyncController.Instance.Glints;
                if (glints.IsSyncedClientGlint(__instance.gameObject) && !glints.IsAllowingClientGlintExplode)
                {
                    return false;
                }
                return true;
            }

            if (IsHostSyncingActors())
            {
                WorldSyncController.Instance.Glints.OnHostExplode(__instance.gameObject);
            }
            return true;
        }

        // --- Glint Water Extinguish sync (DestroyOnWater) ---

        [HarmonyPatch(typeof(DestroyOnWater), "DestroyWithFX")]
        [HarmonyPrefix]
        private static void DestroyOnWater_DestroyWithFX_Prefix(DestroyOnWater __instance)
        {
            if (__instance == null || WorldSyncController.Instance == null) return;

            if (IsHostSyncingActors())
            {
                WorldSyncController.Instance.Glints.OnHostWaterDestroy(__instance.gameObject);
            }
            else if (IsClientSyncingActors())
            {
                GlintSyncModule glints = WorldSyncController.Instance.Glints;
                if (!glints.IsAllowingClientGlintWaterDestroy && glints.IsSyncedClientGlint(__instance.gameObject))
                {
                    glints.OnClientGlintWatered(__instance.gameObject);
                }
            }
        }
    }
}
