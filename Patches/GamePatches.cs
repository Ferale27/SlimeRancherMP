using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using MonomiPark.SlimeRancher.Regions;
using SlimeRancherMP.Core;
using SlimeRancherMP.Game;
using SlimeRancherMP.Net;
using SlimeRancherMP.UI;
using UnityEngine;

namespace SlimeRancherMP.Patches
{
    [HarmonyPatch]
    public static class GamePatches
    {
        public static int ApplyAll(Harmony harmony)
        {
            harmony.PatchAll(typeof(GamePatches).Assembly);
            if (Plugin.Instance == null || Plugin.Instance.EnableVanillaOptimizations == null || Plugin.Instance.EnableVanillaOptimizations.Value)
            {
                EngineOptimizationPatches.Apply(harmony);
            }
            int count = 0;
            foreach (System.Reflection.MethodBase mb in harmony.GetPatchedMethods())
            {
                count++;
            }
            return count;
        }

        private static bool IsClientSyncingActors()
        {
            if (!SessionAuthority.IsClientMode) return false;
            if (Plugin.Instance == null || !Plugin.Instance.SyncActors.Value) return false;
            if (GameContext.Instance != null && GameContext.Instance.AutoSaveDirector != null && GameContext.Instance.AutoSaveDirector.IsLoadingGame())
            {
                return false;
            }
            return true;
        }

        private static bool IsConnectedClient()
        {
            return SessionAuthority.IsClientMode;
        }

        // --- Prevent local pause from freezing Time.timeScale during MP session ---

        [HarmonyPatch(typeof(TimeDirector), "Pause", new Type[] { typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        private static void TimeDirector_Pause_Postfix()
        {
            if (SessionAuthority.IsSessionActive && !Levels.isSpecial())
            {
                Time.timeScale = 1f;
            }
        }

        [HarmonyPatch(typeof(TimeDirector), "Unpause", new Type[] { typeof(bool), typeof(bool) })]
        [HarmonyPostfix]
        private static void TimeDirector_Unpause_Postfix()
        {
            if (SessionAuthority.IsSessionActive && !Levels.isSpecial())
            {
                Time.timeScale = 1f;
            }
        }

        // --- Remote Save Loading & Save Protection on Client ---

        [HarmonyPatch(typeof(FileStorageProvider), "HasGameData")]
        [HarmonyPrefix]
        private static bool FileStorageProvider_HasGameData_Prefix(string name, ref bool __result)
        {
            if (name == WorldSyncController.RemoteSaveName && WorldSyncController.PendingRemoteSaveBytes != null)
            {
                __result = true;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(FileStorageProvider), "GetGameId")]
        [HarmonyPrefix]
        private static bool FileStorageProvider_GetGameId_Prefix(string name, ref string __result)
        {
            if (name == WorldSyncController.RemoteSaveName)
            {
                __result = WorldSyncController.RemoteGameId;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(FileStorageProvider), "GetGameData")]
        [HarmonyPrefix]
        private static bool FileStorageProvider_GetGameData_Prefix(string name, MemoryStream dataStream)
        {
            if (name == WorldSyncController.RemoteSaveName && WorldSyncController.PendingRemoteSaveBytes != null)
            {
                byte[] bytes = WorldSyncController.PendingRemoteSaveBytes;
                dataStream.Write(bytes, 0, bytes.Length);
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(AutoSaveDirector), "SaveAllNow")]
        [HarmonyPrefix]
        private static bool AutoSaveDirector_SaveAllNow_Prefix(ref bool __result)
        {
            if (IsConnectedClient())
            {
                __result = true;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(AutoSaveDirector), "BeginLoad", new Type[] { typeof(string), typeof(string), typeof(Action) })]
        [HarmonyPrefix]
        private static void AutoSaveDirector_BeginLoad_Prefix(string gameName)
        {
            if (!string.IsNullOrEmpty(gameName) && gameName != WorldSyncController.RemoteGameName)
            {
                WorldSyncController.CurrentLocalSaveKey = gameName;
            }
        }

        [HarmonyPatch(typeof(AutoSaveDirector), "LoadNewGame")]
        [HarmonyPrefix]
        private static void AutoSaveDirector_LoadNewGame_Prefix(string displayName)
        {
            if (!string.IsNullOrEmpty(displayName))
            {
                WorldSyncController.CurrentLocalSaveKey = displayName;
            }
        }

        [HarmonyPatch(typeof(AutoSaveDirector), "SaveGame")]
        [HarmonyPrefix]
        private static bool AutoSaveDirector_SaveGame_Prefix()
        {
            if (IsConnectedClient()) return false;
            if (WorldSyncController.Instance != null && SessionAuthority.IsLocalAuthority)
            {
                WorldSyncController.Instance.SaveHostSidecarNow();
            }
            return true;
        }

        [HarmonyPatch(typeof(AutoSaveDirector), "OnGameLoaded")]
        [HarmonyPostfix]
        private static void AutoSaveDirector_OnGameLoaded_Postfix(AutoSaveDirector __instance)
        {
            if (!IsConnectedClient() && __instance != null && __instance.SavedGame != null && __instance.SavedGame.GameState != null)
            {
                if (WorldSyncController.IsLoadedFromRemoteMemory(__instance))
                {
                    WorldSyncController.RebindLoadedSaveToLocalSlot(SessionIdentity.CurrentWorld ?? WorldMetadata.CreateNew(false));
                    WorldSyncController.ClearPendingRemoteSave();
                }
                else
                {
                    string canonicalGameName = __instance.SavedGame.GameState.gameName;
                    if (!string.IsNullOrEmpty(canonicalGameName) && canonicalGameName != WorldSyncController.RemoteGameName)
                    {
                        WorldSyncController.CurrentLocalSaveKey = canonicalGameName;
                    }
                }
            }
            if (WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.OnLocalGameLoaded();
            }
        }

        // --- Input & Cursor isolation while MP menu or chat is open ---

        [HarmonyPatch(typeof(vp_FPInput), "UpdateCursorLock")]
        [HarmonyPrefix]
        private static bool FPInput_UpdateCursorLock_Prefix()
        {
            if (MultiplayerUI.ShouldCaptureInput)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(vp_FPInput), "Update")]
        [HarmonyPrefix]
        private static bool FPInput_Update_Prefix()
        {
            return !MultiplayerUI.ShouldCaptureInput;
        }

        [HarmonyPatch(typeof(vp_FPInput), "GetMouseLook")]
        [HarmonyPrefix]
        private static bool FPInput_GetMouseLook_Prefix(ref Vector2 __result)
        {
            if (MultiplayerUI.ShouldCaptureInput)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(vp_FPInput), "GetMouseLookRaw")]
        [HarmonyPrefix]
        private static bool FPInput_GetMouseLookRaw_Prefix(ref Vector2 __result)
        {
            if (MultiplayerUI.ShouldCaptureInput)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }

        // --- Shared Money ---

        [HarmonyPatch(typeof(PlayerState), "AddCurrency")]
        [HarmonyPostfix]
        private static void PlayerState_AddCurrency_Postfix(PlayerState __instance, int adjust)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || adjust <= 0) return;
            WorldSyncController.Instance.NotifyLocalCurrencyChanged(__instance.GetCurrency(), adjust);
        }

        [HarmonyPatch(typeof(PlayerState), "SpendCurrency")]
        [HarmonyPostfix]
        private static void PlayerState_SpendCurrency_Postfix(PlayerState __instance, int adjust)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || adjust <= 0) return;
            WorldSyncController.Instance.NotifyLocalCurrencyChanged(__instance.GetCurrency(), -adjust);
        }

        // --- Block A: Keys, Doors, Gordos, TreasurePods, PuzzleSlots ---

        [HarmonyPatch(typeof(PlayerState), "AddKey")]
        [HarmonyPostfix]
        private static void PlayerState_AddKey_Postfix()
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalKeysChanged(1);
        }

        [HarmonyPatch(typeof(PlayerState), "SpendKey")]
        [HarmonyPostfix]
        private static void PlayerState_SpendKey_Postfix(bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalKeysChanged(-1);
        }

        [HarmonyPatch(typeof(AccessDoor), "CurrState", MethodType.Setter)]
        [HarmonyPostfix]
        private static void AccessDoor_CurrState_Postfix(AccessDoor __instance, AccessDoor.State value)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalDoorStateChanged(__instance.id, value);
        }

        [HarmonyPatch(typeof(GordoEat), "MaybeEat")]
        [HarmonyPrefix]
        private static bool GordoEat_MaybeEat_Prefix(ref bool __result)
        {
            if (IsClientSyncingActors())
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(GordoEat), "SetEatenCount")]
        [HarmonyPostfix]
        private static void GordoEat_SetEatenCount_Postfix(GordoEat __instance, int eatenCount)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            if (eatenCount == GordoEat.ALREADY_BURST_FLAG) return;
            WorldSyncController.Instance.NotifyHostGordoEatenCount(__instance.id, eatenCount);
        }

        [HarmonyPatch(typeof(GordoRewardsBase), "GiveRewards")]
        [HarmonyPrefix]
        private static bool GordoRewardsBase_GiveRewards_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(TreasurePod), "Activate")]
        [HarmonyPostfix]
        private static void TreasurePod_Activate_Postfix(TreasurePod __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalTreasurePodOpened(__instance.id);
        }

        [HarmonyPatch(typeof(PuzzleSlot), "OnFilledChanged")]
        [HarmonyPostfix]
        private static void PuzzleSlot_OnFilledChanged_Postfix(PuzzleSlot __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            Dictionary<string, PuzzleSlotModel> slots = SceneContext.Instance != null && SceneContext.Instance.GameModel != null
                ? SceneContext.Instance.GameModel.AllSlots()
                : null;
            PuzzleSlotModel sm;
            if (slots != null && slots.TryGetValue(__instance.id, out sm) && sm != null && sm.filled)
            {
                WorldSyncController.Instance.NotifyLocalPuzzleSlotFilled(__instance.id);
            }
        }

        // --- Block B: Market, Silos, Gadgets ---

        private static readonly System.Reflection.FieldInfo SiloCatcherStorageField =
            AccessTools.Field(typeof(SiloCatcher), "storageSilo");

        [HarmonyPatch(typeof(EconomyDirector), "RegisterSold")]
        [HarmonyPostfix]
        private static void EconomyDirector_RegisterSold_Postfix(Identifiable.Id id, int count)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalPlortSold(id, count);
        }

        [HarmonyPatch(typeof(EconomyDirector), "ResetPrices")]
        [HarmonyPostfix]
        private static void EconomyDirector_ResetPrices_Postfix(WorldModel worldModel, int day)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyHostMarketReset(worldModel, day);
        }

        [HarmonyPatch(typeof(SiloStorage), "MaybeAddIdentifiable", new System.Type[] { typeof(Identifiable.Id), typeof(int), typeof(int), typeof(bool) })]
        [HarmonyPostfix]
        private static void SiloStorage_MaybeAddIdentifiable_Postfix(SiloStorage __instance, bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalSiloChanged(__instance);
        }

        [HarmonyPatch(typeof(SiloCatcher), "Remove")]
        [HarmonyPostfix]
        private static void SiloCatcher_Remove_Postfix(SiloCatcher __instance, bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            if (SiloCatcherStorageField != null)
            {
                SiloStorage silo = SiloCatcherStorageField.GetValue(__instance) as SiloStorage;
                if (silo != null)
                {
                    WorldSyncController.Instance.NotifyLocalSiloChanged(silo);
                }
            }
        }

        [HarmonyPatch(typeof(GadgetSite), "SetAttached")]
        [HarmonyPostfix]
        private static void GadgetSite_SetAttached_Postfix(GadgetSite __instance, MonomiPark.SlimeRancher.DataModel.GadgetModel gadgetModel)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null || gadgetModel == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetPlaced(__instance, gadgetModel);
        }

        [HarmonyPatch(typeof(GadgetSite), "DestroyAttached")]
        [HarmonyPostfix]
        private static void GadgetSite_DestroyAttached_Postfix(GadgetSite __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetRemoved(__instance);
        }

        [HarmonyPatch(typeof(GadgetSite), "OnRotateCW")]
        [HarmonyPostfix]
        private static void GadgetSite_OnRotateCW_Postfix(GadgetSite __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetRotated(__instance);
        }

        [HarmonyPatch(typeof(GadgetSite), "OnRotateCCW")]
        [HarmonyPostfix]
        private static void GadgetSite_OnRotateCCW_Postfix(GadgetSite __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetRotated(__instance);
        }

        [HarmonyPatch(typeof(GadgetSite), "RotateToPlayer")]
        [HarmonyPostfix]
        private static void GadgetSite_RotateToPlayer_Postfix(GadgetSite __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetRotated(__instance);
        }

        // --- Block C: Refinery, Blueprints, Gadgets Inventory, Switches, Oasis, Feeder, Sleep ---

        [HarmonyPatch(typeof(GadgetDirector), "AddToRefinery", new System.Type[] { typeof(Identifiable.Id), typeof(int), typeof(bool) })]
        [HarmonyPostfix]
        private static void GadgetDirector_AddToRefinery_Postfix(int __result)
        {
            if (__result <= 0 || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(GadgetDirector), "TryToSpendFromRefinery")]
        [HarmonyPostfix]
        private static void GadgetDirector_TryToSpendFromRefinery_Postfix(bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(GadgetDirector), "AddBlueprint")]
        [HarmonyPostfix]
        private static void GadgetDirector_AddBlueprint_Postfix(bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(GadgetDirector), "AddGadget")]
        [HarmonyPostfix]
        private static void GadgetDirector_AddGadget_Postfix()
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(GadgetDirector), "SpendGadget")]
        [HarmonyPostfix]
        private static void GadgetDirector_SpendGadget_Postfix()
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(GadgetDirector), "RemoveGadget")]
        [HarmonyPostfix]
        private static void GadgetDirector_RemoveGadget_Postfix(bool __result)
        {
            if (!__result || WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalGadgetsInventoryChanged();
        }

        [HarmonyPatch(typeof(WorldStateMasterSwitch), "SetStateForAll")]
        [HarmonyPostfix]
        private static void WorldStateMasterSwitch_SetStateForAll_Postfix(WorldStateMasterSwitch __instance, SwitchHandler.State state, bool immediate)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalSwitchStateChanged(__instance.id, state, immediate);
        }

        [HarmonyPatch(typeof(Oasis), "SetLive")]
        [HarmonyPostfix]
        private static void Oasis_SetLive_Postfix(Oasis __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalOasisLive(__instance.id);
        }

        [HarmonyPatch(typeof(SlimeFeeder), "SetFeederSpeed")]
        [HarmonyPostfix]
        private static void SlimeFeeder_SetFeederSpeed_Postfix(SlimeFeeder __instance, SlimeFeeder.FeedSpeed speed)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            WorldSyncController.Instance.NotifyLocalFeederSpeed(__instance, speed);
        }

        [HarmonyPatch(typeof(TimeDirector), "FastForwardTo")]
        [HarmonyPrefix]
        private static void TimeDirector_FastForwardTo_Prefix(TimeDirector __instance, ref double fastForwardUntil)
        {
            if (SessionAuthority.IsClientMode && WorldSyncController.IsLocalDeathFastForward && !WorldSyncController.IsApplyingRemote && __instance != null)
            {
                // Individual client knockout must not warp shared world time; keep respawn/ammo-loss native without skipping hours.
                fastForwardUntil = __instance.WorldTime();
            }
        }

        [HarmonyPatch(typeof(TimeDirector), "FastForwardTo")]
        [HarmonyPostfix]
        private static void TimeDirector_FastForwardTo_Postfix(double fastForwardUntil)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.IsLocalDeathFastForward || WorldSyncController.Instance == null) return;
            WorldSyncController.Instance.NotifyLocalFastForward(fastForwardUntil);
        }

        [HarmonyPatch(typeof(AmbianceDirector), "RandomWeather")]
        [HarmonyPrefix]
        private static bool AmbianceDirector_RandomWeather_Prefix(ref AmbianceDirector.Weather __result)
        {
            if (IsClientSyncingActors() && WorldSyncController.IsInWorld() && WorldSyncController.Instance != null && WorldSyncController.Instance.IsClientWorldReady)
            {
                WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
                if (wm != null)
                {
                    __result = wm.currWeather;
                    return false;
                }
            }
            return true;
        }

        [HarmonyPatch(typeof(FirestormActivator), "MaybeStartFirestorm")]
        [HarmonyPrefix]
        private static bool FirestormActivator_MaybeStartFirestorm_Prefix()
        {
            return !(IsClientSyncingActors() && WorldSyncController.IsInWorld());
        }

        // --- Range Exchange (ExchangeDirector / ExchangeAcceptor / ProgressDirector) Sync ---

        [HarmonyPatch(typeof(ExchangeDirector), "SetupPendingOfferRanchers")]
        [HarmonyPrefix]
        private static bool ExchangeDirector_SetupPendingOfferRanchers_Prefix()
        {
            return !(SessionAuthority.IsClientMode && WorldSyncController.IsInWorld());
        }

        [HarmonyPatch(typeof(ExchangeDirector), "SetupPendingOfferRanchers")]
        [HarmonyPostfix]
        private static void ExchangeDirector_SetupPendingOfferRanchers_Postfix()
        {
            if (SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        [HarmonyPatch(typeof(ExchangeDirector), "PrepareNextDailyOffer")]
        [HarmonyPrefix]
        private static bool ExchangeDirector_PrepareNextDailyOffer_Prefix()
        {
            return !(SessionAuthority.IsClientMode && WorldSyncController.IsInWorld());
        }

        [HarmonyPatch(typeof(ExchangeDirector), "SelectDailyOffer")]
        [HarmonyPrefix]
        private static bool ExchangeDirector_SelectDailyOffer_Prefix(string rancherId, bool isFirstOffer, ref bool __result)
        {
            if (SessionAuthority.IsClientMode && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.RequestSelectDailyOffer(rancherId, isFirstOffer);
                __result = true;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(ExchangeDirector), "SelectDailyOffer")]
        [HarmonyPostfix]
        private static void ExchangeDirector_SelectDailyOffer_Postfix(bool __result)
        {
            if (__result && SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        [HarmonyPatch(typeof(ExchangeDirector), "TryAccept")]
        [HarmonyPostfix]
        private static void ExchangeDirector_TryAccept_Postfix(bool __result)
        {
            if (__result && SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        [HarmonyPatch(typeof(ExchangeDirector), "RewardsDidSpawn")]
        [HarmonyPostfix]
        private static void ExchangeDirector_RewardsDidSpawn_Postfix()
        {
            if (SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        [HarmonyPatch(typeof(ExchangeAcceptor), "OnTriggerEnter")]
        [HarmonyPrefix]
        private static bool ExchangeAcceptor_OnTriggerEnter_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(ProgressDirector), "SetProgress")]
        [HarmonyPostfix]
        private static void ProgressDirector_SetProgress_Postfix()
        {
            if (SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        [HarmonyPatch(typeof(ProgressDirector), "SetUniqueProgress")]
        [HarmonyPostfix]
        private static void ProgressDirector_SetUniqueProgress_Postfix()
        {
            if (SessionAuthority.IsLocalAuthority && !WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyHostExchangeChanged();
            }
        }

        // --- Host Remote-Region Visual Suppression (headless simulation outside Host view) ---

        [HarmonyPatch(typeof(Region), "Unproxy")]
        [HarmonyPostfix]
        private static void Region_Unproxy_Postfix(Region __instance)
        {
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.OnHostRegionUnproxied(__instance);
            }
        }

        [HarmonyPatch(typeof(Region), "AddNonProxiedReference")]
        [HarmonyPostfix]
        private static void Region_AddNonProxiedReference_Postfix(Region __instance)
        {
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.OnHostRegionProxyRefChanged(__instance);
            }
        }

        [HarmonyPatch(typeof(Region), "RemoveNonProxiedReference")]
        [HarmonyPostfix]
        private static void Region_RemoveNonProxiedReference_Postfix(Region __instance)
        {
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.OnHostRegionProxyRefChanged(__instance);
            }
        }

        [HarmonyPatch(typeof(Region), "OnRegionSetDeactivated")]
        [HarmonyPrefix]
        private static void Region_OnRegionSetDeactivated_Prefix(Region __instance)
        {
            if (SessionAuthority.IsLocalAuthority && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.OnHostRegionSetDeactivated(__instance);
            }
        }

        // --- Ranch Plot Sync ---

        [HarmonyPatch(typeof(LandPlotLocation), "Replace")]
        [HarmonyPostfix]
        private static void LandPlotLocation_Replace_Postfix(LandPlotLocation __instance, GameObject replacementPrefab)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || replacementPrefab == null) return;
            LandPlot newPlot = replacementPrefab.GetComponent<LandPlot>();
            if (newPlot == null) newPlot = replacementPrefab.GetComponentInChildren<LandPlot>();
            if (newPlot != null)
            {
                WorldSyncController.Instance.NotifyLocalPlotReplaced(__instance.id, newPlot.typeId);
            }
        }

        [HarmonyPatch(typeof(LandPlot), "AddUpgrade")]
        [HarmonyPostfix]
        private static void LandPlot_AddUpgrade_Postfix(LandPlot __instance, LandPlot.Upgrade upgrade)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null) return;
            LandPlotLocation loc = __instance.GetComponentInParent<LandPlotLocation>();
            if (loc != null)
            {
                WorldSyncController.Instance.NotifyLocalPlotUpgraded(loc.id, upgrade);
            }
        }

        [HarmonyPatch(typeof(GardenCatcher), "OnTriggerEnter")]
        [HarmonyPrefix]
        private static bool GardenCatcher_OnTriggerEnter_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(GardenCatcher), "Plant")]
        [HarmonyPostfix]
        private static void GardenCatcher_Plant_Postfix(GardenCatcher __instance, Identifiable.Id cropId, bool isReplacement)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            LandPlotLocation loc = __instance.GetComponentInParent<LandPlotLocation>();
            if (loc != null)
            {
                WorldSyncController.Instance.NotifyLocalCropPlanted(loc.id, cropId, isReplacement);
            }
        }

        [HarmonyPatch(typeof(LandPlot), "DestroyAttached")]
        [HarmonyPostfix]
        private static void LandPlot_DestroyAttached_Postfix(LandPlot __instance)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || __instance == null) return;
            if (__instance.typeId != LandPlot.Id.GARDEN) return;
            LandPlotLocation loc = __instance.GetComponentInParent<LandPlotLocation>();
            if (loc != null)
            {
                WorldSyncController.Instance.NotifyLocalCropPlanted(loc.id, Identifiable.Id.NONE, true);
            }
        }

        // --- Client Simulation Lock (Puppet Mode) ---

        [HarmonyPatch(typeof(CellDirector), "Update")]
        [HarmonyPrefix]
        private static bool CellDirector_Update_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(CellDirector), "Despawn")]
        [HarmonyPrefix]
        private static bool CellDirector_Despawn_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(DirectedActorSpawner), "CanSpawn")]
        [HarmonyPrefix]
        private static bool DirectedActorSpawner_CanSpawn_Prefix(ref bool __result)
        {
            if (IsClientSyncingActors())
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(DirectedActorSpawner), "CanSpawnSomething")]
        [HarmonyPrefix]
        private static bool DirectedActorSpawner_CanSpawnSomething_Prefix(ref bool __result)
        {
            if (IsClientSyncingActors())
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(SpawnerTrigger), "OnTriggerEnter")]
        [HarmonyPrefix]
        private static bool SpawnerTrigger_OnTriggerEnter_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(DirectedCrateSpawner), "Spawn")]
        [HarmonyPrefix]
        private static bool DirectedCrateSpawner_Spawn_Prefix()
        {
            return !(SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncActors.Value);
        }

        [HarmonyPatch(typeof(BreakOnImpactBase), "BreakOpen")]
        [HarmonyPrefix]
        private static bool BreakOnImpactBase_BreakOpen_Prefix(BreakOnImpactBase __instance)
        {
            if (!IsClientSyncingActors()) return true;
            if (__instance != null && WorldSyncController.Instance != null)
            {
                PuppetActor puppet = __instance.GetComponent<PuppetActor>();
                if (puppet != null && puppet.HostActorId > 0 && (puppet.IsLocallyOwned || puppet.WasRecentlyLocallyOwned(2.0f)))
                {
                    WorldSyncController.Instance.RequestBreakCrateOnHost(puppet.HostActorId);
                }
            }
            return false;
        }

        [HarmonyPatch(typeof(SpawnResource), "Update")]
        [HarmonyPrefix]
        private static bool SpawnResource_Update_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeSubbehaviourPlexer), "RegistryFixedUpdate")]
        [HarmonyPrefix]
        private static bool SlimeSubbehaviourPlexer_RegistryFixedUpdate_Prefix()
        {
            // Host-side client-owned slimes use native RegisterBehaviorBlocker() instead of per-FixedUpdate checks
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeEmotions), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool SlimeEmotions_RegistryUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeFaceAnimator), "Start")]
        [HarmonyPostfix]
        private static void SlimeFaceAnimator_Start_Postfix(SlimeFaceAnimator __instance)
        {
            if (!IsClientSyncingActors() || __instance == null) return;
            PuppetActor puppet = __instance.GetComponentInParent<PuppetActor>();
            if (puppet != null)
            {
                puppet.ReapplySlimeVisualState();
            }
        }

        [HarmonyPatch(typeof(SlimeFaceAnimator), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool SlimeFaceAnimator_RegistryUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeFeral), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool SlimeFeral_RegistryUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(ChickenRandomMove), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool ChickenRandomMove_RegistryUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(ResourceCycle), "RegistryUpdate")]
        [HarmonyPrefix]
        private static bool ResourceCycle_RegistryUpdate_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeFeeder), "ProcessFeedOperation")]
        [HarmonyPrefix]
        private static bool SlimeFeeder_ProcessFeedOperation_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(PlortCollector), "StartCollection")]
        [HarmonyPrefix]
        private static bool PlortCollector_StartCollection_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeEat), "EatAndTransform")]
        [HarmonyPrefix]
        private static bool SlimeEat_EatAndTransform_Prefix()
        {
            return !IsClientSyncingActors();
        }

        [HarmonyPatch(typeof(SlimeEat), "EatAndProduce")]
        [HarmonyPrefix]
        private static bool SlimeEat_EatAndProduce_Prefix()
        {
            return !IsClientSyncingActors();
        }

        // --- Event-driven Vacuumable Ownership & Vacpack Expel Sync ---

        private static void NotifyPuppetVacuumChanged(Vacuumable vac)
        {
            if (!IsClientSyncingActors() || vac == null) return;
            PuppetActor puppet = vac.GetComponent<PuppetActor>();
            if (puppet != null && puppet.HostActorId > 0)
            {
                puppet.OnVacuumStateChanged();
            }
        }

        [HarmonyPatch(typeof(Vacuumable), "capture")]
        [HarmonyPostfix]
        private static void Vacuumable_capture_Postfix(Vacuumable __instance)
        {
            NotifyPuppetVacuumChanged(__instance);
        }

        [HarmonyPatch(typeof(Vacuumable), "release")]
        [HarmonyPostfix]
        private static void Vacuumable_release_Postfix(Vacuumable __instance)
        {
            NotifyPuppetVacuumChanged(__instance);
        }

        [HarmonyPatch(typeof(Vacuumable), "SetHeld")]
        [HarmonyPostfix]
        private static void Vacuumable_SetHeld_Postfix(Vacuumable __instance)
        {
            NotifyPuppetVacuumChanged(__instance);
        }

        [HarmonyPatch(typeof(WeaponVacuum), "ExpelHeld")]
        [HarmonyPrefix]
        private static void WeaponVacuum_ExpelHeld_Prefix()
        {
            if (IsClientSyncingActors() && !WorldSyncController.IsApplyingRemote)
            {
                WorldSyncController.IsSuppressingPuppetVacRelease = true;
            }
        }

        [HarmonyPatch(typeof(WeaponVacuum), "ExpelHeld")]
        [HarmonyPostfix]
        private static void WeaponVacuum_ExpelHeld_Postfix()
        {
            WorldSyncController.IsSuppressingPuppetVacRelease = false;
            if (!WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyLocalVacExpelled();
            }
        }

        [HarmonyPatch(typeof(WeaponVacuum), "Expel", new Type[] { typeof(GameObject), typeof(bool) })]
        [HarmonyPrefix]
        private static void WeaponVacuum_Expel_Prefix(GameObject toExpel)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || toExpel == null) return;
            if (!IsClientSyncingActors()) return;

            WorldSyncController.IsSuppressingPuppetVacRelease = true;

            // Only flag ammo expulsion if toExpel is a prefab (not an already-mapped world instance)
            if (WorldSyncController.Instance.GetMappedHostActorId(toExpel) == 0)
            {
                WorldSyncController.IsClientExpelling = true;
                WorldSyncController.LastClientExpelledObj = null;
            }
        }

        [HarmonyPatch(typeof(WeaponVacuum), "Expel", new Type[] { typeof(GameObject), typeof(bool) })]
        [HarmonyPostfix]
        private static void WeaponVacuum_Expel_Postfix(GameObject toExpel)
        {
            WorldSyncController.IsSuppressingPuppetVacRelease = false;

            if (!WorldSyncController.IsApplyingRemote && WorldSyncController.Instance != null)
            {
                WorldSyncController.Instance.NotifyLocalVacExpelled();
            }

            bool wasExpellingAmmo = WorldSyncController.IsClientExpelling;
            GameObject spawnedObj = WorldSyncController.LastClientExpelledObj;
            WorldSyncController.IsClientExpelling = false;
            WorldSyncController.LastClientExpelledObj = null;

            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || toExpel == null) return;
            if (!IsClientSyncingActors()) return;

            // Case 1: Held synced actor released from vacpack tip
            long hostId = WorldSyncController.Instance.GetMappedHostActorId(toExpel);
            if (hostId > 0)
            {
                PuppetActor puppet = toExpel.GetComponent<PuppetActor>();
                Rigidbody rbHeld = toExpel.GetComponent<Rigidbody>();
                Vector3 velHeld = rbHeld != null ? rbHeld.velocity : Vector3.zero;
                Vector3 clampedVel = velHeld;
                Vector3 safePosHeld = WorldSyncController.ClampSafeSpawnPosition(toExpel.transform.position, ref clampedVel);
                // Preserve full throw velocity for crates so point-blank throws still break on Host impact
                Vector3 sendVel = WorldSyncController.IsCrateIdent(Identifiable.GetId(toExpel)) ? velHeld : clampedVel;
                toExpel.transform.position = safePosHeld;
                WorldSyncController.Instance.ReleaseActorOwnership(hostId, safePosHeld, toExpel.transform.rotation, sendVel);
                if (puppet != null) puppet.SetLocalOwnership(false);
                return;
            }

            // Case 2: Ammo shot from tank (Expel instantiated spawnedObj from prefab toExpel)
            if (wasExpellingAmmo && spawnedObj != null)
            {
                Identifiable.Id ident = Identifiable.GetId(spawnedObj);
                if (!WorldSyncController.IsSyncableIdent(ident)) return;

                Rigidbody rb = spawnedObj.GetComponent<Rigidbody>();
                Vector3 vel = rb != null ? rb.velocity : Vector3.zero;
                Vector3 safePos = WorldSyncController.ClampSafeSpawnPosition(spawnedObj.transform.position, ref vel);
                RegionRegistry.RegionSetId reg = RegionRegistry.RegionSetId.HOME;
                if (SceneContext.Instance != null && SceneContext.Instance.RegionRegistry != null)
                {
                    reg = SceneContext.Instance.RegionRegistry.GetCurrentRegionSetId();
                }

                bool hasEmotions = false;
                float hunger = 0f;
                float agitation = 0f;
                float fear = 0f;
                SlimeEmotions se = spawnedObj.GetComponent<SlimeEmotions>();
                if (se != null)
                {
                    System.Collections.Generic.IEnumerable<SlimeEmotions.EmotionState> states = se.GetAll();
                    if (states != null)
                    {
                        foreach (SlimeEmotions.EmotionState st in states)
                        {
                            if (st == null) continue;
                            if (st.emotion == SlimeEmotions.Emotion.HUNGER) { hunger = st.currVal; hasEmotions = true; }
                            else if (st.emotion == SlimeEmotions.Emotion.AGITATION) { agitation = st.currVal; hasEmotions = true; }
                            else if (st.emotion == SlimeEmotions.Emotion.FEAR) { fear = st.currVal; hasEmotions = true; }
                        }
                    }
                }

                WorldSyncController.Instance.RequestHostSpawnActor(
                    ident, reg, safePos, spawnedObj.transform.rotation, vel,
                    hasEmotions, hunger, agitation, fear);
                WorldSyncController.DestroyTempClientObject(spawnedObj);
            }
        }

        [HarmonyPatch(typeof(GameModel), "InstantiateActor", new Type[]
        {
            typeof(long),
            typeof(GameObject),
            typeof(RegionRegistry.RegionSetId),
            typeof(Vector3),
            typeof(Quaternion),
            typeof(bool),
            typeof(bool)
        })]
        [HarmonyPostfix]
        private static void GameModel_InstantiateActor_Postfix(
            long actorId,
            RegionRegistry.RegionSetId regionSetId,
            Vector3 pos,
            Quaternion rot,
            GameObject __result)
        {
            if (WorldSyncController.Instance == null || __result == null) return;
            Identifiable.Id ident = Identifiable.GetId(__result);
            if (ident == Identifiable.Id.NONE) return;

            if (IsConnectedClient())
            {
                if (WorldSyncController.IsClientExpelling)
                {
                    WorldSyncController.LastClientExpelledObj = __result;
                    return;
                }
                if (WorldSyncController.IsSuppressingRemotePodSpawns && WorldSyncController.IsSyncableIdent(ident))
                {
                    // Physical TreasurePod rewards are spawned authoritatively by Host via ActorSpawned
                    WorldSyncController.DestroyTempClientObject(__result);
                    return;
                }
                bool isLoading = GameContext.Instance != null
                    && GameContext.Instance.AutoSaveDirector != null
                    && GameContext.Instance.AutoSaveDirector.IsLoadingGame();
                if (!isLoading && !WorldSyncController.IsApplyingRemote && WorldSyncController.IsSyncableIdent(ident))
                {
                    WorldSyncController.Instance.RegisterOrDeduplicateClientActor(actorId, ident, __result);
                }
                return;
            }

            if (WorldSyncController.IsApplyingRemote) return;
            WorldSyncController.Instance.NotifyLocalActorSpawned(actorId, ident, regionSetId, pos, rot, __result);
        }

        [HarmonyPatch(typeof(Destroyer), "DestroyActor")]
        [HarmonyPrefix]
        private static void Destroyer_DestroyActor_Prefix(GameObject actorObj)
        {
            if (WorldSyncController.IsApplyingRemote || WorldSyncController.Instance == null || actorObj == null) return;
            WorldSyncController.Instance.NotifyLocalActorDestroyed(actorObj);
        }
    }
}
