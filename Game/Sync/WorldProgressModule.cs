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

        private float _nextWorldTimeSync;

        public void Reset()
        {
            _nextWorldTimeSync = 0f;
        }

        public void Tick(NetworkManager net, float now)
        {
            if (SessionAuthority.IsLocalAuthority && Plugin.Instance != null && Plugin.Instance.SyncTime.Value && now >= _nextWorldTimeSync)
            {
                _nextWorldTimeSync = now + 1.0f;
                SendWorldTime(net);
            }
        }

        private static void SendWorldTime(NetworkManager net)
        {
            if (SceneContext.Instance.TimeDirector == null) return;
            double wt = SceneContext.Instance.TimeDirector.WorldTime();
            using (PacketWriter pw = PacketWriter.Rent())
            {
                pw.WriteDouble(wt);
                net.SendUnreliable(PacketType.WorldTimeSync, pw.ToArray(), -1);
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
                    if (SessionAuthority.IsClientMode && Plugin.Instance != null && Plugin.Instance.SyncTime.Value)
                    {
                        ApplyRemoteWorldTime(pr.ReadDouble(), false);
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
            if (d == null) return;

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

            GordoModel gm = SceneContext.Instance.GameModel.GetGordoModel(gordoId);
            if (gm != null)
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
                    g.StartCoroutine("ReachedTarget");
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
            if (p == null) return;

            WorldSyncController.BeginApplyingRemote();
            try
            {
                if (p.CurrState != TreasurePod.State.OPEN)
                {
                    p.Activate();
                }
            }
            finally
            {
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
            Dictionary<Identifiable.Id, int> mats = new Dictionary<Identifiable.Id, int>(matCount);
            for (int i = 0; i < matCount; i++)
            {
                Identifiable.Id id = (Identifiable.Id)pr.ReadInt32();
                int count = pr.ReadInt32();
                mats[id] = count;
            }

            int gadCount = pr.ReadInt32();
            Dictionary<Gadget.Id, int> gads = new Dictionary<Gadget.Id, int>(gadCount);
            for (int i = 0; i < gadCount; i++)
            {
                Gadget.Id id = (Gadget.Id)pr.ReadInt32();
                int count = pr.ReadInt32();
                gads[id] = count;
            }

            int bpCount = pr.ReadInt32();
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
                if (o != null && !o.IsLive())
                {
                    o.SetLive(false);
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
