using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;
using UnityEngine;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Syncs Ranch plots, upgrades, silos, feeders, gadgets on sites, plort sales, market saturation,
    /// and shared currency (with HUD delta popup feedback). Uses SceneRegistry and InstanceId.
    /// </summary>
    public sealed class RanchModule
    {
        private static readonly FieldInfo GadgetSiteModelField = AccessTools.Field(typeof(GadgetSite), "model");

        public void NotifyLocalCurrencyChanged(int newTotal, int delta)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (Plugin.Instance == null || !Plugin.Instance.SharedMoney.Value) return;

            bool sendAsDelta = SessionAuthority.IsClientMode && delta != 0;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(newTotal);
                pw.WriteBool(sendAsDelta);
                pw.WriteInt32(sendAsDelta ? delta : 0);
                net.SendReliable(PacketType.CurrencySync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPlortSold(Identifiable.Id id, int count)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (id == Identifiable.Id.NONE || count <= 0) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32((int)id);
                pw.WriteInt32(count);
                net.SendReliable(PacketType.PlortSold, pw.ToArray(), -1);
            }
        }

        public void NotifyHostMarketReset(WorldModel wm, int day)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || WorldSyncController.IsApplyingRemote || wm == null || wm.marketSaturation == null) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(day);
                pw.WriteInt32(wm.marketSaturation.Count);
                foreach (KeyValuePair<Identifiable.Id, float> kv in wm.marketSaturation)
                {
                    pw.WriteInt32((int)kv.Key);
                    pw.WriteSingle(kv.Value);
                }
                net.SendReliable(PacketType.MarketSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalSiloChanged(SiloStorage silo)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote || silo == null) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncPlots.Value) return;

            string plotId = SceneRegistry.GetPlotIdForSilo(silo);
            if (string.IsNullOrEmpty(plotId)) return;

            Ammo ammo = silo.GetRelevantAmmo();
            if (ammo == null) return;

            int numSlots = Math.Max(0, silo.numSlots);
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(plotId);
                pw.WriteInt32((int)silo.type);
                pw.WriteInt32(numSlots);
                for (int i = 0; i < numSlots; i++)
                {
                    pw.WriteInt32((int)ammo.GetSlotName(i));
                    pw.WriteInt32(ammo.GetSlotCount(i));
                }
                net.SendReliable(PacketType.SiloSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetPlaced(GadgetSite site, GadgetModel gadgetModel)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote || site == null || gadgetModel == null) return;

            string siteId = SceneRegistry.GetGadgetSiteId(site);
            if (string.IsNullOrEmpty(siteId)) return;

            Quaternion rot = Quaternion.identity;
            GameObject attached = site.GetAttached();
            if (attached != null) rot = attached.transform.rotation;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(siteId);
                pw.WriteInt32((int)gadgetModel.ident);
                pw.WriteQuaternion(rot);
                net.SendReliable(PacketType.GadgetPlaced, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetRemoved(GadgetSite site)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote || site == null) return;

            string siteId = SceneRegistry.GetGadgetSiteId(site);
            if (string.IsNullOrEmpty(siteId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(siteId);
                net.SendReliable(PacketType.GadgetRemoved, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetRotated(GadgetSite site)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote || site == null) return;

            string siteId = SceneRegistry.GetGadgetSiteId(site);
            GameObject attached = site.GetAttached();
            if (string.IsNullOrEmpty(siteId) || attached == null) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(siteId);
                pw.WriteQuaternion(attached.transform.rotation);
                net.SendReliable(PacketType.GadgetRotated, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalFeederSpeed(SlimeFeeder feeder, SlimeFeeder.FeedSpeed speed)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote || feeder == null) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncPlots.Value) return;

            LandPlotLocation loc = feeder.GetComponentInParent<LandPlotLocation>();
            if (loc == null || string.IsNullOrEmpty(loc.id)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(loc.id);
                pw.WriteInt32((int)speed);
                net.SendReliable(PacketType.FeederSpeedSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPlotReplaced(string plotId, LandPlot.Id typeId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(plotId)) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncPlots.Value) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(plotId);
                pw.WriteInt32((int)typeId);
                net.SendReliable(PacketType.PlotReplaced, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPlotUpgraded(string plotId, LandPlot.Upgrade upgrade)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(plotId)) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncPlots.Value) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(plotId);
                pw.WriteInt32((int)upgrade);
                net.SendReliable(PacketType.PlotUpgraded, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalCropPlanted(string plotId, Identifiable.Id cropId, bool isReplacement)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(plotId)) return;
            if (Plugin.Instance == null || !Plugin.Instance.SyncPlots.Value) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(SessionIdentity.LocalInstanceId);
                pw.WriteString(plotId);
                pw.WriteInt32((int)cropId);
                pw.WriteBool(isReplacement);
                net.SendReliable(PacketType.PlotCropPlanted, pw.ToArray(), -1);
            }
        }

        public bool HandlePacket(PacketType type, int senderPeerId, PacketReader pr, byte[] rawPayload, NetworkManager net)
        {
            switch (type)
            {
                case PacketType.CurrencySync:
                    if (Plugin.Instance != null && Plugin.Instance.SharedMoney.Value)
                    {
                        int total = pr.ReadInt32();
                        bool isDelta = pr.HasBytes(5) && pr.ReadBool();
                        int delta = isDelta ? pr.ReadInt32() : 0;

                        if (SessionAuthority.IsLocalAuthority)
                        {
                            if (isDelta && delta != 0)
                            {
                                ApplyRemoteCurrencyDelta(delta);
                            }
                            else
                            {
                                ApplyRemoteCurrency(total);
                            }
                            int authTotal = (SceneContext.Instance != null && SceneContext.Instance.PlayerState != null)
                                ? SceneContext.Instance.PlayerState.GetCurrency()
                                : total;
                            using (PacketWriter pw = PacketWriter.Rent())
                            {
                                pw.WriteInt32(authTotal);
                                pw.WriteBool(false);
                                pw.WriteInt32(0);
                                net.SendReliable(PacketType.CurrencySync, pw.ToArray(), -1);
                            }
                        }
                        else if (!isDelta)
                        {
                            ApplyRemoteCurrency(total);
                        }
                    }
                    return true;

                case PacketType.PlotReplaced:
                    if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string plotId = pr.ReadString();
                        LandPlot.Id plotType = (LandPlot.Id)pr.ReadInt32();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemotePlotReplaced(instId, plotId, plotType);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.PlotReplaced, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.PlotUpgraded:
                    if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string plotId = pr.ReadString();
                        LandPlot.Upgrade upgrade = (LandPlot.Upgrade)pr.ReadInt32();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemotePlotUpgraded(instId, plotId, upgrade);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.PlotUpgraded, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.PlotCropPlanted:
                    if (Plugin.Instance != null && Plugin.Instance.SyncPlots.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string plotId = pr.ReadString();
                        Identifiable.Id cropId = (Identifiable.Id)pr.ReadInt32();
                        bool isReplacement = pr.ReadBool();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteCropPlanted(instId, plotId, cropId, isReplacement);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.PlotCropPlanted, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.PlortSold:
                    {
                        Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                        int count = pr.ReadInt32();
                        ApplyRemotePlortSold(id, count);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.PlortSold, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.MarketSync:
                    if (SessionAuthority.IsClientMode)
                    {
                        int day = pr.ReadInt32();
                        int n = pr.ReadInt32();
                        if (n < 0 || n > 512) return true;
                        Dictionary<Identifiable.Id, float> sat = new Dictionary<Identifiable.Id, float>(n);
                        for (int i = 0; i < n; i++)
                        {
                            Identifiable.Id k = (Identifiable.Id)pr.ReadInt32();
                            float v = pr.ReadSingle();
                            sat[k] = v;
                        }
                        ApplyRemoteMarketSync(day, sat);
                    }
                    return true;

                case PacketType.SiloSync:
                    if (Plugin.Instance == null || Plugin.Instance.SyncPlots.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string plotId = pr.ReadString();
                        SiloStorage.StorageType st = (SiloStorage.StorageType)pr.ReadInt32();
                        int numSlots = pr.ReadInt32();
                        if (numSlots < 0 || numSlots > 64) return true;
                        int[] ids = new int[numSlots];
                        int[] counts = new int[numSlots];
                        for (int i = 0; i < numSlots; i++)
                        {
                            ids[i] = pr.ReadInt32();
                            counts[i] = pr.ReadInt32();
                        }
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteSiloSync(instId, plotId, st, ids, counts);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.SiloSync, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.GadgetPlaced:
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string siteId = pr.ReadString();
                        Gadget.Id gadgetId = (Gadget.Id)pr.ReadInt32();
                        Quaternion rot = pr.ReadQuaternion();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteGadgetPlaced(instId, siteId, gadgetId, rot);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.GadgetPlaced, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.GadgetRemoved:
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string siteId = pr.ReadString();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteGadgetRemoved(instId, siteId);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.GadgetRemoved, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.GadgetRotated:
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string siteId = pr.ReadString();
                        Quaternion rot = pr.ReadQuaternion();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteGadgetRotated(instId, siteId, rot);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.GadgetRotated, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.FeederSpeedSync:
                    if (Plugin.Instance == null || Plugin.Instance.SyncPlots.Value)
                    {
                        string instId = SessionIdentity.NormalizeInstanceId(pr.ReadString());
                        string plotId = pr.ReadString();
                        SlimeFeeder.FeedSpeed speed = (SlimeFeeder.FeedSpeed)pr.ReadInt32();
                        if (instId == SessionIdentity.LocalInstanceId)
                        {
                            ApplyRemoteFeederSpeed(instId, plotId, speed);
                        }
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.FeederSpeedSync, rawPayload, senderPeerId);
                        }
                    }
                    return true;
            }
            return false;
        }

        public static void ApplyRemoteCurrencyDelta(int delta)
        {
            if (!WorldSyncController.IsInWorld() || delta == 0) return;
            PlayerState ps = SceneContext.Instance.PlayerState;
            if (ps == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (delta > 0)
                {
                    ps.AddCurrency(delta, PlayerState.CoinsType.NORM);
                }
                else
                {
                    int spend = Math.Min(ps.GetCurrency(), -delta);
                    if (spend > 0) ps.SpendCurrency(spend, false);
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        public static void ApplyRemoteCurrency(int total)
        {
            if (!WorldSyncController.IsInWorld()) return;
            PlayerState ps = SceneContext.Instance.PlayerState;
            if (ps == null) return;

            int clamped = Math.Max(0, total);
            int delta = clamped - ps.GetCurrency();
            if (delta == 0) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (delta > 0)
                {
                    ps.AddCurrency(delta, PlayerState.CoinsType.NORM);
                }
                else
                {
                    ps.SpendCurrency(-delta, false);
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        public static void ApplyRemotePlotReplaced(string instanceId, string plotId, LandPlot.Id plotType)
        {
            if (!WorldSyncController.IsInWorld() || GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;
            LandPlotLocation loc = SceneRegistry.GetPlotLocation(instanceId, plotId);
            if (loc != null)
            {
                LandPlot oldPlot = loc.GetComponentInChildren<LandPlot>(true);
                if (oldPlot != null && oldPlot.typeId == plotType) return;

                GameObject prefab = GameContext.Instance.LookupDirector.GetPlotPrefab(plotType);
                if (oldPlot != null && prefab != null)
                {
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        loc.Replace(oldPlot, prefab);
                        SceneRegistry.RefreshPlotDynamicChildren(instanceId);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning("[SRMP] Error replicando plot " + plotId + ": " + ex.Message);
                    }
                    finally
                    {
                        WorldSyncController.EndApplyingRemote();
                    }
                    return;
                }
            }

            // Model fallback when plot region is proxied/unloaded
            Dictionary<string, LandPlotModel> allPlots = SceneContext.Instance.GameModel.AllLandPlots();
            LandPlotModel lpm;
            if (allPlots != null && allPlots.TryGetValue(plotId, out lpm) && lpm != null)
            {
                lpm.typeId = plotType;
            }
        }

        public static void ApplyRemotePlotUpgraded(string instanceId, string plotId, LandPlot.Upgrade upgrade)
        {
            if (!WorldSyncController.IsInWorld()) return;
            LandPlotLocation loc = SceneRegistry.GetPlotLocation(instanceId, plotId);
            if (loc != null)
            {
                LandPlot plot = loc.GetComponentInChildren<LandPlot>(true);
                if (plot != null)
                {
                    if (plot.HasUpgrade(upgrade)) return;
                    WorldSyncController.BeginApplyingRemote();
                    try
                    {
                        plot.AddUpgrade(upgrade);
                        SceneRegistry.RefreshPlotDynamicChildren(instanceId);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning("[SRMP] Error replicando mejora en plot " + plotId + ": " + ex.Message);
                    }
                    finally
                    {
                        WorldSyncController.EndApplyingRemote();
                    }
                    return;
                }
            }

            Dictionary<string, LandPlotModel> allPlots = SceneContext.Instance.GameModel.AllLandPlots();
            LandPlotModel lpm;
            if (allPlots != null && allPlots.TryGetValue(plotId, out lpm) && lpm != null && lpm.upgrades != null)
            {
                lpm.upgrades.Add(upgrade);
            }
        }

        public static void ApplyRemoteCropPlanted(string instanceId, string plotId, Identifiable.Id cropId, bool isReplacement)
        {
            if (!WorldSyncController.IsInWorld()) return;
            LandPlotLocation loc = SceneRegistry.GetPlotLocation(instanceId, plotId);
            if (loc == null) return;

            if (cropId == Identifiable.Id.NONE)
            {
                LandPlot plot = loc.GetComponentInChildren<LandPlot>(true);
                if (plot == null || !plot.HasAttached()) return;
                WorldSyncController.BeginApplyingRemote();
                try
                {
                    plot.DestroyAttached();
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[SRMP] Error limpiando cultivo en plot " + plotId + ": " + ex.Message);
                }
                finally
                {
                    WorldSyncController.EndApplyingRemote();
                }
                return;
            }

            GardenCatcher catcher = loc.GetComponentInChildren<GardenCatcher>(true);
            if (catcher == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                catcher.Plant(cropId, isReplacement);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SRMP] Error replicando cultivo en plot " + plotId + ": " + ex.Message);
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemotePlortSold(Identifiable.Id id, int count)
        {
            if (!WorldSyncController.IsInWorld() || SceneContext.Instance.EconomyDirector == null) return;
            WorldSyncController.BeginApplyingRemote();
            try
            {
                SceneContext.Instance.EconomyDirector.RegisterSold(id, count);
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteMarketSync(int day, Dictionary<Identifiable.Id, float> saturations)
        {
            if (!WorldSyncController.IsInWorld() || SceneContext.Instance.EconomyDirector == null || SceneContext.Instance.GameModel == null) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (wm.marketSaturation == null)
                {
                    wm.marketSaturation = new Dictionary<Identifiable.Id, float>();
                }
                else
                {
                    wm.marketSaturation.Clear();
                }

                foreach (KeyValuePair<Identifiable.Id, float> kv in saturations)
                {
                    wm.marketSaturation[kv.Key] = kv.Value;
                }

                SceneContext.Instance.EconomyDirector.ResetPrices(wm, day);
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteSiloSync(string instanceId, string plotId, SiloStorage.StorageType storageType, int[] slotIds, int[] slotCounts)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(plotId) || slotIds == null || slotCounts == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                bool updatedScene = false;
                List<SiloStorage> silos = SceneRegistry.GetSilosForPlot(instanceId, plotId);
                if (silos != null)
                {
                    for (int i = 0; i < silos.Count; i++)
                    {
                        SiloStorage s = silos[i];
                        if (s == null || s.type != storageType) continue;

                        Ammo ammo = s.GetRelevantAmmo();
                        if (ammo != null)
                        {
                            int n = Math.Min(s.numSlots, slotIds.Length);
                            for (int slotIdx = 0; slotIdx < n; slotIdx++)
                            {
                                ammo.Clear(slotIdx);
                                Identifiable.Id itemId = (Identifiable.Id)slotIds[slotIdx];
                                int count = slotCounts[slotIdx];
                                if (itemId != Identifiable.Id.NONE && count > 0)
                                {
                                    ammo.MaybeAddToSpecificSlot(itemId, null, slotIdx, count, true);
                                }
                            }
                            updatedScene = true;
                        }
                    }
                }

                if (!updatedScene)
                {
                    Dictionary<string, LandPlotModel> allPlots = SceneContext.Instance.GameModel.AllLandPlots();
                    LandPlotModel lpm;
                    if (allPlots != null && allPlots.TryGetValue(plotId, out lpm) && lpm != null && lpm.siloAmmo != null)
                    {
                        AmmoModel am;
                        if (lpm.siloAmmo.TryGetValue(storageType, out am) && am != null && am.slots != null)
                        {
                            int n = Math.Min(am.slots.Length, slotIds.Length);
                            for (int slotIdx = 0; slotIdx < n; slotIdx++)
                            {
                                Identifiable.Id itemId = (Identifiable.Id)slotIds[slotIdx];
                                int count = slotCounts[slotIdx];
                                am.slots[slotIdx] = (itemId != Identifiable.Id.NONE && count > 0)
                                    ? new Ammo.Slot(itemId, count)
                                    : null;
                            }
                        }
                    }
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteGadgetPlaced(string instanceId, string siteId, Gadget.Id gadgetId, Quaternion rot)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(siteId) || gadgetId == Gadget.Id.NONE) return;
            if (GameContext.Instance == null || GameContext.Instance.LookupDirector == null) return;

            GadgetDefinition def = GameContext.Instance.LookupDirector.GetGadgetDefinition(gadgetId);
            if (def == null || def.prefab == null) return;

            Dictionary<string, GadgetSiteModel> allSites = SceneContext.Instance.GameModel.AllGadgetSites();
            GadgetSiteModel siteModel = null;
            if (allSites != null) allSites.TryGetValue(siteId, out siteModel);

            GadgetSite sceneSite = SceneRegistry.GetGadgetSite(instanceId, siteId);
            if (siteModel == null && sceneSite != null && GadgetSiteModelField != null)
            {
                siteModel = GadgetSiteModelField.GetValue(sceneSite) as GadgetSiteModel;
            }
            if (siteModel == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (sceneSite != null && sceneSite.HasAttached())
                {
                    if (sceneSite.GetAttachedId() == gadgetId)
                    {
                        GameObject existing = sceneSite.GetAttached();
                        if (existing != null) existing.transform.rotation = rot;
                        return;
                    }
                    sceneSite.DestroyAttached();
                }

                GameObject spawned = SceneContext.Instance.GameModel.InstantiateGadget(def.prefab, siteModel);
                if (spawned != null)
                {
                    spawned.transform.rotation = rot;
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteGadgetRemoved(string instanceId, string siteId)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(siteId)) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                GadgetSite sceneSite = SceneRegistry.GetGadgetSite(instanceId, siteId);
                if (sceneSite != null && sceneSite.HasAttached())
                {
                    sceneSite.DestroyAttached();
                    return;
                }

                Dictionary<string, GadgetSiteModel> allSites = SceneContext.Instance.GameModel.AllGadgetSites();
                GadgetSiteModel siteModel;
                if (allSites != null && allSites.TryGetValue(siteId, out siteModel) && siteModel != null && siteModel.HasAttached())
                {
                    siteModel.Detach();
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteGadgetRotated(string instanceId, string siteId, Quaternion rot)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(siteId)) return;
            GadgetSite sceneSite = SceneRegistry.GetGadgetSite(instanceId, siteId);
            if (sceneSite != null)
            {
                GameObject attached = sceneSite.GetAttached();
                if (attached != null)
                {
                    attached.transform.rotation = rot;
                    return;
                }
            }

            Dictionary<string, GadgetSiteModel> allSites = SceneContext.Instance.GameModel.AllGadgetSites();
            GadgetSiteModel siteModel;
            if (allSites != null && allSites.TryGetValue(siteId, out siteModel) && siteModel != null && siteModel.HasAttached() && siteModel.attached != null && siteModel.attached.transform != null)
            {
                siteModel.attached.transform.rotation = rot;
            }
        }

        private static void ApplyRemoteFeederSpeed(string instanceId, string plotId, SlimeFeeder.FeedSpeed speed)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(plotId)) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                SlimeFeeder feeder = SceneRegistry.GetFeederForPlot(instanceId, plotId);
                if (feeder != null)
                {
                    feeder.SetFeederSpeed(speed);
                }

                Dictionary<string, LandPlotModel> allPlots = SceneContext.Instance.GameModel.AllLandPlots();
                LandPlotModel lpm;
                if (allPlots != null && allPlots.TryGetValue(plotId, out lpm) && lpm != null)
                {
                    lpm.feederCycleSpeed = speed;
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }
    }
}
