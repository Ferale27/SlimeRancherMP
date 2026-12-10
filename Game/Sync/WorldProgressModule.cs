using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MonomiPark.SlimeRancher.DataModel;
using SlimeRancherMP.Core;
using SlimeRancherMP.Net;

namespace SlimeRancherMP.Game.Sync
{
    /// <summary>
    /// Syncs world exploration & progression state: keys, doors, Gordos, treasure pods,
    /// puzzle slots, refinery/blueprints/gadgets inventory, switches, oases, and world time.
    /// Uses SceneRegistry instead of FindObjectsOfType scans.
    /// </summary>
    public sealed class WorldProgressModule
    {
        private static readonly MethodInfo GordoSetEatenCountMethod = AccessTools.Method(typeof(GordoEat), "SetEatenCount", new Type[] { typeof(int) });
        private static readonly MethodInfo SwitchSetStateForAllMethod = AccessTools.Method(typeof(WorldStateMasterSwitch), "SetStateForAll", new Type[] { typeof(SwitchHandler.State), typeof(bool) });
        private static readonly FieldInfo ExchangeOnOfferChangedField = AccessTools.Field(typeof(ExchangeDirector), "onOfferChanged");
        private static readonly MethodInfo ProgressNoteChangedMethod = AccessTools.Method(typeof(ProgressDirector), "NoteProgressChanged", new Type[] { typeof(ProgressDirector.ProgressType) });

        private float _nextWorldTimeSync;
        private bool _hasLastWorldModelState;
        private float _lastEconSeed;
        private int _lastWeather;
        private double _lastWeatherUntil;
        private int _lastFirestormMode;
        private int _lastFirestormAmbianceMode;
        private double _lastNextFirestormTime;
        private double _lastEndFirestormTime;
        private double _lastEndFirecolumnsTime;
        private int _lastMarketChecksum;
        private int _lastExchangeChecksum;
        private bool _exchangeDirty;
        private byte[] _pendingWorldModelPayload;
        private byte[] _pendingExchangePayload;

        public bool HasPendingWorldModel { get { return _pendingWorldModelPayload != null; } }
        public bool HasPendingExchange { get { return _pendingExchangePayload != null; } }

        public void Reset()
        {
            _nextWorldTimeSync = 0f;
            _hasLastWorldModelState = false;
            _lastEconSeed = 0f;
            _lastWeather = 0;
            _lastWeatherUntil = 0.0;
            _lastFirestormMode = 0;
            _lastFirestormAmbianceMode = 0;
            _lastNextFirestormTime = 0.0;
            _lastEndFirestormTime = 0.0;
            _lastEndFirecolumnsTime = 0.0;
            _lastMarketChecksum = 0;
            _lastExchangeChecksum = 0;
            _exchangeDirty = false;
            _pendingWorldModelPayload = null;
            _pendingExchangePayload = null;
        }

        public void ApplyPendingWorldModelIfAny()
        {
            if (_pendingWorldModelPayload == null || !WorldSyncController.IsInWorld()) return;
            byte[] data = _pendingWorldModelPayload;
            _pendingWorldModelPayload = null;
            using (PacketReader pr = new PacketReader(data))
            {
                ApplyRemoteWorldModel(pr);
            }
        }

        public void ApplyPendingExchangeIfAny()
        {
            if (_pendingExchangePayload == null || !WorldSyncController.IsInWorld()) return;
            byte[] data = _pendingExchangePayload;
            _pendingExchangePayload = null;
            using (PacketReader pr = new PacketReader(data))
            {
                ApplyRemoteExchangeState(pr);
            }
        }

        public void NotifyHostExchangeChanged()
        {
            if (SessionAuthority.IsLocalAuthority)
            {
                _exchangeDirty = true;
            }
        }

        public void RequestSelectDailyOffer(string rancherId, bool isFirstOffer)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsClientMode || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(rancherId)) return;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(rancherId);
                pw.WriteBool(isFirstOffer);
                net.SendReliable(PacketType.ExchangeSelectOffer, pw.ToArray(), -1);
            }
        }

        public void Tick(NetworkManager net, float now)
        {
            if (!SessionAuthority.IsLocalAuthority) return;

            if (_exchangeDirty)
            {
                _exchangeDirty = false;
                CheckAndBroadcastExchangeChanges(net, true);
            }

            if (now >= _nextWorldTimeSync)
            {
                _nextWorldTimeSync = now + 1.0f;
                if (Plugin.Instance == null || Plugin.Instance.SyncTime.Value)
                {
                    SendWorldTime(net);
                }
                CheckAndBroadcastWorldModelChanges(net);
                CheckAndBroadcastExchangeChanges(net, false);
            }
        }

        private static void SendWorldTime(NetworkManager net)
        {
            if (SceneContext.Instance == null || SceneContext.Instance.TimeDirector == null) return;
            double wt = SceneContext.Instance.TimeDirector.WorldTime();
            long nextActorId = ActorSyncModule.GetNextActorId();
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteDouble(wt);
                pw.WriteInt64(nextActorId);
                net.SendUnreliable(PacketType.WorldTimeSync, pw.ToArray(), -1);
            }
        }

        private static int ComputeMarketChecksum(Dictionary<Identifiable.Id, float> sat)
        {
            if (sat == null || sat.Count == 0) return 0;
            int hash = sat.Count * 397;
            foreach (KeyValuePair<Identifiable.Id, float> kv in sat)
            {
                int k = (int)kv.Key;
                int v = (int)(kv.Value * 1000f);
                hash ^= ((k * 73856093) ^ (v * 19349663));
            }
            return hash;
        }

        private static byte[] BuildWorldModelPayload(WorldModel wm, bool includeMarket)
        {
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteSingle(wm.econSeed);
                pw.WriteByte((byte)wm.currWeather);
                pw.WriteDouble(wm.weatherUntil);
                pw.WriteByte((byte)wm.currFirestormMode);
                pw.WriteByte((byte)wm.currFirestormAmbianceMode);
                pw.WriteDouble(wm.nextFirestormTime);
                pw.WriteDouble(wm.endFirestormTime);
                pw.WriteDouble(wm.endFirecolumnsTime);
                pw.WriteBool(includeMarket && wm.marketSaturation != null);
                if (includeMarket && wm.marketSaturation != null)
                {
                    pw.WriteUInt16((ushort)Math.Min(wm.marketSaturation.Count, ushort.MaxValue));
                    foreach (KeyValuePair<Identifiable.Id, float> kv in wm.marketSaturation)
                    {
                        pw.WriteInt32((int)kv.Key);
                        pw.WriteSingle(kv.Value);
                    }
                }
                return pw.ToArray();
            }
        }

        public void SendWorldModelToPeer(NetworkManager net, int peerId)
        {
            if (net == null || !SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;
            net.SendToPeer(peerId, PacketType.WorldModelSync, BuildWorldModelPayload(wm, true));
            SendExchangeStateToPeer(net, peerId);
        }

        private static int ComputeExchangeChecksum(WorldModel wm, ProgressModel pm)
        {
            int h = 17;
            if (wm != null)
            {
                h = h * 31 + ((int)(wm.nextDailyOfferCreateTime * 0.1));
                if (wm.pendingOfferRancherIds != null)
                {
                    h = h * 31 + wm.pendingOfferRancherIds.Count;
                    for (int i = 0; i < wm.pendingOfferRancherIds.Count; i++)
                    {
                        string s = wm.pendingOfferRancherIds[i];
                        if (s != null) h = h * 31 + s.GetHashCode();
                    }
                }
                if (wm.currOffers != null)
                {
                    h = h * 31 + wm.currOffers.Count;
                    foreach (KeyValuePair<ExchangeDirector.OfferType, ExchangeDirector.Offer> kv in wm.currOffers)
                    {
                        h ^= ((int)kv.Key * 73856093);
                        ExchangeDirector.Offer o = kv.Value;
                        if (o == null) continue;
                        if (o.offerId != null) h ^= o.offerId.GetHashCode();
                        if (o.rancherId != null) h ^= (o.rancherId.GetHashCode() * 19349663);
                        if (o.requests != null)
                        {
                            for (int i = 0; i < o.requests.Count; i++)
                            {
                                ExchangeDirector.RequestedItemEntry r = o.requests[i];
                                if (r != null) h = h * 31 + ((int)r.id ^ (r.count << 8) ^ (r.progress << 16));
                            }
                        }
                    }
                }
            }
            if (pm != null && pm.progressDict != null)
            {
                h = h * 31 + pm.progressDict.Count;
                foreach (KeyValuePair<ProgressDirector.ProgressType, int> kv in pm.progressDict)
                {
                    h ^= (((int)kv.Key * 83492791) ^ (kv.Value * 2971));
                }
            }
            return h;
        }

        private static byte[] BuildExchangePayload(WorldModel wm, ProgressModel pm)
        {
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteDouble(wm.nextDailyOfferCreateTime);

                int pendingCount = wm.pendingOfferRancherIds != null ? wm.pendingOfferRancherIds.Count : 0;
                pw.WriteByte((byte)Math.Min(pendingCount, 255));
                for (int i = 0; i < pendingCount && i < 255; i++)
                {
                    pw.WriteString(wm.pendingOfferRancherIds[i] ?? string.Empty);
                }

                int lastCount = wm.lastOfferRancherIds != null ? wm.lastOfferRancherIds.Count : 0;
                pw.WriteByte((byte)Math.Min(lastCount, 255));
                for (int i = 0; i < lastCount && i < 255; i++)
                {
                    pw.WriteString(wm.lastOfferRancherIds[i] ?? string.Empty);
                }

                int offerCount = wm.currOffers != null ? wm.currOffers.Count : 0;
                pw.WriteByte((byte)Math.Min(offerCount, 255));
                if (wm.currOffers != null)
                {
                    int written = 0;
                    foreach (KeyValuePair<ExchangeDirector.OfferType, ExchangeDirector.Offer> kv in wm.currOffers)
                    {
                        if (written >= 255) break;
                        written++;
                        pw.WriteByte((byte)kv.Key);
                        ExchangeDirector.Offer o = kv.Value;
                        pw.WriteBool(o != null);
                        if (o == null) continue;

                        pw.WriteString(o.offerId ?? string.Empty);
                        pw.WriteString(o.rancherId ?? string.Empty);
                        pw.WriteDouble(o.expireTime);
                        pw.WriteDouble(o.earlyExchangeTime);

                        int reqCount = o.requests != null ? o.requests.Count : 0;
                        pw.WriteByte((byte)Math.Min(reqCount, 255));
                        for (int i = 0; i < reqCount && i < 255; i++)
                        {
                            ExchangeDirector.RequestedItemEntry req = o.requests[i];
                            pw.WriteInt32(req != null ? (int)req.id : 0);
                            pw.WriteInt32(req != null ? req.count : 0);
                            pw.WriteInt32(req != null ? req.progress : 0);
                            pw.WriteInt32(req != null ? (int)req.specReward : 0);
                        }

                        int rewCount = o.rewards != null ? o.rewards.Count : 0;
                        pw.WriteByte((byte)Math.Min(rewCount, 255));
                        for (int i = 0; i < rewCount && i < 255; i++)
                        {
                            ExchangeDirector.ItemEntry rew = o.rewards[i];
                            pw.WriteInt32(rew != null ? (int)rew.id : 0);
                            pw.WriteInt32(rew != null ? rew.count : 0);
                            pw.WriteInt32(rew != null ? (int)rew.specReward : 0);
                        }
                    }
                }

                int progCount = (pm != null && pm.progressDict != null) ? pm.progressDict.Count : 0;
                pw.WriteUInt16((ushort)Math.Min(progCount, ushort.MaxValue));
                if (pm != null && pm.progressDict != null)
                {
                    foreach (KeyValuePair<ProgressDirector.ProgressType, int> kv in pm.progressDict)
                    {
                        pw.WriteInt32((int)kv.Key);
                        pw.WriteInt32(kv.Value);
                    }
                }

                return pw.ToArray();
            }
        }

        public void SendExchangeStateToPeer(NetworkManager net, int peerId)
        {
            if (net == null || !SessionAuthority.IsLocalAuthority || !WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;
            ProgressModel pm = SceneContext.Instance.GameModel.GetProgressModel();
            net.SendToPeer(peerId, PacketType.ExchangeSync, BuildExchangePayload(wm, pm));
        }

        private void CheckAndBroadcastExchangeChanges(NetworkManager net, bool force)
        {
            if (net == null || !WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;
            ProgressModel pm = SceneContext.Instance.GameModel.GetProgressModel();

            int checksum = ComputeExchangeChecksum(wm, pm);
            if (!force && checksum == _lastExchangeChecksum) return;
            _lastExchangeChecksum = checksum;

            if (net.PlayerCount > 1)
            {
                net.SendReliable(PacketType.ExchangeSync, BuildExchangePayload(wm, pm), -1);
            }
        }

        private void CheckAndBroadcastWorldModelChanges(NetworkManager net)
        {
            if (net == null || !WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            int weather = (int)wm.currWeather;
            int fsMode = (int)wm.currFirestormMode;
            int fsAmb = (int)wm.currFirestormAmbianceMode;
            int marketChecksum = ComputeMarketChecksum(wm.marketSaturation);

            bool econChanged = !_hasLastWorldModelState || Math.Abs(wm.econSeed - _lastEconSeed) > 1e-5f;
            bool marketChanged = !_hasLastWorldModelState || marketChecksum != _lastMarketChecksum;
            bool envChanged = !_hasLastWorldModelState
                || weather != _lastWeather
                || Math.Abs(wm.weatherUntil - _lastWeatherUntil) > 0.01
                || fsMode != _lastFirestormMode
                || fsAmb != _lastFirestormAmbianceMode
                || Math.Abs(wm.nextFirestormTime - _lastNextFirestormTime) > 0.01
                || Math.Abs(wm.endFirestormTime - _lastEndFirestormTime) > 0.01
                || Math.Abs(wm.endFirecolumnsTime - _lastEndFirecolumnsTime) > 0.01;

            if (!econChanged && !marketChanged && !envChanged) return;

            _hasLastWorldModelState = true;
            _lastEconSeed = wm.econSeed;
            _lastWeather = weather;
            _lastWeatherUntil = wm.weatherUntil;
            _lastFirestormMode = fsMode;
            _lastFirestormAmbianceMode = fsAmb;
            _lastNextFirestormTime = wm.nextFirestormTime;
            _lastEndFirestormTime = wm.endFirestormTime;
            _lastEndFirecolumnsTime = wm.endFirecolumnsTime;
            _lastMarketChecksum = marketChecksum;

            if (net.PlayerCount > 1)
            {
                net.SendReliable(PacketType.WorldModelSync, BuildWorldModelPayload(wm, econChanged || marketChanged), -1);
            }
        }

        public void NotifyLocalKeysChanged(int delta)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (!WorldSyncController.IsInWorld()) return;

            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            bool sendAsDelta = SessionAuthority.IsClientMode && delta != 0;
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteInt32(pm.keys);
                pw.WriteBool(sendAsDelta);
                pw.WriteInt32(sendAsDelta ? delta : 0);
                net.SendReliable(PacketType.KeysSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalDoorStateChanged(string doorId, AccessDoor.State state)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(doorId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(doorId);
                pw.WriteInt32((int)state);
                net.SendReliable(PacketType.DoorStateSync, pw.ToArray(), -1);
            }
        }

        public void NotifyHostGordoEatenCount(string gordoId, int eatenCount)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsLocalAuthority || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(gordoId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(gordoId);
                pw.WriteInt32(eatenCount);
                net.SendReliable(PacketType.GordoSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalTreasurePodOpened(string podId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(podId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(podId);
                net.SendReliable(PacketType.TreasurePodOpened, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalPuzzleSlotFilled(string slotId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(slotId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(slotId);
                net.SendReliable(PacketType.PuzzleSlotFilled, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalGadgetsInventoryChanged()
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (!WorldSyncController.IsInWorld()) return;

            GadgetsModel gm = SceneContext.Instance.GameModel.GetGadgetsModel();
            if (gm == null) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                int matCount = gm.craftMatCounts != null ? gm.craftMatCounts.Count : 0;
                pw.WriteInt32(matCount);
                if (gm.craftMatCounts != null)
                {
                    foreach (KeyValuePair<Identifiable.Id, int> kv in gm.craftMatCounts)
                    {
                        pw.WriteInt32((int)kv.Key);
                        pw.WriteInt32(kv.Value);
                    }
                }

                int gadCount = gm.gadgets != null ? gm.gadgets.Count : 0;
                pw.WriteInt32(gadCount);
                if (gm.gadgets != null)
                {
                    foreach (KeyValuePair<Gadget.Id, int> kv in gm.gadgets)
                    {
                        pw.WriteInt32((int)kv.Key);
                        pw.WriteInt32(kv.Value);
                    }
                }

                int bpCount = gm.blueprints != null ? gm.blueprints.Count : 0;
                pw.WriteInt32(bpCount);
                if (gm.blueprints != null)
                {
                    foreach (Gadget.Id bp in gm.blueprints)
                    {
                        pw.WriteInt32((int)bp);
                    }
                }

                net.SendReliable(PacketType.GadgetsInventorySync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalSwitchStateChanged(string switchId, SwitchHandler.State state, bool immediate)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(switchId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(switchId);
                pw.WriteInt32((int)state);
                pw.WriteBool(immediate);
                net.SendReliable(PacketType.SwitchStateSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalOasisLive(string oasisId)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (string.IsNullOrEmpty(oasisId)) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteString(oasisId);
                net.SendReliable(PacketType.OasisLiveSync, pw.ToArray(), -1);
            }
        }

        public void NotifyLocalFastForward(double fastForwardUntil)
        {
            NetworkManager net = NetworkManager.Instance;
            if (net == null || !SessionAuthority.IsSessionActive || WorldSyncController.IsApplyingRemote) return;
            if (Plugin.Instance != null && !Plugin.Instance.SyncTime.Value) return;

            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteDouble(fastForwardUntil);
                net.SendReliable(PacketType.TimeFastForward, pw.ToArray(), -1);
            }
        }

        public bool HandlePacket(PacketType type, int senderPeerId, PacketReader pr, byte[] rawPayload, NetworkManager net)
        {
            switch (type)
            {
                case PacketType.WorldTimeSync:
                    if (SessionAuthority.IsClientMode)
                    {
                        double wt = pr.ReadDouble();
                        if (Plugin.Instance == null || Plugin.Instance.SyncTime.Value)
                        {
                            ApplyRemoteWorldTime(wt, false);
                        }
                        if (pr.HasBytes(8))
                        {
                            long hostNextActorId = pr.ReadInt64();
                            ActorSyncModule.SyncClientNextActorId(hostNextActorId);
                        }
                    }
                    return true;

                case PacketType.WorldModelSync:
                    if (SessionAuthority.IsClientMode)
                    {
                        if (WorldSyncController.IsInWorld() && WorldSyncController.Instance != null && WorldSyncController.Instance.IsClientWorldReady)
                        {
                            ApplyRemoteWorldModel(pr);
                        }
                        else if (rawPayload != null && rawPayload.Length > 0)
                        {
                            _pendingWorldModelPayload = rawPayload;
                        }
                    }
                    return true;

                case PacketType.ExchangeSync:
                    if (SessionAuthority.IsClientMode)
                    {
                        if (WorldSyncController.IsInWorld() && WorldSyncController.Instance != null && WorldSyncController.Instance.IsClientWorldReady)
                        {
                            ApplyRemoteExchangeState(pr);
                        }
                        else if (rawPayload != null && rawPayload.Length > 0)
                        {
                            _pendingExchangePayload = rawPayload;
                        }
                    }
                    return true;

                case PacketType.ExchangeSelectOffer:
                    if (SessionAuthority.IsLocalAuthority && WorldSyncController.IsInWorld())
                    {
                        string rancherId = pr.ReadString();
                        bool isFirstOffer = pr.ReadBool();
                        if (!string.IsNullOrEmpty(rancherId) && SceneContext.Instance.ExchangeDirector != null)
                        {
                            SceneContext.Instance.ExchangeDirector.SelectDailyOffer(rancherId, isFirstOffer);
                            _exchangeDirty = true;
                        }
                    }
                    return true;

                case PacketType.KeysSync:
                    {
                        int keysTotal = pr.ReadInt32();
                        bool isDelta = pr.HasBytes(5) && pr.ReadBool();
                        int delta = isDelta ? pr.ReadInt32() : 0;

                        if (SessionAuthority.IsLocalAuthority)
                        {
                            if (isDelta && delta != 0)
                            {
                                ApplyRemoteKeysDelta(delta);
                            }
                            else
                            {
                                ApplyRemoteKeys(keysTotal);
                            }
                            int authKeys = keysTotal;
                            if (WorldSyncController.IsInWorld())
                            {
                                PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
                                if (pm != null) authKeys = pm.keys;
                            }
                            using (PacketWriter pw = PacketWriter.Rent())
                            {
                                pw.WriteInt32(authKeys);
                                pw.WriteBool(false);
                                pw.WriteInt32(0);
                                net.SendReliable(PacketType.KeysSync, pw.ToArray(), -1);
                            }
                        }
                        else if (!isDelta)
                        {
                            ApplyRemoteKeys(keysTotal);
                        }
                    }
                    return true;

                case PacketType.DoorStateSync:
                    {
                        string doorId = pr.ReadString();
                        AccessDoor.State doorState = (AccessDoor.State)pr.ReadInt32();
                        ApplyRemoteDoorState(doorId, doorState);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.DoorStateSync, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.GordoSync:
                    if (SessionAuthority.IsClientMode)
                    {
                        string gordoId = pr.ReadString();
                        int eatenCount = pr.ReadInt32();
                        ApplyRemoteGordoEatenCount(gordoId, eatenCount);
                    }
                    return true;

                case PacketType.TreasurePodOpened:
                    {
                        string podId = pr.ReadString();
                        ApplyRemoteTreasurePodOpened(podId);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.TreasurePodOpened, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.PuzzleSlotFilled:
                    {
                        string slotId = pr.ReadString();
                        ApplyRemotePuzzleSlotFilled(slotId);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.PuzzleSlotFilled, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.GadgetsInventorySync:
                    ApplyRemoteGadgetsInventory(pr);
                    if (SessionAuthority.IsLocalAuthority)
                    {
                        net.SendReliable(PacketType.GadgetsInventorySync, rawPayload, senderPeerId);
                    }
                    return true;

                case PacketType.SwitchStateSync:
                    {
                        string switchId = pr.ReadString();
                        SwitchHandler.State state = (SwitchHandler.State)pr.ReadInt32();
                        bool immediate = pr.ReadBool();
                        ApplyRemoteSwitchState(switchId, state, immediate);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.SwitchStateSync, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.OasisLiveSync:
                    {
                        string oasisId = pr.ReadString();
                        ApplyRemoteOasisLive(oasisId);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.OasisLiveSync, rawPayload, senderPeerId);
                        }
                    }
                    return true;

                case PacketType.TimeFastForward:
                    if (Plugin.Instance == null || Plugin.Instance.SyncTime.Value)
                    {
                        double until = pr.ReadDouble();
                        ApplyRemoteFastForward(until);
                        if (SessionAuthority.IsLocalAuthority)
                        {
                            net.SendReliable(PacketType.TimeFastForward, rawPayload, senderPeerId);
                        }
                    }
                    return true;
            }
            return false;
        }

        public static void ApplyRemoteWorldTime(double worldTime, bool force)
        {
            if (!WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            if (force || Math.Abs(wm.worldTime - worldTime) > 60.0)
            {
                wm.worldTime = worldTime;
            }
        }

        private static void ApplyRemoteWorldModel(PacketReader pr)
        {
            if (!WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            float econSeed = pr.ReadSingle();
            AmbianceDirector.Weather weather = (AmbianceDirector.Weather)pr.ReadByte();
            double weatherUntil = pr.ReadDouble();
            FirestormActivator.Mode fsMode = (FirestormActivator.Mode)pr.ReadByte();
            FirestormActivator.Mode fsAmb = (FirestormActivator.Mode)pr.ReadByte();
            double nextFs = pr.ReadDouble();
            double endFs = pr.ReadDouble();
            double endCols = pr.ReadDouble();
            bool hasMarket = pr.HasBytes(1) && pr.ReadBool();

            Dictionary<Identifiable.Id, float> newMarket = null;
            if (hasMarket && pr.HasBytes(2))
            {
                int count = pr.ReadUInt16();
                newMarket = new Dictionary<Identifiable.Id, float>(count);
                for (int i = 0; i < count; i++)
                {
                    if (!pr.HasBytes(8)) break;
                    Identifiable.Id k = (Identifiable.Id)pr.ReadInt32();
                    float v = pr.ReadSingle();
                    newMarket[k] = v;
                }
            }

            bool econSeedChanged = Math.Abs(wm.econSeed - econSeed) > 1e-5f;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                wm.econSeed = econSeed;
                wm.currWeather = weather;
                wm.weatherUntil = weatherUntil;
                wm.currFirestormMode = fsMode;
                wm.currFirestormAmbianceMode = fsAmb;
                wm.nextFirestormTime = nextFs;
                wm.endFirestormTime = endFs;
                wm.endFirecolumnsTime = endCols;

                if (SceneContext.Instance.AmbianceDirector != null)
                {
                    bool stormActive = fsAmb == FirestormActivator.Mode.ACTIVE || fsMode == FirestormActivator.Mode.ACTIVE;
                    SceneContext.Instance.AmbianceDirector.SetFirestormActive(stormActive);
                }

                if (newMarket != null)
                {
                    if (wm.marketSaturation == null) wm.marketSaturation = new Dictionary<Identifiable.Id, float>();
                    else wm.marketSaturation.Clear();
                    foreach (KeyValuePair<Identifiable.Id, float> kv in newMarket)
                    {
                        wm.marketSaturation[kv.Key] = kv.Value;
                    }
                }

                // Only trigger EconomyDirector.ResetPrices when econSeed changes (daily rollovers/initial sync);
                // mid-day plort sales update marketSaturation without re-rolling today's prices.
                if (econSeedChanged && SceneContext.Instance.EconomyDirector != null && SceneContext.Instance.TimeDirector != null)
                {
                    SceneContext.Instance.EconomyDirector.ResetPrices(wm, SceneContext.Instance.TimeDirector.CurrDay());
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteExchangeState(PacketReader pr)
        {
            if (!WorldSyncController.IsInWorld()) return;
            WorldModel wm = SceneContext.Instance.GameModel.GetWorldModel();
            if (wm == null) return;

            double nextDailyTime = pr.ReadDouble();

            int pendingCount = pr.ReadByte();
            List<string> pendingRanchers = new List<string>(pendingCount);
            for (int i = 0; i < pendingCount; i++)
            {
                pendingRanchers.Add(pr.ReadString());
            }

            int lastCount = pr.ReadByte();
            List<string> lastRanchers = new List<string>(lastCount);
            for (int i = 0; i < lastCount; i++)
            {
                lastRanchers.Add(pr.ReadString());
            }

            int offerCount = pr.ReadByte();
            Dictionary<ExchangeDirector.OfferType, ExchangeDirector.Offer> offers =
                new Dictionary<ExchangeDirector.OfferType, ExchangeDirector.Offer>(offerCount);
            for (int i = 0; i < offerCount; i++)
            {
                ExchangeDirector.OfferType offerType = (ExchangeDirector.OfferType)pr.ReadByte();
                bool hasOffer = pr.ReadBool();
                if (!hasOffer) continue;

                string offerId = pr.ReadString();
                string rancherId = pr.ReadString();
                double expireTime = pr.ReadDouble();
                double earlyTime = pr.ReadDouble();

                int reqCount = pr.ReadByte();
                List<ExchangeDirector.RequestedItemEntry> reqs = new List<ExchangeDirector.RequestedItemEntry>(reqCount);
                for (int r = 0; r < reqCount; r++)
                {
                    Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                    int count = pr.ReadInt32();
                    int progress = pr.ReadInt32();
                    ExchangeDirector.NonIdentReward spec = (ExchangeDirector.NonIdentReward)pr.ReadInt32();
                    reqs.Add(new ExchangeDirector.RequestedItemEntry(id, count, progress, spec));
                }

                int rewCount = pr.ReadByte();
                List<ExchangeDirector.ItemEntry> rews = new List<ExchangeDirector.ItemEntry>(rewCount);
                for (int w = 0; w < rewCount; w++)
                {
                    Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                    int count = pr.ReadInt32();
                    ExchangeDirector.NonIdentReward spec = (ExchangeDirector.NonIdentReward)pr.ReadInt32();
                    rews.Add(new ExchangeDirector.ItemEntry(id, count, spec));
                }

                offers[offerType] = new ExchangeDirector.Offer(offerId, rancherId, expireTime, earlyTime, reqs, rews);
            }

            int progCount = pr.HasBytes(2) ? pr.ReadUInt16() : 0;
            Dictionary<ProgressDirector.ProgressType, int> newProg =
                new Dictionary<ProgressDirector.ProgressType, int>(progCount);
            for (int i = 0; i < progCount; i++)
            {
                if (!pr.HasBytes(8)) break;
                ProgressDirector.ProgressType pt = (ProgressDirector.ProgressType)pr.ReadInt32();
                int val = pr.ReadInt32();
                newProg[pt] = val;
            }

            WorldSyncController.BeginApplyingRemote();
            try
            {
                wm.nextDailyOfferCreateTime = nextDailyTime;

                if (wm.pendingOfferRancherIds == null) wm.pendingOfferRancherIds = new List<string>();
                else wm.pendingOfferRancherIds.Clear();
                wm.pendingOfferRancherIds.AddRange(pendingRanchers);

                if (wm.lastOfferRancherIds == null) wm.lastOfferRancherIds = new List<string>();
                else wm.lastOfferRancherIds.Clear();
                wm.lastOfferRancherIds.AddRange(lastRanchers);

                if (wm.currOffers == null) wm.currOffers = new Dictionary<ExchangeDirector.OfferType, ExchangeDirector.Offer>();
                else wm.currOffers.Clear();
                foreach (KeyValuePair<ExchangeDirector.OfferType, ExchangeDirector.Offer> kv in offers)
                {
                    wm.currOffers[kv.Key] = kv.Value;
                }

                if (SceneContext.Instance.ExchangeDirector != null && ExchangeOnOfferChangedField != null)
                {
                    ExchangeDirector.OnOfferChanged del =
                        ExchangeOnOfferChangedField.GetValue(SceneContext.Instance.ExchangeDirector) as ExchangeDirector.OnOfferChanged;
                    if (del != null)
                    {
                        del();
                    }
                }

                ProgressModel pm = SceneContext.Instance.GameModel.GetProgressModel();
                if (pm != null && pm.progressDict != null && newProg.Count > 0)
                {
                    List<ProgressDirector.ProgressType> changed = null;
                    foreach (KeyValuePair<ProgressDirector.ProgressType, int> kv in newProg)
                    {
                        int cur;
                        if (!pm.progressDict.TryGetValue(kv.Key, out cur) || cur != kv.Value)
                        {
                            pm.progressDict[kv.Key] = kv.Value;
                            if (changed == null) changed = new List<ProgressDirector.ProgressType>();
                            changed.Add(kv.Key);
                        }
                    }
                    if (changed != null && SceneContext.Instance.ProgressDirector != null && ProgressNoteChangedMethod != null)
                    {
                        for (int i = 0; i < changed.Count; i++)
                        {
                            ProgressNoteChangedMethod.Invoke(SceneContext.Instance.ProgressDirector, new object[] { changed[i] });
                        }
                    }
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteKeysDelta(int delta)
        {
            if (!WorldSyncController.IsInWorld() || delta == 0) return;
            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                pm.SetKeys(Math.Max(0, pm.keys + delta));
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteKeys(int keys)
        {
            if (!WorldSyncController.IsInWorld()) return;
            PlayerModel pm = SceneContext.Instance.GameModel.GetPlayerModel();
            if (pm == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                pm.SetKeys(Math.Max(0, keys));
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteDoorState(string doorId, AccessDoor.State state)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(doorId)) return;
            AccessDoor d = SceneRegistry.GetDoor(SessionIdentity.WorldInstanceId, doorId);
            if (d == null)
            {
                Dictionary<string, AccessDoorModel> allDoors = SceneContext.Instance.GameModel.AllDoors();
                AccessDoorModel dm;
                if (allDoors != null && allDoors.TryGetValue(doorId, out dm) && dm != null)
                {
                    dm.state = state;
                }
                return;
            }

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (d.CurrState != state)
                {
                    d.CurrState = state;
                    if (d.linkedDoors != null)
                    {
                        for (int j = 0; j < d.linkedDoors.Length; j++)
                        {
                            if (d.linkedDoors[j] != null) d.linkedDoors[j].CurrState = state;
                        }
                    }
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteGordoEatenCount(string gordoId, int eatenCount)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(gordoId)) return;

            Dictionary<string, GordoModel> allGordos = SceneContext.Instance.GameModel.AllGordos();
            GordoModel gm = null;
            if (allGordos != null && allGordos.TryGetValue(gordoId, out gm) && gm != null)
            {
                gm.gordoEatenCount = eatenCount;
            }

            GordoEat g = SceneRegistry.GetGordo(SessionIdentity.WorldInstanceId, gordoId);
            if (g == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (GordoSetEatenCountMethod != null)
                {
                    GordoSetEatenCountMethod.Invoke(g, new object[] { eatenCount });
                }

                if (eatenCount != GordoEat.ALREADY_BURST_FLAG && eatenCount >= g.GetTargetCount() && !g.HasPopped())
                {
                    if (g.gameObject.activeInHierarchy)
                    {
                        g.StartCoroutine("ReachedTarget");
                    }
                    else
                    {
                        // Inactive/proxied region cannot run coroutines: mark burst in model so Gordo stays popped on return
                        if (gm != null) gm.gordoEatenCount = GordoEat.ALREADY_BURST_FLAG;
                        if (GordoSetEatenCountMethod != null)
                        {
                            GordoSetEatenCountMethod.Invoke(g, new object[] { GordoEat.ALREADY_BURST_FLAG });
                        }
                    }
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteTreasurePodOpened(string podId)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(podId)) return;
            TreasurePod p = SceneRegistry.GetPod(SessionIdentity.WorldInstanceId, podId);
            if (p == null)
            {
                Dictionary<string, TreasurePodModel> allPods = SceneContext.Instance.GameModel.AllPods();
                TreasurePodModel pm;
                if (allPods != null && allPods.TryGetValue(podId, out pm) && pm != null)
                {
                    pm.state = TreasurePod.State.OPEN;
                }
                return;
            }

            WorldSyncController.BeginApplyingRemote();
            bool suppressLocalRewards = SessionAuthority.IsClientMode;
            if (suppressLocalRewards) WorldSyncController.IsSuppressingRemotePodSpawns = true;
            try
            {
                if (p.CurrState != TreasurePod.State.OPEN)
                {
                    p.Activate();
                }
            }
            finally
            {
                if (suppressLocalRewards) WorldSyncController.IsSuppressingRemotePodSpawns = false;
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemotePuzzleSlotFilled(string slotId)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(slotId)) return;

            Dictionary<string, PuzzleSlotModel> slotsDict = SceneContext.Instance.GameModel.AllSlots();
            PuzzleSlotModel sm;
            if (slotsDict != null && slotsDict.TryGetValue(slotId, out sm) && sm != null)
            {
                sm.filled = true;
            }

            PuzzleSlot s = SceneRegistry.GetPuzzleSlot(SessionIdentity.WorldInstanceId, slotId);
            if (s == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                s.OnFilledChangedFromModel();
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteGadgetsInventory(PacketReader pr)
        {
            if (!WorldSyncController.IsInWorld()) return;
            GadgetsModel gm = SceneContext.Instance.GameModel.GetGadgetsModel();
            if (gm == null) return;

            int matCount = pr.ReadInt32();
            if (matCount < 0 || matCount > 1024) return;
            Dictionary<Identifiable.Id, int> mats = new Dictionary<Identifiable.Id, int>(matCount);
            for (int i = 0; i < matCount; i++)
            {
                Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                int count = pr.ReadInt32();
                mats[id] = count;
            }

            int gadCount = pr.ReadInt32();
            if (gadCount < 0 || gadCount > 1024) return;
            Dictionary<Gadget.Id, int> gads = new Dictionary<Gadget.Id, int>(gadCount);
            for (int i = 0; i < gadCount; i++)
            {
                Gadget.Id id = (Gadget.Id)pr.ReadInt32();
                int count = pr.ReadInt32();
                gads[id] = count;
            }

            int bpCount = pr.ReadInt32();
            if (bpCount < 0 || bpCount > 1024) return;
            HashSet<Gadget.Id> bps = new HashSet<Gadget.Id>();
            for (int i = 0; i < bpCount; i++)
            {
                bps.Add((Gadget.Id)pr.ReadInt32());
            }

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (gm.craftMatCounts != null)
                {
                    gm.craftMatCounts.Clear();
                    foreach (KeyValuePair<Identifiable.Id, int> kv in mats)
                    {
                        gm.craftMatCounts[kv.Key] = kv.Value;
                    }
                }

                if (gm.gadgets != null)
                {
                    gm.gadgets.Clear();
                    foreach (KeyValuePair<Gadget.Id, int> kv in gads)
                    {
                        gm.gadgets[kv.Key] = kv.Value;
                    }
                }

                if (gm.blueprints != null)
                {
                    gm.blueprints.Clear();
                    foreach (Gadget.Id bp in bps)
                    {
                        gm.blueprints.Add(bp);
                    }
                }

                if (SceneContext.Instance.GadgetDirector != null)
                {
                    SceneContext.Instance.GadgetDirector.CheckAllBlueprintLockers();
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteSwitchState(string switchId, SwitchHandler.State state, bool immediate)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(switchId)) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                WorldStateMasterSwitch sw = SceneRegistry.GetSwitch(SessionIdentity.WorldInstanceId, switchId);
                if (sw != null && SwitchSetStateForAllMethod != null)
                {
                    SwitchSetStateForAllMethod.Invoke(sw, new object[] { state, immediate });
                    return;
                }

                Dictionary<string, MasterSwitchModel> all = SceneContext.Instance.GameModel.AllSwitches();
                MasterSwitchModel model;
                if (all != null && all.TryGetValue(switchId, out model) && model != null)
                {
                    model.state = state;
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteOasisLive(string oasisId)
        {
            if (!WorldSyncController.IsInWorld() || string.IsNullOrEmpty(oasisId)) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                Oasis o = SceneRegistry.GetOasis(SessionIdentity.WorldInstanceId, oasisId);
                if (o != null)
                {
                    if (!o.IsLive()) o.SetLive(false);
                    return;
                }

                Dictionary<string, OasisModel> allOases = SceneContext.Instance.GameModel.AllOases();
                OasisModel om;
                if (allOases != null && allOases.TryGetValue(oasisId, out om) && om != null)
                {
                    om.isLive = true;
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }

        private static void ApplyRemoteFastForward(double fastForwardUntil)
        {
            if (!WorldSyncController.IsInWorld() || SceneContext.Instance.TimeDirector == null) return;
            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (!SceneContext.Instance.TimeDirector.IsFastForwarding())
                {
                    SceneContext.Instance.TimeDirector.FastForwardTo(fastForwardUntil);
                }
            }
            finally
            {
                WorldSyncController.EndApplyingRemote();
            }
        }
    }
}
